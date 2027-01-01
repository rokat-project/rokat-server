using Rokat.Application.Network;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Server.Catalog;
using Rokat.Server.Configuration;
using Rokat.Server.Security;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace Rokat.Server.Network;

/// <summary>Maps the creator policy, scoped member operations and the two credential-free Network reads.</summary>
internal static class NetworkEndpoints
{
    internal static void MapNetworkEndpoints(this IEndpointRouteBuilder api, IEndpointRouteBuilder admin)
    {
        admin.MapGet(ProtocolConstants.NetworkSettingsPath, ReadSettingsAsync)
            .WithMetadata(new AdministrationEndpointAccess("network"));
        admin.MapPut(ProtocolConstants.NetworkSettingsPath, SaveSettingsAsync)
            .WithMetadata(new AdministrationEndpointAccess("network"));
        api.MapGet(ProtocolConstants.NetworkProfileStatePath, ReadStateAsync).RequireAuthorization("rokat-user");
        api.MapGet(ProtocolConstants.NetworkProfilePath, ReadProfileAsync).RequireAuthorization("rokat-user");
        api.MapPut(ProtocolConstants.NetworkProfilePath, WriteProfileAsync).RequireAuthorization("rokat-user");
        api.MapPost(ProtocolConstants.NetworkDeleteProfilePath, DeleteProfileAsync).RequireAuthorization("rokat-user");
        api.MapGet(ProtocolConstants.NetworkContributionPath, ReadContributionAsync).RequireAuthorization("rokat-user");
        api.MapPut(ProtocolConstants.NetworkContributionPath, ContributeAsync).RequireAuthorization("rokat-user");
        api.MapGet(ProtocolConstants.NetworkRecommendationsPath, PageAsync).RequireAuthorization("rokat-user");
        api.MapPost(ProtocolConstants.NetworkRecoverPath, RecoverAsync).AllowAnonymous();
        api.MapGet(ProtocolConstants.NetworkCardPath, PublicCardAsync).AllowAnonymous();
    }

    private static async Task<IResult> ReadSettingsAsync(HttpContext context, INetworkStore store,
        RokatOptions options, bool? summary, CancellationToken ct)
    {
        RequireCreator(context);
        if (summary == true)
            return Results.Ok(await store.GetSettingsAsync(ct) with { PublicAddress = options.PublicServerUrl });
        var settings = await store.GetOwnerSettingsAsync(ct);
        return OwnerSettings(settings, options);
    }

    private static async Task<IResult> SaveSettingsAsync(HttpContext context, UpdateNetworkSettingsRequest request,
        INetworkStore store, SessionService sessions, NetworkChangePublisher changes, RokatOptions options,
        CancellationToken ct)
    {
        RequireCreator(context);
        if (!NetworkOptionsPolicy.IsValid(request.Options)) throw new NetworkException("NetworkInvalidRequest");
        var principal = await sessions.AuthenticateAccessAsync(AccessCredentials.BearerToken(context.Request) ?? "",
            context.Connection.RemoteIpAddress?.ToString(), ct);
        var saved = await store.UpdateSettingsAsync(principal, request, ct);
        await changes.NotifyAsync(ct);
        return OwnerSettings(saved, options);
    }

    private static IResult OwnerSettings(NetworkSettingsDto settings, RokatOptions options) =>
        Results.Ok(settings with
        {
            PublicAddress = options.PublicServerUrl
        });

    private static async Task<IResult> ReadStateAsync(HttpContext context, INetworkStore store, CancellationToken ct)
    {
        var user = Member(context);
        return Results.Ok(await store.GetProfileStateAsync(user.UserId, user.DeviceId!.Value, ct));
    }

    private static async Task<IResult> ReadProfileAsync(HttpContext context, INetworkStore store, CancellationToken ct)
    {
        var profile = await store.GetProfileAsync(Member(context).UserId, ct);
        return Results.Ok(profile ?? throw new NetworkException("NetworkNotFound"));
    }

    private static async Task<IResult> WriteProfileAsync(HttpContext context, INetworkStore store,
        NetworkWriteProfileRequest request, CancellationToken ct)
    {
        var user = Member(context);
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        if (!NetworkProfilePolicy.IsValid(request))
            throw new NetworkException("NetworkInvalidRequest");
        try { return Results.Ok(await store.WriteProfileAsync(user, user.DeviceId!.Value, request, ct)); }
        catch (Exception exception) when (IsDatabaseFull(exception))
        {
            throw new NetworkException("StorageDiskLow");
        }
    }

