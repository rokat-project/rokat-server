using System.Data;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Channel = Rokat.Domain.Channels.Channel;

namespace Rokat.Infrastructure.Files;

/// <summary>Persists upload intent and unfinished object mutations while the application holds the file-reference gate.</summary>
public sealed class EfFileUploadStore(
    RokatDbContext database,
    ChannelAuthorizationService authorization,
    TimeProvider? clock = null) : IFileUploadStore, IBotFileUploadStore
{
    public Task<FileUpload?> FindAsync(Guid uploadId, CancellationToken ct)
    {
        return database.FileUploads.SingleOrDefaultAsync(upload => upload.UploadId == uploadId, ct);
    }

    public Task<FileUpload?> FindByIdempotencyKeyAsync(Guid userId, string key, CancellationToken ct)
    {
        return database.FileUploads.AsNoTracking().SingleOrDefaultAsync(upload =>
            upload.UserId == userId && upload.IdempotencyKey == key, ct);
    }

    public async Task<(int Count, long ReservedBytes)> GetPendingUsageAsync(Guid userId, CancellationToken ct)
    {
        // The owner/state index and bounded projection keep even pre-existing excessive intent sets cheap.
        var reservations = await database.FileUploads.AsNoTracking()
            .Where(upload => upload.UserId == userId &&
                             (upload.State == FileUploadState.Active || upload.State == FileUploadState.Completing))
            .Select(upload => upload.ReservedBytes)
            .Take(UploadReservationBudget.MaximumPendingUploads + 1).ToListAsync(ct);
        var reservedBytes = reservations.Aggregate(0L, static (total, bytes) =>
            bytes > long.MaxValue - total ? long.MaxValue : total + bytes);
        return (reservations.Count, reservedBytes);
    }

    public Task<Channel?> FindChannelAsync(Guid channelId, CancellationToken ct)
    {
        return database.Channels.AsNoTracking().SingleOrDefaultAsync(channel => channel.Id == channelId, ct);
    }

    public async Task<FileUpload> CancelAsAdministratorAsync(SessionPrincipal actor, Guid uploadId, DateTimeOffset at,
        CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        try
        {
            var actorId = await Security.AdministrationStoreAccess.RequireAsync(database,
                actor.SessionId, ChannelPermission.ManageStorageLimits, clock ?? TimeProvider.System, ct);
            if (actorId != actor.UserId) throw new SessionRevokedException();
            var protection = new AdministrationProtection(database);
            var upload = await FindAsync(uploadId, ct) ??
                         throw new TextChannelException("FileNotFound", "The upload was not found.");
            await protection.RequireAsync(actorId, upload.UserId, true, ct);
            var pending = upload.FileId is { } fileId ? await FindFileAsync(fileId, ct) : null;
            upload.Cancel(at);
            if (pending is { State: FileObjectState.Completing })
                pending.MarkDeleting(at);
            await database.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return upload;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    public Task AddAsync(FileUpload upload, CancellationToken ct)
    {
        return AddCoreAsync(upload, null, ct);
    }

    public Task AddForBotAsync(FileUpload upload, SessionPrincipal actor, CancellationToken ct)
    {
        return AddCoreAsync(upload, actor, ct);
    }

    private async Task AddCoreAsync(FileUpload upload, SessionPrincipal? machine, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct, IsolationLevel.Serializable);
        try
        {
            var botInstallationId = await database.Users.AsNoTracking().Where(x => x.Id == upload.UserId)
                .Select(x => x.BotInstallationId).SingleOrDefaultAsync(ct);
            if (botInstallationId is not null)
            {
                if (machine is null || machine.UserId != upload.UserId ||
                    machine.BotInstallationId != botInstallationId ||
                    upload.Purpose != FileUploadPurpose.MessageAttachment)
                    throw new TextChannelException("BotPermissionNotGranted",
                        "Machine upload intents require their exact authenticated installation session.");
                await Bots.BotResourceAccess.RequireAsync(database, BotPrincipal.FromSession(machine),
                    "files.write", upload.ChannelId, null, clock ?? TimeProvider.System, ct);
            }

            if (upload.Purpose == FileUploadPurpose.Catalog)
            {
                await authorization.RequireServerAsync(upload.UserId, upload.GetRequiredPermissions(), ct);
            }
            else
            {
                var channel = await FindChannelAsync(upload.ChannelId!.Value, ct) ??
                              throw new TextChannelException("ChannelNotFound", "The channel was not found.");
                var permissions = await authorization.GetEffectiveAsync(upload.UserId, upload.ChannelId.Value, ct);
                ChannelAuthorizationService.Require(permissions.Permissions,
                    FileUploadSpecification.RequiredPermissionsFor(upload.Purpose, channel.Type));
                ChannelRuleErrors.Apply(() => FileUploadSpecification.RequireChannel(upload.Purpose, channel));
                await ForumMessageAccess.RequireWriteAsync(database, channel, permissions, ct);
            }

            database.FileUploads.Add(upload);
            await database.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    public Task<FileObject?> FindFileAsync(Guid fileId, CancellationToken ct)
    {
        return database.FileObjects.SingleOrDefaultAsync(file => file.FileId == fileId, ct);
    }

    public async Task SaveAsync(CancellationToken ct)
    {
        using var writeLease = await SqliteWriteGate.EnterAsync(database, ct);
        try
        {
            await database.SaveChangesAsync(ct);
        }
        catch
        {
            database.ChangeTracker.Clear();
            throw;
        }
    }
}
