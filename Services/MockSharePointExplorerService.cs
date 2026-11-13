using Spagoszohobook.Models;

namespace Spagoszohobook.Services;

public sealed class MockSharePointExplorerService : ISharePointExplorerService
{
    private static readonly SharePointLibraryModel[] Libraries =
    [
        new("drive-finance-demo", "Documentos financieros", "Facturas, pagos y comprobantes de ejemplo."),
        new("drive-suppliers-demo", "Proveedores", "Documentación de proveedores de ejemplo.")
    ];

    private static readonly SharePointFolderModel[] Folders =
    [
        new("root-finance", "Documentos financieros", "/", "drive-finance-demo", 3),
        new("folder-incoming", "Entrantes", "/Entrantes", "drive-finance-demo", 4, "root-finance"),
        new("folder-processed", "Procesados", "/Procesados", "drive-finance-demo", 2, "root-finance"),
        new("folder-2026", "2026", "/Entrantes/2026", "drive-finance-demo", 3, "folder-incoming"),
        new("folder-november", "Noviembre", "/Entrantes/2026/Noviembre", "drive-finance-demo", 4, "folder-2026"),
        new("root-suppliers", "Proveedores", "/", "drive-suppliers-demo", 2),
        new("folder-active", "Activos", "/Activos", "drive-suppliers-demo", 3, "root-suppliers"),
        new("folder-archive", "Archivo", "/Archivo", "drive-suppliers-demo", 1, "root-suppliers")
    ];

    private static readonly Dictionary<string, SharePointDocumentModel[]> Documents = new(StringComparer.Ordinal)
    {
        ["folder-incoming"] =
        [
            Document("doc-in-1", "Factura_1045.pdf", ".pdf", 284_310, "drive-finance-demo", "/Entrantes/Factura_1045.pdf"),
            Document("doc-in-2", "Comprobante_883.xml", ".xml", 42_110, "drive-finance-demo", "/Entrantes/Comprobante_883.xml")
        ],
        ["folder-processed"] =
        [
            Document("doc-pro-1", "Lote_octubre.zip", ".zip", 1_984_220, "drive-finance-demo", "/Procesados/Lote_octubre.zip")
        ],
        ["folder-november"] =
        [
            Document("doc-nov-1", "Factura_Proveedor_1042.pdf", ".pdf", 523_410, "drive-finance-demo", "/Entrantes/2026/Noviembre/Factura_Proveedor_1042.pdf"),
            Document("doc-nov-2", "Comprobante_Pago_883.xml", ".xml", 38_920, "drive-finance-demo", "/Entrantes/2026/Noviembre/Comprobante_Pago_883.xml"),
            Document("doc-nov-3", "Documentos_Semana_45.zip", ".zip", 2_438_100, "drive-finance-demo", "/Entrantes/2026/Noviembre/Documentos_Semana_45.zip"),
            Document("doc-nov-4", "Notas_internas.txt", ".txt", 4_300, "drive-finance-demo", "/Entrantes/2026/Noviembre/Notas_internas.txt")
        ],
        ["folder-active"] =
        [
            Document("doc-sup-1", "Proveedor_Andes.pdf", ".pdf", 317_000, "drive-suppliers-demo", "/Activos/Proveedor_Andes.pdf"),
            Document("doc-sup-2", "Datos_Tributarios.xml", ".xml", 27_400, "drive-suppliers-demo", "/Activos/Datos_Tributarios.xml")
        ]
    };

    private static readonly SharePointSiteModel DemoSite = new(
        "demo-site-finance", "Sitio financiero (demostración)", "https://demo.sharepoint.com/sites/finanzas");

    public SharePointSiteModel? GetSelectedSite() => DemoSite;

    public Task<SharePointExplorerResult<SharePointSiteModel>> ResolveSiteAsync(string siteUrl, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(SharePointExplorerResult<SharePointSiteModel>.Success(DemoSite));
    }

