using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Diagnostics;
using tusdotnet.Interfaces;
using tusdotnet.Models;
using tusdotnet.Models.Configuration;
using tusdotnet.Models.Expiration;
using tusdotnet.Stores;

namespace Rokat.Server.Files;

/// <summary>Builds a tusdotnet configuration that binds every transport operation to a Rokat upload intent.</summary>
public static class TusFileEndpoints
{
    public static DefaultTusConfiguration Create(HttpContext httpContext, string uploadsRoot, long maximumFileSizeBytes,
        TimeSpan uploadLifetime)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadsRoot);
        return new DefaultTusConfiguration
        {
            Store = new TusDiskStore(uploadsRoot),
            MaxAllowedUploadSizeInBytesLong = maximumFileSizeBytes,
            Expiration = new SlidingExpiration(uploadLifetime),
            Events = new Events
            {
                OnBeforeCreateAsync = BeforeCreateAsync,
                OnCreateCompleteAsync = CreateCompleteAsync,
                OnAuthorizeAsync = AuthorizeAsync,
                OnBeforeWriteAsync = context => BeforeWriteAsync(context, uploadLifetime),
                OnFileCompleteAsync = FileCompleteAsync,
                OnBeforeDeleteAsync = BeforeDeleteAsync
            }
        };
    }

    private static async Task BeforeCreateAsync(BeforeCreateContext context)
    {
        if (context.UploadLengthIsDeferred || context.UploadLength < 0)
        {
            context.FailRequest(HttpStatusCode.BadRequest,
                "Upload-Length is required; deferred length is not supported.");
            return;
        }

        if (context.FileConcatenation is not null)
        {
            context.FailRequest(HttpStatusCode.BadRequest, "Upload-Concat is not supported.");
            return;
        }

        if (!TryIntentId(context.Metadata, out var uploadId))
        {
            context.FailRequest(HttpStatusCode.BadRequest, "rokat-upload-id metadata is required.");
            return;
        }

        using var lease = await FileReferenceGate.EnterAsync(context.CancellationToken);
        await using var scope = context.HttpContext.RequestServices.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        using var writeLease = await SqliteWriteGate.EnterAsync(database, context.CancellationToken);
        await using var connection = await DatabaseConnectionLease.OpenAsync(database, context.CancellationToken);
        var upload =
            await database.FileUploads.SingleOrDefaultAsync(x => x.UploadId == uploadId, context.CancellationToken);
        if (upload is null || upload.State != FileUploadState.Active || upload.TusId != uploadId.ToString("N"))
        {
            context.FailRequest(HttpStatusCode.Conflict, "The upload intent is not active.");
            return;
        }

        if (upload.ExpectedLength != context.UploadLength)
        {
            context.FailRequest(HttpStatusCode.BadRequest, "Upload-Length does not match the upload intent.");
            return;
        }

        if (upload.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            context.FailRequest(HttpStatusCode.Conflict, "The upload intent has expired.");
            return;
        }

        var userId = CurrentUserId(context.HttpContext);
        if (upload.UserId != userId || !await FileUploadAuthorization.HasPermissionAsync(database, upload, userId,
                context.CancellationToken))
        {
            context.FailRequest(HttpStatusCode.Forbidden, "The upload is not permitted for this session.");
        }
        else if (!string.IsNullOrWhiteSpace(context.FileId))
        {
            // Reserve the generated Tus id before Tus writes its first metadata file.
            // A concurrent POST for the same intent then fails instead of creating a second resource.
            upload.BindTusId(context.FileId, DateTimeOffset.UtcNow);
            await database.SaveChangesAsync(context.CancellationToken);
        }
    }

    private static async Task CreateCompleteAsync(CreateCompleteContext context)
    {
        if (!TryIntentId(context.Metadata, out var uploadId)) return;
        await using var scope = context.HttpContext.RequestServices.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        await using var connection = await DatabaseConnectionLease.OpenAsync(database, context.CancellationToken);
        try
        {
            using var referenceLease = await FileReferenceGate.EnterAsync(context.CancellationToken);
            using var writeLease = await SqliteWriteGate.EnterAsync(database, context.CancellationToken);
            var upload =
                await database.FileUploads.SingleOrDefaultAsync(x => x.UploadId == uploadId, context.CancellationToken);
            if (upload is null)
                throw new FileRuleException(FileRuleFailure.SourceUnavailable, "The upload intent no longer exists.");
            upload.BindTusId(context.FileId, DateTimeOffset.UtcNow);
            await database.SaveChangesAsync(context.CancellationToken);
        }
        catch (Exception exception) when (exception is FileRuleException or InvalidOperationException)
        {
            // Two POSTs may both pass validation before Tus creates either resource. Only one
            // may bind; the rejected resource must never remain addressable through its metadata.
            if (context.Store is ITusTerminationStore termination)
                await termination.DeleteFileAsync(context.FileId, CancellationToken.None);
            throw;
        }
    }

    private static async Task AuthorizeAsync(AuthorizeContext context)
    {
        if (context.HttpContext.Items[typeof(SessionPrincipal)] is not SessionPrincipal principal)
        {
            context.FailRequest(HttpStatusCode.Unauthorized);
            return;
        }

        if (context.Intent is IntentType.CreateFile or IntentType.GetOptions)
            return;

        await using var scope = context.HttpContext.RequestServices.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        await using var connection = await DatabaseConnectionLease.OpenAsync(database, context.CancellationToken);
        var upload = await FindUploadAsync(context.FileId, database, context.CancellationToken);
        if (upload is null || upload.UserId != principal.UserId)
        {
            context.FailRequest(HttpStatusCode.Forbidden);
            return;
        }

        try
        {
            upload.RequireResumable(DateTimeOffset.UtcNow);
        }
        catch (FileRuleException exception)
        {
            context.FailRequest(HttpStatusCode.Conflict, exception.Message);
            return;
        }

        if (!await FileUploadAuthorization.HasPermissionAsync(database, upload, principal.UserId,
                context.CancellationToken))
            context.FailRequest(HttpStatusCode.Forbidden);
    }

    private static async Task BeforeWriteAsync(BeforeWriteContext context, TimeSpan uploadLifetime)
    {
        using var lease = await FileReferenceGate.EnterAsync(context.CancellationToken);
        await using var scope = context.HttpContext.RequestServices.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        using var writeLease = await SqliteWriteGate.EnterAsync(database, context.CancellationToken);
        await using var connection = await DatabaseConnectionLease.OpenAsync(database, context.CancellationToken);
        var upload = await FindUploadAsync(context.FileId, database, context.CancellationToken);
        if (upload is null)
        {
            context.FailRequest(HttpStatusCode.Conflict, "The upload intent is no longer active.");
            return;
        }

        try
        {
            upload.RequireResumable(DateTimeOffset.UtcNow);
        }
        catch (FileRuleException exception)
        {
            context.FailRequest(HttpStatusCode.Conflict, exception.Message);
            return;
        }

        var userId = CurrentUserId(context.HttpContext);
        if (upload.UserId != userId || !await FileUploadAuthorization.HasPermissionAsync(database, upload, userId,
                context.CancellationToken))
        {
            context.FailRequest(HttpStatusCode.Forbidden, "The upload is not permitted for this session.");
            return;
        }

        if (context.UploadOffset > upload.ExpectedLength)
        {
            context.FailRequest(HttpStatusCode.Conflict, "The upload offset is invalid.");
        }
        else
        {
            if (upload.State == FileUploadState.Active) upload.Touch(DateTimeOffset.UtcNow, uploadLifetime);
            await database.SaveChangesAsync(context.CancellationToken);
        }
    }

    private static async Task FileCompleteAsync(FileCompleteContext context)
    {
        var file = await context.GetFileAsync();
        if (file is null) return;
        await using var scope = context.HttpContext.RequestServices.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        var blobs = scope.ServiceProvider.GetRequiredService<IFileBlobStore>();
        var metadata = await file.GetMetadataAsync(context.CancellationToken);
        if (!TryIntentId(metadata, out var uploadId))
            throw InternalCompletionFailure(context.HttpContext, "TusUploadIntentMissing");
        var upload =
            await database.FileUploads.SingleOrDefaultAsync(x => x.UploadId == uploadId, context.CancellationToken)
            ?? throw InternalCompletionFailure(context.HttpContext, "TusUploadIntentNotFound");
        if (!string.Equals(upload.TusId, context.FileId, StringComparison.Ordinal))
            throw new FileRuleException(FileRuleFailure.Conflict,
                "This tus resource is not bound to the upload intent.");
        var principal = CurrentPrincipal(context.HttpContext);
        var userId = principal.UserId;
        if (upload.UserId != userId ||
            !await FileUploadAuthorization.HasPermissionAsync(database, upload, userId, context.CancellationToken))
            throw new UnauthorizedAccessException("The current session is no longer allowed to complete this upload.");
        if (upload is { State: FileUploadState.Completed, FileId: not null }) return;
        if (upload.State is FileUploadState.Cancelled or FileUploadState.Expired)
            throw new InvalidOperationException("The upload intent is no longer active.");
        var length = await context.Store.GetUploadLengthAsync(context.FileId, context.CancellationToken);
        if (length != upload.ExpectedLength)
            throw new InvalidDataException("The completed tus length does not match the upload intent.");

        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        // All bytes are staged. Losing the PATCH response must not restart a large copy from byte zero.
        // Explicit cancellation and permission changes are rechecked before publication.
        var stopping = scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await new FileUploadCompletion(database, blobs).CompleteAsync(upload,
            () => file.GetContentAsync(stopping), stopping,
            async (currentDatabase, currentUpload, ct) =>
            {
                if (currentUpload.UserId != principal.UserId)
                    throw new UnauthorizedAccessException("The current session no longer owns this upload.");
                await FileUploadAuthorization.RequireActorAsync(currentDatabase, principal,
                    currentUpload.ChannelId, clock, ct);
            });
        if (context.Store is ITusTerminationStore termination)
            await termination.DeleteFileAsync(context.FileId, stopping);
    }

    private static async Task BeforeDeleteAsync(BeforeDeleteContext context)
    {
        using var lease = await FileReferenceGate.EnterAsync(context.CancellationToken);
        await using var scope = context.HttpContext.RequestServices.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
        using var writeLease = await SqliteWriteGate.EnterAsync(database, context.CancellationToken);
        await using var connection = await DatabaseConnectionLease.OpenAsync(database, context.CancellationToken);
        var blobs = scope.ServiceProvider.GetRequiredService<IFileBlobStore>();
        var upload = await FindUploadAsync(context.FileId, database, context.CancellationToken);
        var userId = CurrentUserId(context.HttpContext);
        if (upload is null || upload.UserId != userId)
        {
            context.FailRequest(HttpStatusCode.Forbidden);
            return;
        }

        if (upload.State != FileUploadState.Active)
        {
            context.FailRequest(HttpStatusCode.Conflict, "Only an active upload can be cancelled.");
            return;
        }

        upload.Cancel(context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow());
        await database.SaveChangesAsync(context.CancellationToken);
        await blobs.ReleaseReservationAsync(upload.UploadId, CancellationToken.None);
    }

    private static Task<FileUpload?> FindUploadAsync(string fileId, RokatDbContext database,
        CancellationToken cancellationToken)
    {
        return database.FileUploads.SingleOrDefaultAsync(x => x.TusId == fileId, cancellationToken);
    }

    private static Guid CurrentUserId(HttpContext context)
    {
        return CurrentPrincipal(context).UserId;
    }

    private static SessionPrincipal CurrentPrincipal(HttpContext context)
    {
        return context.Items[typeof(SessionPrincipal)] as SessionPrincipal
               ?? throw new InvalidOperationException("An authenticated Rokat session is required.");
    }

    private static InvalidOperationException InternalCompletionFailure(HttpContext context, string failureCode)
    {
        var exception = new InvalidOperationException("The completed tus resource is inconsistent with its upload intent.");
        SafeExceptionLogging.Write(context, exception, operation: "TusFileCompletion", failureCode: failureCode,
            levelOverride: LogLevel.Error);
        return exception;
    }

    private static bool TryIntentId(Dictionary<string, Metadata> metadata, out Guid uploadId)
    {
        uploadId = Guid.Empty;
        return metadata.TryGetValue("rokat-upload-id", out var value) && !value.HasEmptyValue &&
               Guid.TryParse(value.GetString(Encoding.UTF8), out uploadId) && uploadId != Guid.Empty;
    }
}
