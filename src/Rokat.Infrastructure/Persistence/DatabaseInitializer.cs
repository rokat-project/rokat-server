using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Moderation;
using Rokat.Domain.Operations;
using Rokat.Domain.Network;
using Rokat.Infrastructure.Security;
using Rokat.Contracts.Transport;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Creates the current schema and initializes the server identity and temporary first-connect password.</summary>
public sealed class DatabaseInitializer
{
    private readonly RokatDbContext _database;
    private readonly SetupPasswordFileStore _setupPasswordFile;
    private readonly ITokenGenerator _tokenGenerator;
    private readonly ITokenDigest _tokenDigest;
    private readonly TokenDigestKeyStore? _tokenDigestKeys;
    private readonly TimeProvider _timeProvider;
    private readonly ISecretHasher _secretHasher;
    private readonly DataStorageDefaults _storageDefaults;
    private readonly ServerRuntimeSettingsDefaults _runtimeDefaults;

    public DatabaseInitializer(
        RokatDbContext database,
        SetupPasswordFileStore? setupPasswordFile = null,
        ITokenGenerator? tokenGenerator = null,
        ITokenDigest? tokenDigest = null,
        TimeProvider? timeProvider = null,
        TokenDigestKeyStore? tokenDigestKeys = null,
        ISecretHasher? secretHasher = null,
        DataStorageDefaults? storageDefaults = null,
        ServerRuntimeSettingsDefaults? runtimeDefaults = null)
    {
        _database = database;
        _setupPasswordFile = setupPasswordFile ?? new SetupPasswordFileStore(Path.Combine(".local", "server-secrets"));
        _tokenGenerator = tokenGenerator ?? new RandomTokenGenerator();
        _tokenDigestKeys = tokenDigestKeys ?? (tokenDigest is null
            ? new TokenDigestKeyStore(Path.GetDirectoryName(_setupPasswordFile.FilePath)!)
            : null);
        _tokenDigest = tokenDigest ?? new HmacTokenDigest(_tokenDigestKeys!);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _secretHasher = secretHasher ?? new PasswordHasherAdapter();
        _storageDefaults = storageDefaults ?? new DataStorageDefaults();
        _runtimeDefaults = runtimeDefaults ?? new ServerRuntimeSettingsDefaults();
    }

    /// <summary>Initializes the database and returns the validated, persisted public transport identity.</summary>
    public async Task<ServerIdentity> InitializeAsync(string initialName, CancellationToken cancellationToken)
    {
        ServerIdentity? identity = null;
        await using var connection = await DatabaseConnectionLease.OpenAsync(_database, cancellationToken);
        await new DatabaseSchemaManager(_database).EnsureReadyAsync(cancellationToken);
        var settings = await _database.ServerSettings.SingleOrDefaultAsync(cancellationToken);
        var directory = Path.GetDirectoryName(_setupPasswordFile.FilePath)!;
        if (settings is null)
        {
            ServerSettings.ValidateName(initialName);
            if (File.Exists(Path.Combine(directory, TransportKeyFile.Name)) &&
                await _setupPasswordFile.ReadAsync(cancellationToken) is null)
                throw new InvalidDataException("A transport identity already exists. Restore the matching database.");
        }
        else
        {
            using var persisted = TransportKeyFile.Load(directory);
            if (persisted.Identity.InstanceId != settings.InstanceId ||
                persisted.Identity.PublicKey != settings.TransportIdentityKey)
                throw new InvalidDataException("Transport identity does not match the database.");
            identity = persisted.Identity;
        }
        if (!await _database.NewsChannelSettings.AnyAsync(cancellationToken))
        {
            _database.NewsChannelSettings.Add(new NewsChannelSetting(null));
            await _database.SaveChangesAsync(cancellationToken);
        }

        if (!await _database.ForumQuotaState.AnyAsync(cancellationToken))
        {
            _database.ForumQuotaState.Add(new ForumQuotaState());
            await _database.SaveChangesAsync(cancellationToken);
        }

        if (!await _database.AutoModSettings.AnyAsync(cancellationToken))
        {
            _database.AutoModSettings.Add(new AutoModSettings());
            await _database.SaveChangesAsync(cancellationToken);
        }

        if (!await _database.NetworkSettings.AnyAsync(cancellationToken))
        {
            _database.NetworkSettings.Add(new NetworkSettings());
            await _database.SaveChangesAsync(cancellationToken);
        }

        _tokenDigestKeys?.EnsureInitialized(!await _database.ProfileCredentials.AnyAsync(cancellationToken) &&
                                            !await _database.AuthSessions.AnyAsync(cancellationToken));
        if (settings is null)
        {
            // Publish the secret before the database commit so a stopped initialization can reuse it.
            var password = await _setupPasswordFile.ReadAsync(cancellationToken);
            if (password is null)
            {
                password = _tokenGenerator.GenerateBase64Url(SetupPasswordFileStore.PasswordByteLength);
                await _setupPasswordFile.WriteNewAsync(password, cancellationToken);
            }

            if (!SetupPasswordFileStore.IsValidPassword(password))
                throw new InvalidOperationException("The persisted setup password has an invalid format.");
            using var created = File.Exists(Path.Combine(directory, TransportKeyFile.Name))
                ? TransportKeyFile.Load(directory)
                : TransportKeyFile.Create(directory, Guid.NewGuid());
            settings = new ServerSettings(created.Identity.InstanceId, initialName);
            settings.BindTransportIdentity(created.Identity.PublicKey);
            identity = created.Identity;
            await using var transaction = await _database.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                _storageDefaults.ApplyTo(settings);
                settings.SetRuntimeSettings(_runtimeDefaults.VoiceRoomCapacity,
                    _runtimeDefaults.MaximumVoiceRooms, _runtimeDefaults.MaximumVoicePeers,
                    _runtimeDefaults.MaximumActiveForumTopics, _runtimeDefaults.DefaultBotTimeZone);
                settings.InitializeBootstrapPassword(_secretHasher.Hash(password));
                _database.ServerSettings.Add(settings);
                await _database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await RollbackInitializationAsync(transaction);
                throw;
            }
        }

