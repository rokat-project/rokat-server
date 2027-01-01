using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Rokat.Application.Operations;
using Rokat.Catalog.Catalog;
using Rokat.Infrastructure.Operations;
using Rokat.Server.Configuration;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Catalog;

/// <summary>Refreshes eligible listings every thirty minutes. The site expires a stopped heartbeat after one hour.</summary>
internal sealed class CatalogPublicationWorker(
    IServiceScopeFactory scopes,
    CatalogPublicationStateStore stateStore,
    RokatOptions settings,
    ICatalogPublicationSource source,
    ServerSetupTiming setupTiming,
    IHttpClientFactory clients,
    IHostApplicationLifetime lifetime,
    ILogger<CatalogPublicationWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly CatalogRetrySchedule _activeSchedule = new();
    private readonly record struct PublicationKey(string Url, string Categories, string Tags, string Language,
        string Description);

    private PublicationKey? _activePublication;
    private TimeSpan? _activeRetryAfter;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The catalog must be able to call the proof endpoint during the first PUT.
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lifetime.ApplicationStarted.Register(() => listening.TrySetResult());
        await listening.Task.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            await PublishAsync(stoppingToken);
            var now = _clock.GetUtcNow();
            var due = _activeSchedule.Due;
            var delay = due > now ? due - now : TimeSpan.FromSeconds(1);
            if (delay > UpdateInterval) delay = UpdateInterval;
            try
            {
                await setupTiming.WaitAsync(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    internal async Task<bool> PublishAsync(CancellationToken cancellationToken)
    {
        try
        {
            var options = await source.ReadAsync(cancellationToken);
            if (options is not { Enabled: true, PasswordRequired: false })
            {
                Pause(options is { Enabled: false } ? options.Url?.TrimEnd('/') : null);
                return true;
            }

            try { options.Validate(); }
            catch (ArgumentException exception)
            {
                // The validator supplies only fixed instructions and the public category list.
                logger.LogWarning("Catalog publication configuration is invalid. Reason={Reason}", exception.Message);
                Pause();
                return true;
            }

            var selection = SelectedCard(options);
            if (_activePublication != selection)
            {
                _activePublication = selection;
                _activeSchedule.Success(DateTimeOffset.MinValue);
            }
            if (_activeSchedule.Due > _clock.GetUtcNow()) return true;
            _activeRetryAfter = null;
            var target = stateStore.Prepare(options.Url);
            var success = await PublishActiveAsync(target, options, cancellationToken);
            if (success) _activeSchedule.Success(_clock.GetUtcNow() + UpdateInterval);
            else _activeSchedule.Failure(_clock.GetUtcNow(), _activeRetryAfter, Random.Shared.NextDouble());
            return success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return false; }
        catch (Exception exception)
        {
            SafeWorkerFailure.Write(logger, exception, "CatalogListing", failureCode: "CatalogListingUpdateFailed");
            _activeSchedule.Failure(_clock.GetUtcNow(), null, Random.Shared.NextDouble());
            return false;
        }
    }

    private void Pause(string? disabledCatalog = null)
    {
        _activePublication = null;
        _activeSchedule.Success(DateTimeOffset.MaxValue);
        stateStore.Pause(disabledCatalog);
    }

    private static PublicationKey SelectedCard(CatalogPublicationOptions options) =>
        new(options.Url.TrimEnd('/').ToLowerInvariant(), options.Categories, options.Tags,
            options.Language.Trim().ToLowerInvariant(), options.Description.Trim());

    private async Task<bool> StillAllowedAsync(CatalogPublicationOptions options, CancellationToken ct)
    {
        var latest = await source.ReadAsync(ct);
        if (latest is not { Enabled: true, PasswordRequired: false })
            return false;
        try { latest.Validate(); }
        catch (ArgumentException) { return false; }
        return SelectedCard(latest) == SelectedCard(options);
    }

    private async Task<bool> PublishActiveAsync(CatalogPublicationStateStore.CatalogTarget target,
        CatalogPublicationOptions options, CancellationToken cancellationToken)
    {
        var publicOrigin = CatalogOwnershipProof.CanonicalizeOrigin(settings.PublicServerUrl);
        if (publicOrigin is null ||
            !await ServerAddressPolicy.IsSupportedHostAsync(new Uri(publicOrigin),
                cancellationToken: cancellationToken))
        {
            logger.LogWarning("Catalog publication skipped. FailureCode={FailureCode}", "CatalogOriginInvalid");
            return true;
        }

        await using var scope = scopes.CreateAsyncScope();
        var info = await scope.ServiceProvider.GetRequiredService<ServerInfoService>().GetAsync(cancellationToken);
        if (info.SetupRequired || info.PasswordRequired || !await StillAllowedAsync(options, cancellationToken))
            return true;

        OwnedListing? existing = null;
        using (var read = await SendAsync(target, HttpMethod.Get, "", null, null, cancellationToken))
        {
            if (read.StatusCode == HttpStatusCode.OK)
            {
                existing = await read.Content.ReadFromJsonAsync<OwnedListing>(JsonOptions, cancellationToken);
                if (existing is null) return false;
            }
            else if (read.StatusCode != HttpStatusCode.NotFound)
            {
                _activeRetryAfter = CatalogRetrySchedule.RetryAfter(read, _clock.GetUtcNow());
                return false;
            }
        }
        switch (existing)
        {
            case { Status: "blocked" or "rejected" or "pending" }:
                if (target.DisabledLocally) stateStore.CompletePublication(target.Url, target.Token, target.IconVersion);
                return true;
            case { Status: "withdrawn" } when !target.DisabledLocally:
                return true;
            case not null when existing.Status is not ("approved" or "withdrawn"):
                return false;
        }
        if (existing is { Status: "withdrawn" } && target.ResubmissionRevision is { } previous &&
            previous != existing.Revision)
        {
            stateStore.CompletePublication(target.Url, target.Token, target.IconVersion);
            return true;
        }

        var iconVersion = info.Appearance is { HasBanner: true } appearance ? appearance.Version : (long?)null;
        byte[]? icon = null;
        if (iconVersion is not null && (target.IconVersion != iconVersion || existing?.IconUrl is null))
        {
            var media = await scope.ServiceProvider.GetRequiredService<IServerAppearanceStore>()
                .ReadBannerAsync(cancellationToken);
            if (media is not null) icon = CatalogIconEncoder.Encode(media.Content);
        }
        var removeIcon = iconVersion is null;
        var body = new ServerSubmission(info.Name, options.Description, options.CategoryIds, options.TagIds,
            [options.Language], publicOrigin, info.MemberCount, info.OnlineCount, removeIcon, existing?.Revision);
        if (!await StillAllowedAsync(options, cancellationToken)) return true;
        var resubmit = existing?.Status == "withdrawn" && target.DisabledLocally;
        if (resubmit && target.ResubmissionRevision is null)
            stateStore.BeginResubmission(target.Url, target.Token, existing!.Revision);
        using var response = await SendAsync(target, resubmit ? HttpMethod.Post : HttpMethod.Put,
            resubmit ? "/resubmit" : "", body, icon, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _activeRetryAfter = CatalogRetrySchedule.RetryAfter(response, _clock.GetUtcNow());
            return false;
        }
        stateStore.CompletePublication(target.Url, target.Token, iconVersion);
        return true;
    }

    private async Task<HttpResponseMessage> SendAsync(CatalogPublicationStateStore.CatalogTarget target,
        HttpMethod method, string suffix, ServerSubmission? body, byte[]? icon, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var request = new HttpRequestMessage(method,
            new Uri(new Uri(target.Url + "/"), "api/catalog/servers/mine" + suffix));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            var card = new StringContent(json, Encoding.UTF8, "application/json");
            if (icon is null) request.Content = card;
            else
            {
                var multipart = new MultipartFormDataContent();
                multipart.Add(card, "card");
                var image = new ByteArrayContent(icon);
                image.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                multipart.Add(image, "icon", "icon.jpg");
                request.Content = multipart;
            }
        }
        using var client = clients.CreateClient(HttpClientName);
        client.MaxResponseContentBufferSize = 32 * 1024;
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var feedback = CatalogValidationFeedback.Describe(await response.Content.ReadAsStringAsync(cancellationToken));
            logger.LogWarning("Catalog rejected listing. Field={Field} Reason={Reason}", feedback.Field, feedback.Reason);
        }
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
        {
            logger.LogWarning("Catalog request failed. HttpMethod={HttpMethod} StatusCode={StatusCode}",
                method.Method, (int)response.StatusCode);
        }
        return response;
    }

    internal const string HttpClientName = "RokatCatalog";
}
