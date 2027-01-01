using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Channels;
using Rokat.Server.Security;
using static Rokat.Server.Files.FileEndpointSupport;

namespace Rokat.Server.Files;

/// <summary>Creates, queries and cancels file uploads after validating the current profile permissions.</summary>
internal static class FileUploadEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.FileUploadPolicyPath, GetUploadPolicyAsync);
        endpoints.MapPost(ProtocolConstants.FileUploadIntentPath, CreateUploadAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapGet(ProtocolConstants.FileUploadStatusPath, GetUploadStatusAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
        endpoints.MapDelete("/api/v1/files/uploads/{uploadId:guid}", CancelUploadAsync)
            .AddEndpointFilter<FileApiExceptionFilter>();
    }

    private static async Task<IResult> GetUploadPolicyAsync(HttpContext context, RokatDbContext database,
        IFileBlobStore blobs, CancellationToken cancellationToken)
    {
        _ = TextChannelEndpoints.UserId(context);
        context.Response.Headers.CacheControl = "no-store";
        var settings = await database.FileStorageSettings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        return Results.Ok(new FileUploadPolicyDto(settings?.MaximumFileSizeBytes ?? blobs.MaximumFileSizeBytes,
            settings?.QuotaBytes ?? blobs.QuotaBytes, settings?.Version ?? 0));
    }

    private static async Task<IResult> CreateUploadAsync(HttpContext context, CreateFileUploadRequest request,
        FileUploadService uploads, IFileBlobStore blobs, CancellationToken cancellationToken)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.FileName) ||
            !Enum.IsDefined(request.Scope))
            throw FileError(ApiErrorCodes.InvalidRequest, "The upload intent is invalid.");
        var specification = new FileUploadSpecification(request.Scope switch
        {
            FileUploadScope.Catalog => FileUploadPurpose.Catalog,
            FileUploadScope.VoiceMessage => FileUploadPurpose.VoiceMessage,
            _ => FileUploadPurpose.MessageAttachment
        }, request.ChannelId, request.FileName, request.ContentType, request.ExpectedLength);
        var upload = await uploads.CreateAsync(TextChannelEndpoints.UserId(context), specification,
            request.IdempotencyKey, cancellationToken);
        ApiProblemResults.SetRequestId(context, request.RequestId);
        return Results.Ok(new FileUploadIntentDto(upload.UploadId, "/api/v1/files/tus", upload.ExpiresAt,
            blobs.MaximumFileSizeBytes));
    }

    private static async Task<IResult> GetUploadStatusAsync(HttpContext context, Guid uploadId,
        RokatDbContext database,
        CancellationToken cancellationToken)
    {
        var userId = TextChannelEndpoints.UserId(context);
        var upload = await database.FileUploads.AsNoTracking()
                         .SingleOrDefaultAsync(x => x.UploadId == uploadId, cancellationToken)
                     ?? throw FileError(ApiErrorCodes.FileNotFound, "The upload was not found.");
        upload.RequireOwner(userId);
        await RequireCompletedSourceAsync(database, upload, cancellationToken);
        return Results.Ok(new FileUploadStatusDto(upload.UploadId, upload.ExpectedLength, null,
            upload.State.ToString(),
            upload.LastActivityAt, upload.ExpiresAt, upload.FileId,
            upload.TusId == upload.UploadId.ToString("N") ? null : $"/api/v1/files/tus/{upload.TusId}"));
    }

    internal static async Task RequireCompletedSourceAsync(RokatDbContext database, FileUpload upload,
        CancellationToken cancellationToken)
    {
        if (upload.State != FileUploadState.Completed) return;
        if (upload.FileId is not { } fileId || !await database.FileObjects.AsNoTracking()
                .AnyAsync(file => file.FileId == fileId && file.State == FileObjectState.Ready, cancellationToken))
            throw FileError(ApiErrorCodes.FileSourceUnavailable,
                "The completed upload source is no longer available.");
    }

    private static async Task<IResult> CancelUploadAsync(HttpContext context, Guid uploadId, FileUploadService uploads,
        CancellationToken cancellationToken)
    {
        await uploads.CancelAsync(TextChannelEndpoints.UserId(context), uploadId, cancellationToken);
        return Results.NoContent();
    }
}
