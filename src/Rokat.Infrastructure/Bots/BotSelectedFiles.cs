using Microsoft.EntityFrameworkCore;
using Rokat.Contracts;
using Rokat.Domain.Bots;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Bots;

/// <summary>Authorizes actor-submitted uploads and creates short-lived installation-bound attachment grants.</summary>
public static class BotSelectedFiles
{
    /// <summary>Creates download grants only for completed uploads explicitly submitted by this interaction's authenticated human.</summary>
    public static async Task<IReadOnlyList<BotSelectedFileDto>> GrantAsync(RokatDbContext database,
        BotInstallation installation, BotInteraction interaction, IReadOnlyCollection<Guid> uploadIds,
        CancellationToken ct)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Selected files must be granted in the interaction transaction.");
        if (uploadIds.Count > FileUploadPolicyDto.MaximumAttachmentsPerMessage || uploadIds.Any(x => x == Guid.Empty))
            throw new Rokat.Application.Channels.TextChannelException("InvalidRequest",
                "The selected attachments are invalid.");
        if (uploadIds.Count == 0) return [];
        var uploads = await database.FileUploads.AsNoTracking().Where(x => uploadIds.Contains(x.UploadId) &&
                                                                           x.UserId == interaction.UserId &&
                                                                           x.ChannelId == interaction.ChannelId &&
                                                                           x.Purpose == FileUploadPurpose
                                                                               .MessageAttachment &&
                                                                           x.State == FileUploadState.Completed &&
                                                                           x.FileId != null).ToArrayAsync(ct);
        if (uploads.Length != uploadIds.Distinct().Count())
            throw new Rokat.Application.Channels.TextChannelException("FileSourceUnavailable",
                "A selected upload is unavailable.");
        var fileIds = uploads.Select(x => x.FileId!.Value).ToArray();
        var files = await database.FileObjects.AsNoTracking()
            .Where(x => fileIds.Contains(x.FileId) && x.State == FileObjectState.Ready)
            .ToDictionaryAsync(x => x.FileId, ct);
        if (files.Count != fileIds.Distinct().Count())
            throw new Rokat.Application.Channels.TextChannelException("FileSourceUnavailable",
                "A selected file is unavailable.");
        var existing = await database.BotSelectedFileGrants
            .Where(x => x.InstallationId == installation.Id && x.InteractionId == interaction.Id)
            .ToDictionaryAsync(x => x.UploadId, ct);
        var results = new List<BotSelectedFileDto>();
        foreach (var upload in uploads)
        {
            if (!existing.TryGetValue(upload.UploadId, out var grant))
            {
                grant = new BotSelectedFileGrant(Guid.NewGuid(), installation.Id, interaction.Id, interaction.UserId,
                    interaction.ChannelId,
                    upload.UploadId, upload.FileId!.Value, installation.AuthorizationGeneration, interaction.ExpiresAt,
                    interaction.AllowSelectedFilePublication);
                database.BotSelectedFileGrants.Add(grant);
            }

            results.Add(new BotSelectedFileDto(grant.Id, grant.FileId, upload.OriginalFileName, upload.ContentType,
                files[grant.FileId].Size, grant.ExpiresAt, grant.AllowPublication));
        }

        return results;
    }
}
