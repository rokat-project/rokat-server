using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Domain.Bots;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Bots;

/// <summary>Deduplicates bot media mutations and reissues tokens only for the exact surviving admission recorded by the original operation.</summary>
public sealed class BotMediaCommandService(
    RokatDbContext database,
    IBotAccessStore access,
    MediaSessionService media,
    IBotMediaAdmissionGuard guard,
    IMediaSessionTokenIssuer issuer,
    BotMediaMutationGate gate,
    TimeProvider clock)
{
    public Task<(MediaSessionAccess Access, MediaAccessToken Token)> EnterAsync(BotPrincipal actor,
        EnterMediaSessionRequest request, CancellationToken ct)
    {
        if (request.ExpectedExistingSessionId.HasValue) throw Error("InvalidRequest");
        return GrantAsync(actor, request.RequestId, "Enter", request,
            () => media.EnterAsync(actor.ToSessionPrincipal(), request.ChannelId, ct), ct);
    }

    public async Task LeaveAsync(BotPrincipal actor, Guid admissionId, LeaveMediaSessionRequest request,
        CancellationToken ct)
    {
        if (request.SessionId != admissionId) throw Error("InvalidRequest");
        using var lease = await gate.EnterAsync(actor.InstallationId, ct);
        var (operation, created) =
            await ReserveAsync(actor, request.RequestId, "Leave", new { admissionId, request }, ct);
        if (!created)
        {
            RequireCompleted(operation);
            return;
        }

        try
        {
            await media.LeaveAsync(actor.ToSessionPrincipal(), admissionId);
            await CompleteAsync(actor, operation.RequestId, admissionId);
        }
        catch (Exception e)
        {
            await RecordFailureAsync(actor, operation.RequestId, e);
            throw;
        }
    }

    private async Task<(MediaSessionAccess Access, MediaAccessToken Token)> GrantAsync(BotPrincipal actor,
        Guid requestId,
        string kind, object payload, Func<Task<(MediaSessionAccess Access, MediaAccessToken Token)>> execute,
        CancellationToken ct)
    {
        using var lease = await gate.EnterAsync(actor.InstallationId, ct);
        var (operation, created) = await ReserveAsync(actor, requestId, kind, payload, ct);
        if (!created)
        {
            RequireCompleted(operation);
            if (operation.AdmissionId is not { } id) throw Error("BotMediaOperationInterrupted");
            var current = await guard.GetBotAccessAsync(actor, id, ct);
            return (current, issuer.Create(current));
        }

        try
        {
            var (admission, _) = await execute();
            await CompleteAsync(actor, operation.RequestId, admission.SessionId);
            // A token is never a receipt: derive its permissions from the current exact owned admission again.
            var current = await guard.GetBotAccessAsync(actor, admission.SessionId, ct);
            return (current, issuer.Create(current));
        }
        catch (Exception e)
        {
            await RecordFailureAsync(actor, operation.RequestId, e);
            throw;
        }
    }

    private async Task<(BotMediaOperation Operation, bool Created)> ReserveAsync(BotPrincipal actor, Guid requestId,
        string kind, object payload, CancellationToken ct)
    {
        if (requestId == Guid.Empty) throw Error("InvalidRequest");
        var fingerprint =
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { kind, payload })));
        await using var tx = await database.BeginChannelMutationAsync(ct);
        await access.RequireRuntimeAsync(actor, ct);
        var operation =
            await database.BotMediaOperations.SingleOrDefaultAsync(
                x => x.InstallationId == actor.InstallationId && x.RequestId == requestId, ct);
        if (operation is not null)
        {
            if (operation.Fingerprint != fingerprint || operation.Kind != kind ||
                operation.SessionId != actor.SessionId ||
                operation.AuthorizationGeneration != actor.AuthorizationGeneration) throw Error("BotRequestConflict");
            await tx.CommitAsync(ct);
            return (operation, false);
        }

        if (await database.BotMediaOperations.CountAsync(
                x => x.InstallationId == actor.InstallationId && x.State == "Pending", ct) >= 32)
            throw Error("RateLimited");
        operation = new BotMediaOperation(actor.InstallationId, requestId, actor.SessionId,
            actor.AuthorizationGeneration, kind, fingerprint, clock.GetUtcNow());
        database.BotMediaOperations.Add(operation);
        await database.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (operation, true);
    }

    private async Task CompleteAsync(BotPrincipal actor, Guid requestId, Guid? admissionId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var tx = await database.BeginChannelMutationAsync(deadline.Token);
        await access.RequireRuntimeAsync(actor, deadline.Token);
        var operation =
            await database.BotMediaOperations.SingleAsync(
                x => x.InstallationId == actor.InstallationId && x.RequestId == requestId, deadline.Token);
        operation.Complete(admissionId);
        await database.SaveChangesAsync(deadline.Token);
        await tx.CommitAsync(deadline.Token);
    }

    private async Task RecordFailureAsync(BotPrincipal actor, Guid requestId, Exception failure)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            database.ChangeTracker.Clear();
            await using var tx = await database.BeginChannelMutationAsync(deadline.Token);
            var operation = await database.BotMediaOperations.SingleOrDefaultAsync(
                x => x.InstallationId == actor.InstallationId && x.RequestId == requestId, deadline.Token);
            if (operation is not null)
            {
                operation.Fail(failure is MediaAccessException mediaFailure
                    ? mediaFailure.Code
                    : "BotMediaOperationInterrupted");
                await database.SaveChangesAsync(deadline.Token);
            }

            await tx.CommitAsync(deadline.Token);
        }
        catch (Exception)
        {
            /* The durable Pending record forbids repeating an uncertain side effect after a storage failure. */
        }
    }

    private static void RequireCompleted(BotMediaOperation operation)
    {
        if (operation.State == "Failed")
            throw new MediaAccessException(operation.ErrorCode ?? "BotMediaOperationInterrupted");
        if (operation.State != "Completed") throw Error("BotMediaOperationInterrupted");
    }

    private static TextChannelException Error(string code)
    {
        return new TextChannelException(code,
            "The media request was changed or its original outcome is no longer available.");
    }
}
