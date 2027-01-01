using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Bots;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Bots;
using Rokat.Server.Diagnostics;
using Rokat.Server.Security;

namespace Rokat.Server.Bots;

/// <summary>Streams committed payloads with bounded delivery acknowledgements and executes commands on the same connection.</summary>
public sealed partial class BotHub
{
    public async Task<BotHubResponse> Request(BotHubRequest request)
    {
        var http = Context.GetHttpContext() ?? throw Failure("BotCredentialsInvalid");
        try
        {
            var (principal, _) = await RequireAsync();
            return await services.GetRequiredService<BotHubRequestDispatcher>()
                .ExecuteAsync(principal, request, http,
                    (connections.Get(Context.ConnectionId) ?? throw Failure("BotCredentialsInvalid")).Token, services,
                    Context.ConnectionAborted);
        }
        catch (OperationCanceledException) when (Context.ConnectionAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Preserve the same safe, structured errors and retry hints as the HTTP adapter.
            if (exception is HubException hubFailure)
                exception = new BotRuleException(hubFailure.Message.Split(':')[0], "The bot operation was refused.");
            var context = new DefaultHttpContext { RequestServices = services };
            await using var body = new MemoryStream();
            context.Response.Body = body;
            await ApiProblemResults.From(exception, context).ExecuteAsync(context);
            using var document = JsonDocument.Parse(body.ToArray());
            _ = int.TryParse(context.Response.Headers.RetryAfter, out var retryAfter);
            return new BotHubResponse(context.Response.StatusCode, document.RootElement.Clone(), retryAfter);
        }
    }

    public Task AcknowledgeUpdates(BotUpdateAcknowledgement request)
    {
        if (request is null || !connections.Acknowledge(Context.ConnectionId, request.DeliveryId))
            throw Failure("InvalidRequest");
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<BotUpdateDeliveryDto> StreamUpdates(BotUpdateSubscriptionRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request is null) throw Failure("InvalidRequest");
        if (Context.GetHttpContext() is null) throw Failure("BotCredentialsInvalid");
        var stream = connections.BeginUpdates(Context.ConnectionId) ?? throw Failure("RateLimited");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, Context.ConnectionAborted);
        ct = lifetime.Token;
        var cursor = request.Cursor;
        byte[]? previousProfile = null;
        try
        {
            BotPrincipal streamPrincipal;
            try
            {
                (streamPrincipal, _) = await RequireAsync();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not HubException and not ConnectionSecurityException
                                                  and not BotRuleException and not OutOfMemoryException)
            {
                SafeWorkerFailure.Write(_logger, exception, "BotHub.StreamUpdates.Authorization",
                    LogLevel.Warning, Context.GetHttpContext()?.TraceIdentifier, "AuthorizationFailed",
                    new SafeWorkerFailureContext
                    {
                        InstallationId = connections.Get(Context.ConnectionId)?.Principal.InstallationId
                    });
                throw;
            }

            while (!ct.IsCancellationRequested)
            {
                // Capture before reading so a concurrent commit cannot be missed between the read and wait.
                var revision = updates.Revision;
                bool more;
                do
                {
                    BotUpdatePageDto page;
                    BotMeDto me;
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var scopedServices = scope.ServiceProvider;
                        var state = connections.Get(Context.ConnectionId) ?? throw Failure("BotCredentialsInvalid");
                        if (state.ExpiresAt <= clock.GetUtcNow()) throw Failure("SessionExpired");
                        // A commit signal can precede publication of volatile private context/results.
                        var temporary = scopedServices.GetRequiredService<BotPrivateMessageStore>();
                        await temporary.Mutation.WaitAsync(ct);
                        temporary.Mutation.Release();
                        var store = scopedServices.GetRequiredService<IBotAccessStore>();
                        var principal = await store.AuthenticateAsync(state.Token, ct);
                        if (principal != state.Principal) throw Failure("BotCredentialsInvalid");
                        page = await scopedServices.GetRequiredService<EfBotResourceEvents>()
                            .UpdatesAsync(principal, cursor, ct);
                        me = await scopedServices.GetRequiredService<IBotInstallationService>()
                            .GetSelfAsync(principal, ct);
                        await store.RequireCurrentAsync(principal, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception) when (exception is not HubException and not ConnectionSecurityException
                                                          and not BotRuleException and not OutOfMemoryException)
                    {
                        SafeWorkerFailure.Write(_logger, exception, "BotHub.StreamUpdates.PageRead",
                            LogLevel.Warning, Context.GetHttpContext()?.TraceIdentifier, "PageReadFailed",
                            new SafeWorkerFailureContext { InstallationId = streamPrincipal.InstallationId });
                        throw;
                    }

                    var profile = JsonSerializer.SerializeToUtf8Bytes(me with { ServerTime = default });
                    var profileUnchanged = previousProfile is not null && previousProfile.AsSpan().SequenceEqual(profile);
                    more = page.HasMore;
                    if (page.Updates.Count > 0 || page.NextCursor != cursor || !profileUnchanged)
                    {
                        var delivery = stream.Prepare();
                        yield return new BotUpdateDeliveryDto(delivery, page, profileUnchanged ? null : me);
                        try
                        {
                            await stream.WaitAsync(ct);
                        }
                        catch (TimeoutException exception)
                        {
                            SafeWorkerFailure.Write(_logger, exception, "BotUpdateAcknowledgement",
                                failureCode: "BotUpdateAcknowledgementTimedOut",
                                context: new SafeWorkerFailureContext
                                {
                                    InstallationId = streamPrincipal.InstallationId,
                                    DeliveryId = delivery
                                });
                            throw;
                        }
                    }

                    cursor = page.NextCursor;
                    previousProfile = profile;
                } while (more);

                await updates.WaitAsync(revision, ct);
            }
        }
        finally
        {
            connections.EndUpdates(Context.ConnectionId, stream);
        }
    }
}