        if (settings.BootstrapPasswordHash is { } bootstrapHash)
        {
            var password = await _setupPasswordFile.ReadAsync(cancellationToken);
            if (password is null || !SetupPasswordFileStore.IsValidPassword(password) ||
                !_secretHasher.Verify(password, bootstrapHash))
                throw new InvalidOperationException(
                    "The setup password file is missing or does not match the database.");
        }
        else
        {
            // The committed database is authoritative: an old file must never reactivate setup.
            await _setupPasswordFile.DeleteAsync(cancellationToken);
        }

        // Complete a key rotation interrupted before durable session revocation.
        var activeSessions = await _database.AuthSessions.Where(session => session.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var session in activeSessions.Where(session => !_tokenDigest.IsCurrent(session.AccessTokenHash)))
            session.Revoke(_timeProvider.GetUtcNow());
        await _database.SaveChangesAsync(cancellationToken);
        await EnsureServerDefaultsAsync(settings.SetupCompleted, cancellationToken);
        return identity ?? throw new InvalidDataException("Transport identity is unavailable.");
    }

    private async Task EnsureServerDefaultsAsync(bool setupCompleted, CancellationToken cancellationToken)
    {
        await using var transaction = await _database.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await EnsureEveryoneRoleAsync(setupCompleted, cancellationToken);
            if (!await _database.FileStorageSettings.AnyAsync(cancellationToken))
                _database.FileStorageSettings.Add(new FileStorageSettings());

            await _database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await RollbackInitializationAsync(transaction);
            throw;
        }
    }

    private async Task EnsureEveryoneRoleAsync(bool setupCompleted, CancellationToken cancellationToken)
    {
        if (await _database.Roles.AnyAsync(role => role.Id == ChannelDefaults.EveryoneRoleId, cancellationToken))
            return;
        if (setupCompleted && await _database.Roles.AnyAsync(
                role => role.Name == ChannelDefaults.EveryoneRoleName, cancellationToken))
            throw new InvalidOperationException("The default Everyone role has an unexpected identity.");

        _database.Roles.Add(new Role(ChannelDefaults.EveryoneRoleId, ChannelDefaults.EveryoneRoleName,
            ChannelDefaults.EveryonePermissions));
    }

    private async Task RollbackInitializationAsync(IDbContextTransaction transaction)
    {
        await transaction.RollbackAsync(CancellationToken.None);
        var entries = _database.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
            .ToArray();
        foreach (var entry in entries) entry.State = EntityState.Detached;
    }
}