    public Task<SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>> ListDocumentLibrariesAsync(
        SharePointSiteModel site, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>.Success(Libraries));
    }

    public Task<SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>> ListFoldersAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var validation = FindFolder(driveId, folderItemId);
        if (!validation.IsSuccess) return Task.FromResult(SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>.Failure(validation.Status, validation.Message));
        var resolvedFolderId = validation.Value!.ItemId;
        IReadOnlyList<SharePointFolderModel> children = Folders.Where(x => x.DriveId == driveId && x.ParentItemId == resolvedFolderId).ToArray();
        return Task.FromResult(SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>.Success(children));
    }

    public Task<SharePointExplorerResult<SharePointFolderContents>> ListFolderItemsAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = FindFolder(driveId, folderItemId);
        if (!result.IsSuccess || result.Value is null)
            return Task.FromResult(SharePointExplorerResult<SharePointFolderContents>.Failure(result.Status, result.Message));

        var resolvedFolderId = result.Value.ItemId;
        var children = Folders.Where(x => x.DriveId == driveId && x.ParentItemId == resolvedFolderId).ToArray();
        var documents = Documents.GetValueOrDefault(resolvedFolderId) ?? [];
        var breadcrumb = BuildBreadcrumb(result.Value);
        return Task.FromResult(SharePointExplorerResult<SharePointFolderContents>.Success(
            new(result.Value, breadcrumb, children, documents)));
    }

    public Task<SharePointExplorerResult<SharePointDocumentModel>> GetFileMetadataAsync(
        string driveId, string itemId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSafeIdentifier(driveId) || !IsSafeIdentifier(itemId))
            return Task.FromResult(SharePointExplorerResult<SharePointDocumentModel>.Failure(SharePointExplorerStatus.InvalidInput, "El identificador recibido no es válido."));
        var document = Documents.Values.SelectMany(x => x).FirstOrDefault(x => x.DriveId == driveId && x.ItemId == itemId);
        return Task.FromResult(document is null
            ? SharePointExplorerResult<SharePointDocumentModel>.Failure(SharePointExplorerStatus.NotFound, "El documento solicitado no existe en la demostración.")
            : SharePointExplorerResult<SharePointDocumentModel>.Success(document));
    }

    public Task<SharePointExplorerResult<bool>> FolderExistsAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = FindFolder(driveId, folderItemId);
        return Task.FromResult(result.IsSuccess
            ? SharePointExplorerResult<bool>.Success(true)
            : SharePointExplorerResult<bool>.Failure(result.Status, result.Message));
    }

    private static SharePointExplorerResult<SharePointFolderModel> FindFolder(string driveId, string folderItemId)
    {
        if (!IsSafeIdentifier(driveId) || !IsSafeIdentifier(folderItemId))
            return SharePointExplorerResult<SharePointFolderModel>.Failure(SharePointExplorerStatus.InvalidInput, "Los parámetros de navegación no son válidos.");
        if (folderItemId == "root")
        {
            folderItemId = driveId switch
            {
                "drive-finance-demo" => "root-finance",
                "drive-suppliers-demo" => "root-suppliers",
                _ => folderItemId
            };
        }
        var folder = Folders.FirstOrDefault(x => x.DriveId == driveId && x.ItemId == folderItemId);
        return folder is null
            ? SharePointExplorerResult<SharePointFolderModel>.Failure(SharePointExplorerStatus.NotFound, "La carpeta solicitada no existe en la demostración.")
            : SharePointExplorerResult<SharePointFolderModel>.Success(folder);
    }

    private static IReadOnlyList<SharePointFolderModel> BuildBreadcrumb(SharePointFolderModel folder)
    {
        var result = new List<SharePointFolderModel>();
        SharePointFolderModel? current = folder;
        while (current is not null)
        {
            result.Add(current);
            current = string.IsNullOrEmpty(current.ParentItemId)
                ? null
                : Folders.FirstOrDefault(x => x.DriveId == folder.DriveId && x.ItemId == current.ParentItemId);
        }
        result.Reverse();
        return result;
    }

    private static bool IsSafeIdentifier(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 200
        && value.All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '!' or '.');

    private static SharePointDocumentModel Document(string id, string name, string extension, long size, string driveId, string relativePath) =>
        new(id, name, extension, size, new DateTimeOffset(2026, 11, 9, 9, 30, 0, TimeSpan.FromHours(-5)),
            $"https://demo.sharepoint.com/sites/finanzas{relativePath}", driveId);
}
