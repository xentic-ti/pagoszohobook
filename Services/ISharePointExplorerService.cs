using Spagoszohobook.Models;

namespace Spagoszohobook.Services;

public interface ISharePointExplorerService
{
    /// <summary>Resuelve el sitio desde una URL de SharePoint y lo fija como sitio seleccionado del usuario.</summary>
    Task<SharePointExplorerResult<SharePointSiteModel>> ResolveSiteAsync(string siteUrl, CancellationToken cancellationToken);
    /// <summary>Sitio seleccionado actualmente por el usuario, o null.</summary>
    SharePointSiteModel? GetSelectedSite();
    Task<SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>> ListDocumentLibrariesAsync(
        SharePointSiteModel site, CancellationToken cancellationToken);
    Task<SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>> ListFoldersAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken);
    Task<SharePointExplorerResult<SharePointFolderContents>> ListFolderItemsAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken);
    Task<SharePointExplorerResult<SharePointDocumentModel>> GetFileMetadataAsync(
        string driveId, string itemId, CancellationToken cancellationToken);
    Task<SharePointExplorerResult<bool>> FolderExistsAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken);
}
