using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Operations;

/// <summary>Persists server appearance and its administrator audit entry in one transaction.</summary>
public sealed class SqliteServerAppearanceStore(RokatDbContext database, IFileUploadAdmission? uploadAdmission = null)
    : IServerAppearanceStore
{
    public Task<ServerAppearanceRecord> ReadAsync(CancellationToken cancellationToken = default)
    {
        return database.ServerSettings.AsNoTracking().Where(settings => settings.Id == 1)
            .Select(ServerAppearanceProjection.Record).SingleAsync(cancellationToken);
    }

    public Task<ServerCoverMedia?> ReadBannerAsync(CancellationToken cancellationToken = default)
    {
        return database.ServerSettings.AsNoTracking().Where(settings => settings.Id == 1)
            .Select(settings => settings.BannerImage == null
                ? null
                : new ServerCoverMedia(settings.BannerImage, settings.BannerContentType))
            .SingleAsync(cancellationToken);
    }

    public Task<ServerBannerSourceDto?> ReadBannerSourceAsync(CancellationToken cancellationToken = default)
    {
        return database.ServerSettings.AsNoTracking().Where(settings => settings.Id == 1)
            .Join(database.ServerBannerOriginals.AsNoTracking(), settings => settings.Id, original => original.Id,
                (settings, original) => new ServerBannerSourceDto(settings.AppearanceVersion, original.Content,
                    new ProfileCropDto(settings.BannerCropX, settings.BannerCropY, settings.BannerCropScale)))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public Task<ServerCoverMedia?> ReadCoverAsync(CancellationToken cancellationToken = default)
    {
        return database.ServerSettings.AsNoTracking().Where(settings => settings.Id == 1)
            .Select(settings => settings.CoverImage == null || settings.CoverContentType == null
                ? null
                : new ServerCoverMedia(settings.CoverImage, settings.CoverContentType))
            .SingleAsync(cancellationToken);
    }

    public Task<ServerCoverSourceDto?> ReadCoverSourceAsync(CancellationToken cancellationToken = default)
    {
        return database.ServerSettings.AsNoTracking().Where(settings => settings.Id == 1)
            .Join(database.ServerCoverOriginals.AsNoTracking(), settings => settings.Id, original => original.Id,
                (settings, original) => new ServerCoverSourceDto(settings.AppearanceVersion, original.Content,
                    new ProfileCropDto(settings.CoverCropX, settings.CoverCropY, settings.CoverCropScale)))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<ServerAppearanceRecord> PublishAsync(Guid adminSessionId, PublishServerAppearanceCommand command,
        CancellationToken cancellationToken = default)
    {
        if ((command.BannerContent is not null || command.CoverContent is not null) && uploadAdmission is not null)
            await uploadAdmission.RequireNewUploadAsync(cancellationToken);
        if (command.RemoveBanner && (command.BannerContent is not null || command.BannerCrop is not null))
            throw new ArgumentException("A removed banner cannot also be replaced or cropped.");
        var source = command.BannerContent;
        var crop = command.BannerCrop ?? new ProfileCropDto();
        ServerCoverMedia? banner = null;
        if (source is not null || command.BannerCrop is not null)
        {
            source ??= await database.ServerBannerOriginals.AsNoTracking().Where(original => original.Id == 1)
                .Select(original => original.Content).SingleOrDefaultAsync(cancellationToken);
            if (source is null) throw new ArgumentException("Choose a server image before cropping.");
            banner = await ServerBannerProcessor.PrepareAsync(source, crop, cancellationToken);
        }

        if (command.RemoveCover && (command.CoverContent is not null || command.CoverCrop is not null))
            throw new ArgumentException("A removed cover cannot also be replaced or cropped.");
        var coverSource = command.CoverContent;
        var coverCrop = command.CoverCrop ?? new ProfileCropDto();
        byte[]? cover = null;
        string? coverContentType = null;
        if (coverSource is not null || command.CoverCrop is not null)
        {
            if (!ServerBannerCropPolicy.IsValid(coverCrop))
                throw new ArgumentException("Invalid server cover crop.");
            coverSource ??= await database.ServerCoverOriginals.AsNoTracking().Where(original => original.Id == 1)
                .Select(original => original.Content).SingleOrDefaultAsync(cancellationToken);
            if (coverSource is null) throw new ArgumentException("Choose a server cover before cropping.");
            (cover, coverContentType) = await AvatarFileStorage.PrepareBannerAsync(coverSource, cancellationToken);
        }

        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        ServerSettings? settings = null;
        AuditEntry? audit = null;
        ServerBannerOriginal? original = null;
        ServerCoverOriginal? coverOriginal = null;
        try
        {
            var actorId = await AdministrationStoreAccess.RequireAsync(database, adminSessionId,
                ChannelPermission.ManageServerAppearance, TimeProvider.System,
                cancellationToken);
            settings = await database.ServerSettings.SingleAsync(cancellationToken);
            if (settings.AppearanceVersion != command.ExpectedVersion)
                throw Conflict();
            settings.PublishAppearance(command.LightAccentColor, command.DarkAccentColor, command.Description,
                command.Rules, banner?.Content, command.RemoveBanner,
                source is null || banner is null ? null : new ServerBannerSource(source, crop.X, crop.Y, crop.Scale)
                { PublishedContentType = banner.ContentType },
                cover, command.RemoveCover,
                coverSource is null || coverContentType is null
                    ? null
                    : new ServerCoverSource(coverSource, coverContentType, coverCrop.X, coverCrop.Y, coverCrop.Scale),
                command.CoverColor);
            if (banner is not null || command.RemoveBanner)
            {
                original = await database.ServerBannerOriginals.SingleOrDefaultAsync(cancellationToken);
                if (command.RemoveBanner)
                {
                    if (original is not null) database.ServerBannerOriginals.Remove(original);
                }
                else if (source is not null)
                {
                    if (original is null)
                    {
                        original = new ServerBannerOriginal(source);
                        database.ServerBannerOriginals.Add(original);
                    }
                    else
                    {
                        original.Replace(source);
                    }
                }
            }

            if (cover is not null || command.RemoveCover)
            {
                coverOriginal = await database.ServerCoverOriginals.SingleOrDefaultAsync(cancellationToken);
                if (command.RemoveCover)
                {
                    if (coverOriginal is not null) database.ServerCoverOriginals.Remove(coverOriginal);
                }
                else if (coverSource is not null)
                {
                    if (coverOriginal is null)
                    {
                        coverOriginal = new ServerCoverOriginal(coverSource);
                        database.ServerCoverOriginals.Add(coverOriginal);
                    }
                    else
                    {
                        coverOriginal.Replace(coverSource);
                    }
                }
            }

            audit = new AuditEntry(Guid.NewGuid(), actorId, "Admin.ServerAppearancePublished",
                settings.InstanceId, DateTimeOffset.UtcNow);
            database.AuditEntries.Add(audit);
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServerAppearanceProjection.Map(settings);
        }
        catch (Exception exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (settings is not null) database.Entry(settings).State = EntityState.Detached;
            if (audit is not null) database.Entry(audit).State = EntityState.Detached;
            if (original is not null) database.Entry(original).State = EntityState.Detached;
            if (coverOriginal is not null) database.Entry(coverOriginal).State = EntityState.Detached;
            if (exception is DbUpdateConcurrencyException || DatabaseFailure.IsWriteConflict(exception))
                throw Conflict(exception);
            throw;
        }
    }

    private static ConnectionSecurityException Conflict()
    {
        return new ConnectionSecurityException("Server appearance changed since the draft was loaded.", "Conflict");
    }

    private static ConnectionSecurityException Conflict(Exception innerException)
    {
        return new ConnectionSecurityException("Server appearance changed since the draft was loaded.", "Conflict",
            innerException);
    }
}
