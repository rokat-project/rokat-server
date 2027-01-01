using Rokat.Application.Security;

namespace Rokat.Application.Channels;

public sealed record ServerEmojiContent(byte[] Content, string ContentType);

/// <summary>Owns server-local emoji publication, immutable byte access and retained identities for deleted reactions.</summary>
public interface IServerEmojiStore
{
    Task<ServerEmojiCatalogDto> ListAsync(Guid userId, CancellationToken ct);
    Task<ServerEmojiDto> UploadAsync(SessionPrincipal actor, UploadServerEmojiRequest request, CancellationToken ct);

    Task<ServerEmojiDto> DeleteAsync(SessionPrincipal actor, Guid id, DeleteServerEmojiRequest request,
        CancellationToken ct);

    Task<ServerEmojiDto> RenameAsync(SessionPrincipal actor, Guid id, RenameServerEmojiRequest request,
        CancellationToken ct);

    Task<ServerEmojiContent> ReadAsync(Guid userId, Guid id, Guid? channelId, CancellationToken ct);
}
