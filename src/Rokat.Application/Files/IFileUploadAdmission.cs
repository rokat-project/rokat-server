namespace Rokat.Application.Files;

/// <summary>Checks operational storage availability before admitting a new upload.</summary>
public interface IFileUploadAdmission
{
    Task RequireNewUploadAsync(CancellationToken cancellationToken = default);
}
