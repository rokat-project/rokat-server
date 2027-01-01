namespace Rokat.Application.Files;

/// <summary>Streams plain text or an archive directory listing without executing or extracting uploaded content.</summary>
public interface IFileContentReader
{
    Task WriteAsync(Func<CancellationToken, Task<Stream>> openSource, string fileName,
        Stream destination, int? maximumLines, CancellationToken cancellationToken);
}
