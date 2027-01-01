using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Contracts;
using Rokat.Domain.Bots;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Files;
using Rokat.Server.Security;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Bots;

/// <summary>Streams current-grant machine files and actor-private result attachments through the shared upload and preview pipelines.</summary>
public static class BotResourceFileEndpoints
{
    public static void MapBotResourceFileEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var runtime = endpoints.MapGroup("").WithMetadata(BotRuntimeEndpointAccess.Instance);
        runtime.MapPost("/api/v1/bots/files/uploads", async (HttpContext c, CreateFileUploadRequest r,
            EfBotResourceService resources, FileUploadService uploads, IFileBlobStore blobs, CancellationToken ct) =>
        {
            ApiProblemResults.SetRequestId(c, r.RequestId);
            if (r.Scope != FileUploadScope.MessageAttachment || r.ChannelId is not { } channelId)
                throw Error("InvalidRequest");
            var actor = BotRuntimeEndpoints.RequireBot(c);
            await resources.AuthorizeAsync(actor, "files.write", channelId, null, ct);
            var upload = await uploads.CreateForBotAsync(actor.ToSessionPrincipal(),
                new FileUploadSpecification(
                    FileUploadPurpose.MessageAttachment, channelId,
                    r.FileName, r.ContentType, r.ExpectedLength), "bot:" + r.RequestId.ToString("N"), ct);
            return Results.Ok(new FileUploadIntentDto(upload.UploadId,
                $"/api/v1/bots/files/uploads/{upload.UploadId:D}/content", upload.ExpiresAt,
                blobs.MaximumFileSizeBytes));
        });
        runtime.MapGet("/api/v1/bots/files/uploads/{uploadId:guid}", async (HttpContext c, Guid uploadId,
            RokatDbContext db, EfBotResourceService resources, CancellationToken ct) =>
        {
            var actor = BotRuntimeEndpoints.RequireBot(c);
            var upload = await RequireUploadAsync(db, actor.UserId, uploadId, ct);
            await resources.AuthorizeAsync(actor, "files.write", upload.ChannelId, null, ct);
            return Results.Ok(await StatusAsync(db, upload, ct));
        });
        runtime.MapDelete("/api/v1/bots/files/uploads/{uploadId:guid}", async (HttpContext c, Guid uploadId,
            RokatDbContext db, EfBotResourceService resources, FileUploadService uploads, CancellationToken ct) =>
        {
            var actor = BotRuntimeEndpoints.RequireBot(c);
            var upload = await RequireUploadAsync(db, actor.UserId, uploadId, ct);
            await resources.AuthorizeAsync(actor, "files.write", upload.ChannelId, null, ct);
            await uploads.CancelAsync(actor.UserId, uploadId, ct);
            return Results.NoContent();
        });
        runtime.MapPut("/api/v1/bots/files/uploads/{uploadId:guid}/content", async (HttpContext c, Guid uploadId,
            RokatDbContext db, EfBotResourceService resources, IFileBlobStore blobs, CancellationToken ct) =>
        {
            var actor = BotRuntimeEndpoints.RequireBot(c);
            var upload = await RequireUploadAsync(db, actor.UserId, uploadId, ct);
            await resources.AuthorizeAsync(actor, "files.write", upload.ChannelId, null, ct);
            if (upload.State != FileUploadState.Completed)
            {
                if (c.Request.ContentLength != upload.ExpectedLength) throw Error("InvalidRequest");
                var clock = c.RequestServices.GetRequiredService<TimeProvider>();
                await new FileUploadCompletion(db, blobs).CompleteAsync(upload,
                    () => Task.FromResult<Stream>(new NonDisposingStream(c.Request.Body)), ct,
                    (currentDatabase, currentUpload, token) => FileUploadAuthorization.RequireActorAsync(
                        currentDatabase, actor, currentUpload.ChannelId, clock, token));
            }

            await resources.AuthorizeAsync(actor, "files.write", upload.ChannelId, null, ct);
            return Results.Ok(await StatusAsync(db, upload, ct));
        }).DisableAntiforgery();
        runtime.MapGet("/api/v1/bots/interactions/{id:guid}/files", async (HttpContext c, Guid id,
            RokatDbContext db, EfBotResourceService resources, CancellationToken ct) =>
        {
            var actor = BotRuntimeEndpoints.RequireBot(c);
            var interaction = await db.BotInteractions.AsNoTracking()
                                  .SingleOrDefaultAsync(x => x.Id == id && x.InstallationId == actor.InstallationId, ct)
                              ?? throw Error("BotInteractionNotFound");
            await resources.AuthorizeAsync(actor, "files.selected.read", interaction.ChannelId, null, ct);
            await c.RequestServices.GetRequiredService<IBotInteractionService>().GetForBotAsync(actor, id, ct);
            var now = c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            if (interaction.State is BotInteractionState.Cancelled or BotInteractionState.Expired ||
                interaction.ExpiresAt <= now)
                throw Error("BotSelectedFileExpired");
            var grants = await (from grant in db.BotSelectedFileGrants.AsNoTracking()
                                where grant.InstallationId == actor.InstallationId && grant.InteractionId == id &&
                                      grant.AuthorizationGeneration == actor.AuthorizationGeneration && grant.ExpiresAt > now
                                join upload in db.FileUploads.AsNoTracking() on grant.UploadId equals upload.UploadId
                                join file in db.FileObjects.AsNoTracking() on grant.FileId equals file.FileId
                                where file.State == FileObjectState.Ready
                                select new BotSelectedFileDto(grant.Id, file.FileId, upload.OriginalFileName, upload.ContentType,
                                    file.Size, grant.ExpiresAt, grant.AllowPublication)).ToArrayAsync(ct);
            return Results.Ok(grants);
        });
        runtime.MapGet("/api/v1/bots/files/selected/{grantId:guid}", async (HttpContext c, Guid grantId,
            RokatDbContext db, EfBotResourceService resources, IChannelAuthorizationStore permissions,
            IFileBlobStore blobs, CancellationToken ct) =>
        {
            var actor = BotRuntimeEndpoints.RequireBot(c);
            var now = c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            var row = await (from grant in db.BotSelectedFileGrants.AsNoTracking()
                             where grant.Id == grantId && grant.InstallationId == actor.InstallationId &&
                                   grant.AuthorizationGeneration == actor.AuthorizationGeneration && grant.ExpiresAt > now
                             join invocation in db.BotInteractions.AsNoTracking() on grant.InteractionId equals invocation
                                 .Id
                             join upload in db.FileUploads.AsNoTracking() on grant.UploadId equals upload.UploadId
                             join file in db.FileObjects.AsNoTracking() on grant.FileId equals file.FileId
                             where file.State == FileObjectState.Ready && invocation.UserId == grant.UserId &&
                                   invocation.State != BotInteractionState.Cancelled &&
                                   invocation.State != BotInteractionState.Expired
                             select new { Grant = grant, Upload = upload, File = file }).SingleOrDefaultAsync(ct) ??
                      throw Error("BotSelectedFileExpired");
            await resources.AuthorizeAsync(actor, "files.selected.read", row.Grant.ChannelId, null, ct);
            await c.RequestServices.GetRequiredService<IBotInteractionService>()
                .GetForBotAsync(actor, row.Grant.InteractionId, ct);
            if (!(await permissions.GetEffectiveAsync(row.Grant.UserId, row.Grant.ChannelId, ct)).Has(Permission
                    .ViewChannel)) throw Error("BotSelectedFileExpired");
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Stream(await blobs.OpenReadAsync(row.File.StorageKey, ct), row.Upload.ContentType,
                FileEndpointSupport.SafeName(row.Upload.OriginalFileName), enableRangeProcessing: true);
        });
        runtime.MapGet("/api/v1/bots/files/attachments/{attachmentId:guid}", async (HttpContext c, Guid attachmentId,
            RokatDbContext db, EfBotResourceService resources, IFileBlobStore blobs, CancellationToken ct) =>
        {
            var row = await (from attachment in db.MessageAttachments.AsNoTracking()
                             where attachment.AttachmentId == attachmentId
                             join message in db.Messages.AsNoTracking() on attachment.MessageId equals message.Id
                             join file in db.FileObjects.AsNoTracking() on attachment.FileId equals file.FileId
                             where !message.IsDeleted && file.State == FileObjectState.Ready
                             select new { attachment, message, file }).SingleOrDefaultAsync(ct) ??
                      throw Error("FileSourceUnavailable");
            await resources.AuthorizeAsync(BotRuntimeEndpoints.RequireBot(c), "files.read", row.message.ChannelId,
                null, ct);
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Stream(await blobs.OpenReadAsync(row.file.StorageKey, ct), row.attachment.ContentType,
                FileEndpointSupport.SafeName(row.attachment.DisplayName), enableRangeProcessing: true);
        });
        endpoints.MapGet("/api/v1/bot-messages/{messageId:guid}/files/{fileId:guid}/content", ResultContentAsync);
        endpoints.MapGet("/api/v1/bot-messages/{messageId:guid}/files/{fileId:guid}/download", (HttpContext c,
                Guid messageId, Guid fileId,
                RokatDbContext db, IChannelAuthorizationStore permissions, IFileBlobStore blobs,
                IFilePreviewStore previews, CancellationToken ct) =>
            ResultFileAsync(c, messageId, fileId, false, db, permissions, blobs, previews, ct));
        endpoints.MapGet("/api/v1/bot-messages/{messageId:guid}/files/{fileId:guid}/preview", (HttpContext c,
                Guid messageId, Guid fileId,
                RokatDbContext db, IChannelAuthorizationStore permissions, IFileBlobStore blobs,
                IFilePreviewStore previews, CancellationToken ct) =>
            ResultFileAsync(c, messageId, fileId, true, db, permissions, blobs, previews, ct));
    }

    private static async Task<IResult> ResultContentAsync(HttpContext c, Guid messageId, Guid fileId,
        RokatDbContext db, IChannelAuthorizationStore permissions, IFileBlobStore blobs, IFileContentReader reader,
        CancellationToken ct)
    {
        var row = await AuthorizeResultAttachmentAsync(c, messageId, fileId, db, permissions, ct);
        if (!FileContentKinds.HasContent(row.Attachment.Name)) throw Error("FileSourceUnavailable");
        int? lines = null;
        if (c.Request.Query.TryGetValue("lines", out var value))
        {
            if (!int.TryParse(value, out var count) ||
                count is not FileContentKinds.CollapsedLines and not FileContentKinds.ExpandedLines)
                throw Error("InvalidRequest");
            lines = count;
        }

        c.Response.Headers.CacheControl = "no-store";
        c.Response.Headers.Vary = "Authorization";
        c.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Stream(async output =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            await reader.WriteAsync(token => blobs.OpenReadAsync(row.File.StorageKey, token), row.Attachment.Name,
                output, lines,
                deadline.Token);
        }, "text/plain; charset=utf-8");
    }

    private static async Task<IResult> ResultFileAsync(HttpContext c, Guid messageId, Guid fileId, bool preview,
        RokatDbContext db, IChannelAuthorizationStore permissions, IFileBlobStore blobs, IFilePreviewStore previews,
        CancellationToken ct)
    {
        var row = await AuthorizeResultAttachmentAsync(c, messageId, fileId, db, permissions, ct);
        c.Response.Headers.CacheControl = "no-store";
        c.Response.Headers.Vary = "Authorization";
        c.Response.Headers.XContentTypeOptions = "nosniff";
        if (!preview)
            return Results.Stream(await blobs.OpenReadAsync(row.File.StorageKey, ct), row.Attachment.ContentType,
                FileEndpointSupport.SafeName(row.Attachment.Name), enableRangeProcessing: true);
        if (row.File.PreviewState is FilePreviewState.Pending or FilePreviewState.RetryScheduled
            or FilePreviewState.WaitingForBudget)
        {
            c.Response.Headers.RetryAfter = "1";
            return Results.StatusCode(202);
        }

        if (row.File.PreviewState != FilePreviewState.Ready ||
            row.File is { PreviewUsesOriginal: false, PreviewStorageKey: null }) throw Error("FileSourceUnavailable");
        var stream = row.File.PreviewUsesOriginal
            ? await blobs.OpenReadAsync(row.File.StorageKey, ct)
            : await previews.OpenReadAsync(row.File.PreviewStorageKey!, ct);
        return Results.Stream(stream, row.File.PreviewContentType, enableRangeProcessing: false);
    }

    internal static async Task<ResultAttachmentAccess> AuthorizeResultAttachmentAsync(HttpContext c,
        Guid messageId, Guid fileId, RokatDbContext db, IChannelAuthorizationStore permissions, CancellationToken ct)
    {
        var actor = RokatAccessAuthenticationHandler.RequirePrincipal(c);
        if (actor.IsBot) throw Error("Forbidden");
        var now = c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var temporary = c.RequestServices.GetRequiredService<BotPrivateMessageStore>().Find(messageId, now);
        if (temporary is not null)
        {
            if (temporary.Result.Deleted || temporary.Result.UserId != actor.UserId) throw Error("FileSourceUnavailable");
            try
            {
                await c.RequestServices.GetRequiredService<IBotInteractionService>()
                    .GetForUserAsync(actor, temporary.Result.InteractionId, ct);
            }
            catch (TextChannelException)
            {
                throw Error("FileSourceUnavailable");
            }

            var attachment = temporary.Attachments.SingleOrDefault(x => x.FileId == fileId)
                             ?? throw Error("FileSourceUnavailable");
            var file = await db.FileObjects.AsNoTracking()
                           .SingleOrDefaultAsync(x => x.FileId == fileId && x.State == FileObjectState.Ready, ct)
                       ?? throw Error("FileSourceUnavailable");
            return new ResultAttachmentAccess(temporary.Result.ChannelId, attachment, file);
        }

        // Public files belong to durable channel messages, independently of the command or installation lifetime.
        var row = await (from result in db.BotInteractionResults.AsNoTracking()
                         where result.Id == messageId && !result.Deleted && result.IsPublic
                         join message in db.Messages.AsNoTracking() on result.PublicMessageId equals message.Id
                         where !message.IsDeleted && message.ChannelId == result.ChannelId
                         join attachment in db.BotResultAttachments.AsNoTracking() on result.Id equals attachment.ResultId
                         where attachment.FileId == fileId && db.MessageAttachments.Any(reference =>
                             reference.MessageId == message.Id && reference.FileId == attachment.FileId)
                         join file in db.FileObjects.AsNoTracking() on attachment.FileId equals file.FileId
                         where file.State == FileObjectState.Ready
                         select new ResultAttachmentAccess(result.ChannelId, attachment, file)).SingleOrDefaultAsync(ct) ??
                  throw Error("FileSourceUnavailable");
        return !(await permissions.GetEffectiveAsync(actor.UserId, row.ChannelId, ct)).Has(Permission.ViewChannel)
            ? throw Error("Forbidden")
            : row;
    }

    internal sealed record ResultAttachmentAccess(Guid ChannelId, BotResultAttachment Attachment, FileObject File);

    internal static async Task<FileUpload> RequireUploadAsync(RokatDbContext db, Guid owner, Guid uploadId,
        CancellationToken ct)
    {
        return await db.FileUploads.SingleOrDefaultAsync(
                   x => x.UploadId == uploadId && x.UserId == owner && x.Purpose == FileUploadPurpose.MessageAttachment,
                   ct) ??
               throw Error("FileNotFound");
    }

    internal static async Task<FileUploadStatusDto> StatusAsync(RokatDbContext db, FileUpload upload,
        CancellationToken ct)
    {
        await FileUploadEndpoints.RequireCompletedSourceAsync(db, upload, ct);
        return new FileUploadStatusDto(upload.UploadId, upload.ExpectedLength,
            upload.State == FileUploadState.Completed ? upload.ExpectedLength : null,
            upload.State.ToString(), upload.LastActivityAt, upload.ExpiresAt, upload.FileId);
    }

    private static TextChannelException Error(string code)
    {
        return new TextChannelException(code, "The file is unavailable or no longer authorized.");
    }

    /// <summary>Lets the shared upload completion pipeline own its stream lifetime without disposing Kestrel's request stream.</summary>
    internal sealed class NonDisposingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            return inner.ReadAsync(buffer, ct);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            return inner.Seek(offset, origin);
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }
}