    private static async Task<IResult> DeleteProfileAsync(HttpContext context, INetworkStore store,
        NetworkDeleteProfileRequest request, CancellationToken ct)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        return Results.Ok(await store.DeleteProfileAsync(Member(context), request, ct));
    }

    private static async Task<IResult> RecoverAsync(HttpContext context, INetworkStore store,
        NetworkRecoverRequest request, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (request.Locator is not { Length: 32 } || request.Proof is not { Length: 32 })
            throw new NetworkException("NetworkNotFound");
        return Results.Ok(await store.RecoverAsync(request, ct));
    }

    private static async Task<IResult> ReadContributionAsync(HttpContext context, INetworkStore store,
        CancellationToken ct) => Results.Ok(await store.GetContributionStateAsync(Member(context).UserId, ct));

    private static async Task<IResult> ContributeAsync(HttpContext context, INetworkStore store,
        NetworkContributionRequest request, CancellationToken ct)
    {
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        if (request.Entries is not { Count: <= 4096 } ||
            request.Entries.Any(entry => entry is not { Length: > 0 and <= 2048 }) ||
            request.DecisionRevision < 0 || request.ExpectedDecisionRevision < 0 ||
            request.Participating is false && request.Entries.Count != 0)
            throw new NetworkException("NetworkInvalidRequest");
        try { return Results.Ok(await store.WriteContributionAsync(Member(context), request, ct)); }
        catch (Exception exception) when (IsDatabaseFull(exception))
        {
            throw new NetworkException("StorageDiskLow");
        }
    }

    private static async Task<IResult> PageAsync(HttpContext context, INetworkStore store, string? cursor,
        CancellationToken ct)
    {
        return cursor?.Length > 256
            ? throw new NetworkException("NetworkInvalidRequest")
            : Results.Ok(await store.GetContributionPageAsync(Member(context).UserId, cursor, ct));
    }

    private static async Task<IResult> PublicCardAsync(HttpContext context, ServerInfoService service,
        IServerAppearanceStore appearance, PublicNetworkIconCache iconCache, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var info = await service.GetAsync(ct);
        if (!CanShow(info)) throw new NetworkException("NetworkNotFound");
        if (info.Appearance is not { HasBanner: true } appearanceInfo) return Card(info, null);
        var result = await iconCache.GetAsync(info.InstanceId, appearanceInfo.Version, async token =>
        {
            var banner = await appearance.ReadBannerAsync(token);
            byte[]? preview = null;
            if (banner is not null)
            {
                try { preview = CatalogIconEncoder.Encode(banner.Content); }
                catch (ArgumentException) { /* Unsupported artwork does not hide a public card. */ }
            }
            var latest = await service.GetAsync(token);
            if (!CanShow(latest) || latest.InstanceId != info.InstanceId) return new PublicNetworkIconResult(false, null);
            info = latest;
            return new PublicNetworkIconResult(true,
                latest.Appearance?.Version == appearanceInfo.Version ? preview : null);
        }, ct);
        return result.Allowed ? Card(info, result.Icon) : throw new NetworkException("NetworkNotFound");
    }

    private static IResult Card(ServerDescription info, byte[]? icon) =>
        Results.Ok(new NetworkCardDto(info.InstanceId, info.Name, info.Appearance?.Description,
            info.MemberCount, info.OnlineCount, icon, icon is null ? null : "image/jpeg", false, true));

    private static bool CanShow(ServerDescription server) => server is
    { PasswordRequired: false, SetupRequired: false, Network: { Enabled: true, Discoverable: true } };

    private static void RequireCreator(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Items[typeof(AdministrationPrincipal)] is not AdministrationPrincipal { IsCreator: true })
            throw new NetworkException("Forbidden");
    }

    private static bool IsDatabaseFull(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            switch (current)
            {
                case SqliteException { SqliteErrorCode: 13 } or MySqlException { Number: 1021 or 1114 }:
                    return true;
            }
        }

        return false;
    }

    private static SessionPrincipal Member(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var member = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        if (member.IsBot || member.DeviceId is null || member.DeviceId == Guid.Empty)
            throw new NetworkException("Forbidden");
        return member;
    }
}
