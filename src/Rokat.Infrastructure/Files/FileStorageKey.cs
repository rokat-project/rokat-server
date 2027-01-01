using System.Security.Cryptography;

namespace Rokat.Infrastructure.Files;

/// <summary>Derives the immutable object key from its durable file identity.</summary>
internal static class FileStorageKey
{
    internal static string FromFileId(Guid fileId)
    {
        return Convert.ToHexString(SHA256.HashData(fileId.ToByteArray())).ToLowerInvariant();
    }
}
