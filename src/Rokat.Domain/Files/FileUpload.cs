using Rokat.Domain.Channels;

namespace Rokat.Domain.Files;

/// <summary>Indexes a resumable upload and reserves its expected bytes before staging begins.</summary>
public sealed class FileUpload
{
    private FileUpload()
    {
    }

    public FileUpload(Guid uploadId, string tusId, Guid userId, FileUploadPurpose purpose, Guid? channelId,
        string originalFileName, string contentType, long expectedLength, DateTimeOffset createdAt,
        TimeSpan? lifetime = null, string? idempotencyKey = null)
    {
        if (uploadId == Guid.Empty) throw new ArgumentException("An upload identity is required.", nameof(uploadId));
        ArgumentException.ThrowIfNullOrWhiteSpace(tusId);
        if (tusId.Trim().Length > 256) throw new ArgumentOutOfRangeException(nameof(tusId));
        if (userId == Guid.Empty) throw new ArgumentException("An upload owner is required.", nameof(userId));
        var specification = new FileUploadSpecification(purpose, channelId, originalFileName, contentType,
            expectedLength);
        var duration = lifetime ?? TimeSpan.FromHours(24);
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lifetime));
        var expiresAt = createdAt.ToUniversalTime().Add(duration);
        if (idempotencyKey?.Length > 128) throw new ArgumentOutOfRangeException(nameof(idempotencyKey));

        UploadId = uploadId;
        TusId = tusId.Trim();
        UserId = userId;
        Purpose = purpose;
        ChannelId = channelId;
        OriginalChannelId = channelId;
        OriginalFileName = specification.FileName;
        ContentType = specification.ContentType;
        // An omitted client key gets a unique internal value so independent uploads
        // never share an idempotency key, regardless of the database provider.
        IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? $"upload:{uploadId:N}" : idempotencyKey.Trim();
        ExpectedLength = expectedLength;
        ReservedBytes = expectedLength;
        CreatedAt = createdAt.ToUniversalTime();
        LastActivityAt = CreatedAt;
        ExpiresAt = expiresAt;
        State = FileUploadState.Active;
    }

    public Guid UploadId { get; private set; }
    public string TusId { get; private set; } = string.Empty;
    public Guid UserId { get; private set; }
    public FileUploadPurpose Purpose { get; private set; }
    public Guid? ChannelId { get; private set; }
    public Guid? OriginalChannelId { get; private set; }
    public string OriginalFileName { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = string.Empty;
    public string? IdempotencyKey { get; private set; }
    public long ExpectedLength { get; private set; }
    public long ReservedBytes { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset LastActivityAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? TerminalAt { get; private set; }
    public DateTimeOffset? TransportDeletedAt { get; private set; }
    public FileUploadState State { get; private set; }
    public Guid? FileId { get; private set; }

    private FileUploadSpecification GetSpecification()
    {
        return new FileUploadSpecification(Purpose, OriginalChannelId, OriginalFileName, ContentType, ExpectedLength);
    }

    /// <summary>Allows history retirement only after terminal transport bytes have been reclaimed.</summary>
    public void MarkTransportDeleted(DateTimeOffset at)
    {
        if (State is FileUploadState.Active or FileUploadState.Completing)
            throw new InvalidOperationException("An active upload still owns its transport.");
        TransportDeletedAt ??= at.ToUniversalTime();
    }

    /// <summary>Retires an upload with its deleted room while retaining the immutable command identity for cleanup retries.</summary>
    public void RetireFromDeletedChannel(Guid channelId, DateTimeOffset at)
    {
        if (channelId == Guid.Empty || OriginalChannelId != channelId ||
            (ChannelId != channelId && !(ChannelId is null && State == FileUploadState.Cancelled)))
            throw new FileRuleException(FileRuleFailure.Conflict, "The upload belongs to another channel.");
        if (State != FileUploadState.Cancelled) TerminalAt = at.ToUniversalTime();
        State = FileUploadState.Cancelled;
        ChannelId = null;
        FileId = null;
        ReservedBytes = 0;
    }

    public ChannelPermission GetRequiredPermissions()
    {
        return FileUploadSpecification.RequiredPermissionsFor(Purpose);
    }

    public void RequireSameIntent(FileUploadSpecification specification)
    {
        if (GetSpecification() != specification)
            throw new FileRuleException(FileRuleFailure.Conflict,
                "The upload idempotency key was already used for another file.");
    }

    public void RequireOwner(Guid userId)
    {
        if (UserId != userId)
            throw new FileRuleException(FileRuleFailure.Forbidden, "The upload belongs to another profile.");
    }

    public void RequireResumable(DateTimeOffset at)
    {
        if (State is not (FileUploadState.Active or FileUploadState.Completing))
            throw new FileRuleException(FileRuleFailure.Conflict, "The upload is no longer resumable.");
        if (ExpiresAt <= at)
            throw new FileRuleException(FileRuleFailure.UploadExpired, "The upload intent has expired.");
    }

    public Guid RequireCatalogSource(Guid userId)
    {
        RequireOwner(userId);
        if (State != FileUploadState.Completed || FileId is not { } fileId)
            throw new FileRuleException(FileRuleFailure.SourceUnavailable, "The upload is not ready.");
        if (Purpose == FileUploadPurpose.VoiceMessage)
            throw new FileRuleException(FileRuleFailure.InvalidRequest,
                "Voice uploads must be published as voice messages.");
        return fileId;
    }

    /// <summary>Binds the tus transport identifier after tusdotnet has created its resource.</summary>
    public void BindTusId(string tusId, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tusId);
        var normalized = tusId.Trim();
        if (normalized.Length > 256) throw new ArgumentOutOfRangeException(nameof(tusId));
        if (State != FileUploadState.Active)
            throw new InvalidOperationException("A finished upload cannot be rebound.");
        RequireResumable(at);
        if (TusId != UploadId.ToString("N") && TusId != normalized)
            throw new FileRuleException(FileRuleFailure.Conflict, "The upload already has a tus resource.");
        TusId = normalized;
    }

    public void Touch(DateTimeOffset at, TimeSpan? lifetime = null)
    {
        if (State != FileUploadState.Active)
            throw new InvalidOperationException("Only an active upload can be updated.");
        RequireResumable(at);
        if (lifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lifetime));
        var updatedAt = at.ToUniversalTime();
        var expiresAt = lifetime.HasValue ? updatedAt.Add(lifetime.Value) : ExpiresAt;
        LastActivityAt = updatedAt;
        ExpiresAt = expiresAt;
    }

    /// <summary>Durably reserves the file identity before bytes are promoted, allowing completion recovery after a crash.</summary>
    public void BeginCompleting(Guid fileId, DateTimeOffset at)
    {
        if (fileId == Guid.Empty) throw new ArgumentException("A file identity is required.", nameof(fileId));
        RequireResumable(at);
        if (State != FileUploadState.Active)
        {
            if (State == FileUploadState.Completing && FileId == fileId) return;
            throw new InvalidOperationException("Only an active upload can be completed.");
        }

        State = FileUploadState.Completing;
        FileId = fileId;
    }

    public void Complete(Guid fileId, DateTimeOffset at)
    {
        if (fileId == Guid.Empty) throw new ArgumentException("A file identity is required.", nameof(fileId));
        if (State is not (FileUploadState.Active or FileUploadState.Completing or FileUploadState.Completed))
            throw new InvalidOperationException("The upload is no longer active.");
        if (FileId.HasValue && FileId != fileId)
            throw new InvalidOperationException("The upload is already bound to another file object.");
        if (State == FileUploadState.Completed) return;
        RequireResumable(at);
        FileId = fileId;
        State = FileUploadState.Completed;
        LastActivityAt = at.ToUniversalTime();
        TerminalAt = LastActivityAt;
    }

    public void Cancel(DateTimeOffset at)
    {
        if (State == FileUploadState.Completed)
            throw new FileRuleException(FileRuleFailure.Conflict, "The upload has already completed.");
        if (State is not (FileUploadState.Active or FileUploadState.Completing)) return;

        State = FileUploadState.Cancelled;
        TerminalAt = at.ToUniversalTime();
        LastActivityAt = TerminalAt.Value;
    }

    public void Expire(DateTimeOffset at)
    {
        if (State is not (FileUploadState.Active or FileUploadState.Completing)) return;

        State = FileUploadState.Expired;
        LastActivityAt = at.ToUniversalTime();
        TerminalAt = LastActivityAt;
    }
}

public enum FileUploadPurpose
{
    Catalog,
    MessageAttachment,
    VoiceMessage
}

public enum FileUploadState
{
    Active,
    Completing,
    Completed,
    Cancelled,
    Expired
}
