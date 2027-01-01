using System.Text.Json;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Media;
using Rokat.Application.Moderation;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Moderation;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Security;

/// <summary>Creates safe RFC 7807 responses for public API failures.</summary>
public static class ApiProblemResults
{
    private const string RequestIdItem = "Rokat.RequestId";
    private const string OperationIdItem = "Rokat.OperationId";

    public static void SetOperationId(HttpContext context, Guid operationId)
    {
        if (operationId != Guid.Empty) context.Items[OperationIdItem] = operationId.ToString("D");
    }

    public static string? GetOperationId(HttpContext context)
    {
        return context.Items.TryGetValue(OperationIdItem, out var value) && value is string operationId
            ? operationId
            : null;
    }

    private static Dictionary<string, object?> Extensions(HttpContext context, string code)
    {
        var result = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["requestId"] = GetRequestId(context),
            ["traceId"] = context.TraceIdentifier
        };
        if (GetOperationId(context) is { } operationId) result["operationId"] = operationId;
        if (int.TryParse(context.Response.Headers.RetryAfter, out var seconds) && seconds >= 0)
            result["retryAfter"] = seconds;
        return result;
    }

    public static void SetRequestId(HttpContext context, Guid requestId)
    {
        if (requestId != Guid.Empty) context.Items[RequestIdItem] = requestId.ToString("D");
    }

    public static string GetRequestId(HttpContext context)
    {
        return context.Items.TryGetValue(RequestIdItem, out var value) && value is string requestId
            ? requestId
            : context.TraceIdentifier;
    }

    public static IResult From(Exception exception, HttpContext context)
    {
        var (status, code, title, detail) = Map(exception);
        if (code == "AuthorizationPending" ||
            (status == StatusCodes.Status429TooManyRequests && context.Response.Headers.RetryAfter.Count == 0))
            context.Response.Headers.RetryAfter = "1";
        context.Response.Headers.CacheControl = "no-store";
        if (status >= StatusCodes.Status500InternalServerError)
            SafeExceptionLogging.Write(context, exception, failureCode: code);
        var extensions = Extensions(context, code);
        var fieldPath = exception switch
        {
            ServerSetupException setup => setup.FieldPath,
            BotRuleException rule => rule.FieldPath,
            JsonException json => json.Path,
            _ => null
        };
        if (fieldPath is { Length: > 0 and <= 256 } &&
            fieldPath.All(x => char.IsAsciiLetterOrDigit(x) || x is '$' or '.' or '[' or ']' or '_'))
            extensions["fieldPath"] = fieldPath;
        switch (exception)
        {
            case BannedException { ExpiresAt: { } expiresAt }:
                extensions["expiresAt"] = expiresAt;
                break;
            case AutoModException moderation:
                if (moderation.PublicExplanation is { } explanation) extensions["publicExplanation"] = explanation;
                if (moderation.RestrictedUntil is { } until) extensions["restrictedUntil"] = until;
                if (moderation.CurrentVersion is { } version) extensions["currentVersion"] = version;
                break;
            case AutoModRuleException invalidRule:
                extensions["publicExplanation"] = invalidRule.Message;
                break;
        }
        return Results.Problem(
            statusCode: status,
            title: title,
            detail: detail,
            extensions: extensions);
    }

    public static IResult InvalidRequest(HttpContext context)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Invalid request.",
            detail: SafeDetail(ApiErrorCodes.InvalidRequest),
            extensions: Extensions(context, ApiErrorCodes.InvalidRequest));
    }

    private static (int Status, string Code, string Title, string Detail) Map(Exception exception)
    {
        switch (exception)
        {
            case Application.Network.NetworkException network:
                {
                    var status = network.Code switch
                    {
                        "NetworkNotFound" or "NetworkDisabled" => StatusCodes.Status404NotFound,
                        "NetworkQuotaExceeded" or "StorageDiskLow" => StatusCodes.Status507InsufficientStorage,
                        "Forbidden" => StatusCodes.Status403Forbidden,
                        "NetworkConflict" or "NetworkGenerationConflict" or "NetworkResumeRequired" or
                            "NetworkConfirmationRequired" => StatusCodes.Status409Conflict,
                        _ => StatusCodes.Status400BadRequest
                    };
                    return (status, network.Code, "Network request failed.", "The requested operation is unavailable.");
                }
            case ServerSetupException setup:
                {
                    var status = setup.Code switch
                    {
                        "ServerSetupDraftConflict" or "ServerSetupAlreadyCompleted" => StatusCodes.Status409Conflict,
                        "ServerSetupRequired" => StatusCodes.Status409Conflict,
                        "ServerSetupForbidden" => StatusCodes.Status403Forbidden,
                        "ServerSetupImageNotFound" => StatusCodes.Status404NotFound,
                        _ => StatusCodes.Status400BadRequest
                    };
                    return (status, setup.Code, "Server setup request failed.",
                        "The server setup could not be completed with the current values.");
                }
            case DatabaseMaintenanceException maintenance:
                return (maintenance.Code == ApiErrorCodes.SQLiteCompactionInsufficientSpace
                        ? StatusCodes.Status507InsufficientStorage
                        : StatusCodes.Status409Conflict,
                    maintenance.Code, "Database maintenance could not complete.",
                    maintenance.Code == ApiErrorCodes.SQLiteCompactionInsufficientSpace
                        ? "Insufficient free disk space for SQLite compaction."
                        : "The database is busy. Try again after active operations complete.");
            case AutoModRuleException rule:
                exception = new AutoModException(rule.Code, rule.Message);
                break;
        }
        switch (exception)
        {
            case AutoModException moderation:
                {
                    var status = moderation.Code switch
                    {
                        "AutoModBlocked" or "MemberTimedOut" or "Forbidden" => StatusCodes.Status403Forbidden,
                        "AutoModUnavailable" => StatusCodes.Status503ServiceUnavailable,
                        "Conflict" => StatusCodes.Status409Conflict,
                        "AutoModRuleNotFound" or "AutoModEventNotFound" or "ProfileNotFound" => StatusCodes.Status404NotFound,
                        _ => StatusCodes.Status400BadRequest
                    };
                    return (status, moderation.Code, "Moderation request failed.", moderation.Code switch
                    {
                        "AutoModBlocked" => "The publication was blocked by a server rule.",
                        "MemberTimedOut" => "The member is temporarily restricted.",
                        "AutoModUnavailable" => "Content analysis is temporarily unavailable.",
                        _ => "The moderation request could not be completed."
                    });
                }
            case FileRuleException fileRule:
                exception = FileRuleErrors.ToApplicationException(fileRule);
                break;
        }
        if (exception is ChannelRuleException channelRule)
            exception = ChannelRuleErrors.ToApplicationException(channelRule);
        switch (exception)
        {
            case ConnectionAttemptLimitException:
                return (StatusCodes.Status429TooManyRequests, "RateLimited", "Too many requests.",
                    "The connection request limit has been reached. Try again later.");

            case ProfileException profile:
                {
                    var status = profile.Code switch
                    {
                        ApiErrorCodes.AvatarTooLarge or ApiErrorCodes.ServerEmojiAnimationTooComplex =>
                            StatusCodes.Status413PayloadTooLarge,
                        ApiErrorCodes.ServerEmojiProcessingBusy => StatusCodes.Status503ServiceUnavailable,
                        ApiErrorCodes.AvatarTypeUnsupported => StatusCodes.Status415UnsupportedMediaType,
                        ApiErrorCodes.AvatarNotFound => StatusCodes.Status404NotFound,
                        ApiErrorCodes.ProfileVisibilityForbidden or "NetworkDisabled" => StatusCodes.Status403Forbidden,
                        "ProfileVersionConflict" => StatusCodes.Status409Conflict,
                        _ => StatusCodes.Status400BadRequest
                    };
                    return profile.Code switch
                    {
                        ApiErrorCodes.ServerEmojiAnimationTooComplex => (status, profile.Code,
                            "Emoji animation is too complex.", "The emoji exceeds the decoding work or processing time limit."),
                        ApiErrorCodes.ServerEmojiProcessingBusy => (status, profile.Code,
                            "Emoji processing is busy.", "Try uploading the emoji again later."),
                        _ => (status, profile.Code, "Profile request failed.",
                            "The profile request could not be completed.")
                    };
                }

            case MediaAccessException media:
                {
                    var status = media.Code switch
                    {
                        "MediaDisabled" or "MediaUnavailable" => StatusCodes.Status503ServiceUnavailable,
                        "AdmissionExpired" or "MediaTransition" or "MediaSessionConflict" or "ArchivedChannel" or "Conflict"
                            or "VoiceChannelFull" or "VoiceRoomLimitReached" or "VoicePeerLimitReached"
                            or "BotMediaOperationInterrupted" or "WatchTargetUnavailable" =>
                            StatusCodes.Status409Conflict,
                        "MediaSessionNotFound" or "ChannelNotFound" or "ProfileNotFound" or "RestrictionNotFound" => StatusCodes
                            .Status404NotFound,
                        "Forbidden" or "MediaJoinRestricted" => StatusCodes.Status403Forbidden,
                        _ => StatusCodes.Status400BadRequest
                    };
                    return media.Code switch
                    {
                        "VoiceRoomLimitReached" => (status, media.Code, "Server room limit reached.",
                            "The server has reached its limit for active voice rooms. Try an occupied room or ask an administrator to raise the limit."),
                        "VoicePeerLimitReached" => (status, media.Code, "Server voice capacity reached.",
                            "The server has reached its limit for active voice participants. Try again when a participant leaves or ask an administrator to raise the limit."),
                        _ => (status, media.Code, "Media admission failed.",
                            "The current media admission could not be completed.")
                    };
                }

            case BotRuleException bot:
                {
                    var status = bot.Code switch
                    {
                        "BotCredentialsInvalid" => 401,
                        "RateLimited" => 429,
                        "Forbidden" or "BotPermissionNotGranted" or "BotInstallationDisabled" or
                            "BotRoleNotGranted" or "BotChannelTypeNotGranted" or "BotSelectedTextPublicationDenied"
                            or "BotInputPublicationDenied" => 403,
                        "BotInstallationNotFound" or "BotInteractionNotFound" or "BotSelectionUnavailable"
                            or "ChannelNotFound" => 404,
                        "BotApiVersionUnsupported" or "AuthorizationPending" or "Conflict" or "BotNamespaceConflict"
                            or "BotRequestConflict" or "ServerIdentityMismatch" or
                            "BotMediaOperationInterrupted" or "ProfileVersionConflict" or "BotSourceVersionConflict" or
                            "BotInteractionNotPending" or "BotInteractionNotWaiting" or "BotCancellationNotRequested" => 409,
                        "BotInstallationExpired" or "BotInstallationCancelled" or "BotInteractionExpired"
                            or "BotInteractionCancelled" or "BotReceiptExpired" or "BotComponentExpired" => 410,
                        "BotUnavailable" or "BotServiceUnavailable" => 503,
                        _ => 400
                    };
                    return (status, bot.Code, "Bot request failed.",
                        bot.Code == ApiErrorCodes.RateLimited ? SafeDetail(bot.Code) : bot.Message);
                }

            case TextChannelException channel:
                {
                    var status = channel.Code switch
                    {
                        "BotCredentialsInvalid" or "BotLeaseExpired" => StatusCodes
                            .Status401Unauthorized,
                        "BotManagedByIntegration" or "BotPermissionNotGranted" or "BotInstallationDisabled"
                            or "BotRoleNotGranted" or
                            "BotChannelTypeNotGranted" or "BotCommandForbidden" or "BotTargetNotGranted" or
                            "BotParentNotGranted" or "WebhookReadNotGranted" or "BotSelectedTextPublicationDenied"
                            or "BotInputPublicationDenied"
                            or "WebhookDestinationUnavailable" => StatusCodes.Status403Forbidden,
                        "BotRequestConflict" or "BotMediaOperationInterrupted" or "ProfileVersionConflict" or
                            "PermissionRevisionConflict" or "BotSourceVersionConflict" or "BotInteractionNotPending"
                            or "BotInteractionNotWaiting" or
                            "BotCancellationNotRequested" or
                            "WebhookSecretAlreadyIssued" => StatusCodes.Status409Conflict,
                        "BotSelectedFileExpired" or "BotComponentExpired"
                            or "BotReceiptExpired"
                            => StatusCodes.Status410Gone,
                        "BotCommandNotFound" or "BotInteractionNotFound" or "BotComponentUnavailable"
                            or "BotSelectionUnavailable" or
                            "WebhookNotFound" => StatusCodes.Status404NotFound,
                        "BotUnavailable" => StatusCodes.Status503ServiceUnavailable,
                        "BotInteractionExpired" => StatusCodes.Status410Gone,
                        "BotInteractionCancelled" => StatusCodes.Status409Conflict,
                        ApiErrorCodes.StorageDiskLow => StatusCodes.Status507InsufficientStorage,
                        ApiErrorCodes.RateLimited => StatusCodes.Status429TooManyRequests,
                        ApiErrorCodes.ChannelNotFound or ApiErrorCodes.MessageNotFound => StatusCodes.Status404NotFound,
                        ApiErrorCodes.FileNotFound or ApiErrorCodes.FileSourceUnavailable => StatusCodes.Status404NotFound,
                        ApiErrorCodes.ArchivedChannel => StatusCodes.Status409Conflict,
                        ApiErrorCodes.ForumPostLimitReached => StatusCodes.Status409Conflict,
                        ApiErrorCodes.Conflict => StatusCodes.Status409Conflict,
                        ApiErrorCodes.PollClosed or ApiErrorCodes.PinLimitReached =>
                            StatusCodes.Status409Conflict,
                        ApiErrorCodes.FileQuotaExceeded or ApiErrorCodes.FileTooLarge or ApiErrorCodes.FileSumExceeded =>
                            StatusCodes.Status413PayloadTooLarge,
                        ApiErrorCodes.FileCountExceeded or ApiErrorCodes.FileUploadExpired or ApiErrorCodes.FolderNotEmpty
                            or ApiErrorCodes.FolderDepthExceeded => StatusCodes.Status409Conflict,
                        ApiErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
                        ApiErrorCodes.SnapshotRequired => StatusCodes.Status410Gone,
                        _ => StatusCodes.Status400BadRequest
                    };
                    return (status, channel.Code, status switch
                    {
                        StatusCodes.Status403Forbidden => "Forbidden.",
                        StatusCodes.Status404NotFound => "Channel not found.",
                        StatusCodes.Status409Conflict => "Request conflicts with current channel state.",
                        StatusCodes.Status410Gone => "A fresh channel snapshot is required.",
                        StatusCodes.Status429TooManyRequests => "Too many requests.",
                        _ => "Invalid message request."
                    }, SafeDetail(channel.Code));
                }

            case ConnectionSecurityException security:
                {
                    var code = security.Code switch
                    {
                        ApiErrorCodes.ServerPasswordRequired or ApiErrorCodes.InvalidServerPassword
                            or ApiErrorCodes.ConnectionLinkExpired or ApiErrorCodes.InvalidProfileCredential
                            or "BotCredentialsInvalid" or "BotInstallationDisabled" or ApiErrorCodes.SessionExpired
                            or ApiErrorCodes.SessionRevoked or ApiErrorCodes.Banned or ApiErrorCodes.Conflict
                            or ApiErrorCodes.Forbidden or "ServerSetupRequired" => security.Code,
                        _ => ApiErrorCodes.InvalidRequest
                    };
                    var status = code switch
                    {
                        ApiErrorCodes.InvalidRequest => StatusCodes.Status400BadRequest,
                        ApiErrorCodes.ConnectionLinkExpired => StatusCodes.Status410Gone,
                        "ServerSetupRequired" => StatusCodes.Status409Conflict,
                        ApiErrorCodes.Banned or "BotInstallationDisabled" => StatusCodes.Status403Forbidden,
                        ApiErrorCodes.Conflict => StatusCodes.Status409Conflict,
                        ApiErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
                        _ => StatusCodes.Status401Unauthorized
                    };
                    return (status, code, status switch
                    {
                        StatusCodes.Status400BadRequest => "Invalid request.",
                        StatusCodes.Status403Forbidden when code == ApiErrorCodes.Banned => "Access is blocked.",
                        StatusCodes.Status403Forbidden => "Forbidden.",
                        StatusCodes.Status409Conflict => "Request conflicts with current server state.",
                        _ => "Authentication failed."
                    }, SafeDetail(code));
                }

            case ArgumentException or JsonException or NotSupportedException
                or BadHttpRequestException or InvalidOperationException:
                return (StatusCodes.Status400BadRequest, ApiErrorCodes.InvalidRequest, "Invalid request.",
                    SafeDetail(ApiErrorCodes.InvalidRequest));

            case UnauthorizedAccessException:
                return (StatusCodes.Status401Unauthorized, ApiErrorCodes.SessionExpired, "Authentication failed.",
                    SafeDetail(ApiErrorCodes.SessionExpired));
        }

        return (StatusCodes.Status500InternalServerError, "InternalError", "An unexpected server error occurred.",
            "The server could not complete the request.");
    }

    private static string SafeDetail(string code)
    {
        return code switch
        {
            ApiErrorCodes.ServerPasswordRequired => "A server password is required.",
            ApiErrorCodes.InvalidServerPassword => "The server password is invalid.",
            ApiErrorCodes.ConnectionLinkExpired => "The connection link is invalid, expired or revoked.",
            ApiErrorCodes.InvalidProfileCredential => "The profile secret is invalid.",
            ApiErrorCodes.SessionExpired => "The session credential is expired or invalid.",
            ApiErrorCodes.SessionRevoked => "The session has been revoked.",
            ApiErrorCodes.Banned => "The connection is blocked by an administrator.",
            ApiErrorCodes.Conflict => "The request conflicts with current server state.",
            ApiErrorCodes.Forbidden => "The requested operation is not allowed.",
            ApiErrorCodes.ChannelNotFound => "The channel was not found.",
            ApiErrorCodes.MessageInvalid => "The message request is invalid.",
            ApiErrorCodes.ArchivedChannel => "The channel is archived.",
            ApiErrorCodes.MessageNotFound => "The message was not found.",
            ApiErrorCodes.PollClosed => "The poll has ended.",
            ApiErrorCodes.PinLimitReached => "A channel can have at most ten pinned messages.",
            ApiErrorCodes.SnapshotRequired => "A fresh channel snapshot is required.",
            ApiErrorCodes.RateLimited => "The operation is temporarily limited. Try again later.",
            ApiErrorCodes.StorageDiskLow => "The server has insufficient free disk space. New uploads are paused.",
            _ => "The request is invalid."
        };
    }
}
