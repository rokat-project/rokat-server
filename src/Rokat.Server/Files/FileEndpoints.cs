namespace Rokat.Server.Files;

/// <summary>Registers the file API routes for users and administrators.</summary>
public static class FileEndpoints
{
    extension(IEndpointRouteBuilder endpoints)
    {
        public void MapFileEndpoints()
        {
            FileUploadEndpoints.Map(endpoints);
            FileCatalogEndpoints.Map(endpoints);
            FileFolderEndpoints.Map(endpoints);
            FileDownloadEndpoints.Map(endpoints);
        }

        public void MapFileAdminEndpoints()
        {
            FileAdministrationEndpoints.Map(endpoints);
        }
    }
}
