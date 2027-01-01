using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Operations;

/// <summary>Atomically persists current runtime limits and publishes them after commit.</summary>
public sealed class SqliteAdminRuntimeSettingsStore(RokatDbContext database, TimeProvider clock,
    ServerRuntimeSettingsDefaults bounds, ServerRuntimeSettingsControl control, ForumLimits forumLimits)
    : IAdminRuntimeSettingsStore
{
    public async Task<RuntimeSettingsValues> GetAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        _ = await AdministrationStoreAccess.RequireAsync(database, sessionId,
            ChannelPermission.ManageServerSettings, clock, cancellationToken);
        var settings = await database.ServerSettings.AsNoTracking().Select(item => new RuntimeSettingsValues(
            item.RuntimeSettingsVersion, item.MaximumVoiceParticipantsPerRoom,
            item.MaximumActiveVoiceRooms, item.MaximumActiveVoicePeers,
            item.MaximumActiveForumTopics, item.DefaultBotTimeZone)).SingleAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return settings;
    }

    public async Task<RuntimeSettingsValues> UpdateAsync(Guid sessionId, UpdateRuntimeSettingsCommand request,
        CancellationToken cancellationToken = default)
    {
        if (request.RequestId == Guid.Empty || request.ExpectedVersion < 1 ||
            request.MaximumVoiceParticipantsPerRoom is < 2 ||
            request.MaximumVoiceParticipantsPerRoom > bounds.VoiceRoomCapacity ||
            request.MaximumActiveVoiceRooms is < 1 || request.MaximumActiveVoiceRooms > bounds.MaximumVoiceRooms ||
            request.MaximumActiveVoicePeers is < 1 || request.MaximumActiveVoicePeers > bounds.MaximumVoicePeers ||
            request.MaximumActiveForumTopics is < 1 or > 100_000)
            throw new TextChannelException("InvalidRequest", "One or more server limits are outside the available range.");
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(request.DefaultBotTimeZone); }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            throw new TextChannelException("InvalidRequest", "Choose a time zone supported by this server.", exception);
        }

        await control.AdmissionGate.WaitAsync(cancellationToken);
        try
        {
            using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
            await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
            ServerSettings? settings = null;
            AuditEntry? audit = null;
            try
            {
                var actorId = await AdministrationStoreAccess.RequireAsync(database, sessionId,
                    ChannelPermission.ManageServerSettings, clock, cancellationToken);
                settings = await database.ServerSettings.SingleAsync(cancellationToken);
                await database.Entry(settings).ReloadAsync(cancellationToken);
                if (settings.RuntimeSettingsVersion != request.ExpectedVersion)
                    throw new TextChannelException("Conflict", "Server settings changed. Reload them before saving.");

                var changed = settings.MaximumVoiceParticipantsPerRoom != request.MaximumVoiceParticipantsPerRoom ||
                              settings.MaximumActiveVoiceRooms != request.MaximumActiveVoiceRooms ||
                              settings.MaximumActiveVoicePeers != request.MaximumActiveVoicePeers ||
                              settings.MaximumActiveForumTopics != request.MaximumActiveForumTopics ||
                              !string.Equals(settings.DefaultBotTimeZone, request.DefaultBotTimeZone, StringComparison.Ordinal);
                if (changed)
                {
                    settings.SetRuntimeSettings(request.MaximumVoiceParticipantsPerRoom,
                        request.MaximumActiveVoiceRooms, request.MaximumActiveVoicePeers,
                        request.MaximumActiveForumTopics, request.DefaultBotTimeZone);
                    audit = new AuditEntry(Guid.NewGuid(), actorId, "Admin.RuntimeSettingsChanged",
                        settings.InstanceId, clock.GetUtcNow());
                    database.AuditEntries.Add(audit);
                    await database.SaveChangesAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
                if (changed)
                {
                    control.Apply(settings.RuntimeSettingsVersion, settings.MaximumVoiceParticipantsPerRoom,
                        settings.MaximumActiveVoiceRooms, settings.MaximumActiveVoicePeers,
                        settings.MaximumActiveForumTopics, settings.DefaultBotTimeZone);
                    forumLimits.MaximumActivePosts = settings.MaximumActiveForumTopics;
                }
                return Snapshot(settings);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                if (settings is not null) database.Entry(settings).State = EntityState.Detached;
                if (audit is not null) database.Entry(audit).State = EntityState.Detached;
                throw;
            }
        }
        finally { control.AdmissionGate.Release(); }
    }

    private static RuntimeSettingsValues Snapshot(ServerSettings settings) => new(settings.RuntimeSettingsVersion,
        settings.MaximumVoiceParticipantsPerRoom, settings.MaximumActiveVoiceRooms,
        settings.MaximumActiveVoicePeers, settings.MaximumActiveForumTopics, settings.DefaultBotTimeZone);
}
