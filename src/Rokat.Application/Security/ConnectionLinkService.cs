using Rokat.Domain.Security;

namespace Rokat.Application.Security;

/// <summary>Creates owner-managed connection references and counts each admitted profile once per reference.</summary>
public sealed class ConnectionLinkService(
    IConnectionLinkStore links,
    ISecurityStore security,
    AdministrationService administration,
    ITokenGenerator tokens,
    ConnectionLinkGate gate,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task<IDisposable> EnterAdmissionAsync(CancellationToken cancellationToken)
    {
        return gate.EnterAsync(cancellationToken);
    }

    public async Task<ConnectionLinkPageDto> ListAsync(Uri publicUrl, string adminToken, int page, CancellationToken ct)
    {
        if (page is < 0 or > 1000000) throw new ArgumentException("Invalid page.");
        await administration.AuthenticateSectionAsync(adminToken, "connection", cancellationToken: ct);
        var baseLink = await administration.GetConnectionLinkAsync(publicUrl, ct);
        var result = await links.ReadAsync(page, ct);
        return new ConnectionLinkPageDto(
            (TrackedConnectionLinkDto[])[.. result.Items.Select(item => Project(item.Link, item.Connections, baseLink))], page,
            result.TotalCount);
    }

    public async Task<TrackedConnectionLinkDto> CreateAsync(Uri publicUrl, string adminToken,
        CreateConnectionLinkRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Name) ||
            request.Name.Trim().Length > 80 ||
            request.LifetimeHours is <= 0 or > 87600) throw new ArgumentException("Invalid link settings.");
        using var lease = await gate.EnterAsync(ct);
        return await security.RunInTransactionAsync(async token =>
        {
            await administration.AuthenticateSectionAsync(adminToken, "connection", cancellationToken: token);
            var baseLink = await administration.GetConnectionLinkAsync(publicUrl, token);
            var link = await links.FindAsync(request.RequestId, token);
            if (link is null)
            {
                link = new TrackedConnectionLink(request.RequestId, tokens.GenerateBase64Url(24), request.Name,
                    _clock.GetUtcNow(),
                    request.LifetimeHours);
                await links.AddAsync(link, token);
            }
            else if (link.Name != request.Name.Trim() || link.LifetimeHours != request.LifetimeHours)
            {
                throw new ArgumentException("RequestId has already been used with different link settings.");
            }

            return Project(link, await links.CountUsesAsync(link.Id, token), baseLink);
        }, ct);
    }

    public async Task RevokeAsync(string adminToken, Guid id, CancellationToken ct)
    {
        using var lease = await gate.EnterAsync(ct);
        await security.RunInTransactionAsync(async token =>
        {
            await administration.AuthenticateSectionAsync(adminToken, "connection", cancellationToken: token);
            var link = await links.FindAsync(id, token) ?? throw new ArgumentException("Unknown connection link.");
            link.Revoke(_clock.GetUtcNow());
        }, ct);
    }

    /// <summary>Runs inside the caller's connection transaction after password, profile and ban validation.</summary>
    public async Task<Guid> RecordAdmissionAsync(string code, Guid userId, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var link = await links.FindByCodeAsync(code, ct);
        if (link is null || !link.IsActive(now))
            throw new ConnectionSecurityException("The connection link is invalid or expired.",
                ApiErrorCodes.ConnectionLinkExpired);
        await links.RecordUseAsync(link.Id, userId, now, ct);
        return link.Id;
    }

    private TrackedConnectionLinkDto Project(TrackedConnectionLink link, long count, string baseLink)
    {
        return new TrackedConnectionLinkDto(link.Id, link.Name, baseLink + "&ref=" + Uri.EscapeDataString(link.Code),
            link.CreatedAt,
            link.ExpiresAt, link.RevokedAt, count, link.IsActive(_clock.GetUtcNow()));
    }
}
