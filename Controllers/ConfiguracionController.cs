using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Identity.Web;
using Spagoszohobook.Models;
using Spagoszohobook.Services;

namespace Spagoszohobook.Controllers;

// Si Entra ID exige iniciar sesión o consentir permisos, [AuthorizeForScopes] captura
// MicrosoftIdentityWebChallengeUserException y redirige al usuario para autenticarse/consentir.
[AuthorizeForScopes(Scopes = ["User.Read", "Sites.ReadWrite.All", "Files.ReadWrite.All"])]
public class ConfiguracionController(
    ISharePointExplorerService explorer, GraphAuthStatus authStatus,
    Spagoszohobook.Services.Documents.IAnalysisStore store,
    Spagoszohobook.Services.Documents.IUserContext userContext,
    Spagoszohobook.Services.Configuration.ISharePointConfigurationService configurationService) : Controller
{
    private const string DemoSiteUrl = "https://demo.sharepoint.com/sites/finanzas";

    [HttpGet]
    [Authorize(Policy = GraphDelegated.PolicyName)]
    public async Task<IActionResult> SharePoint(
        string? driveId,
        string? folderId,
        string? selectedDriveId,
        string? selectedFolderId,
        CancellationToken cancellationToken)
    {
        var model = await BuildExplorerPageAsync(
            new SharePointSourceConfiguration { SiteUrl = authStatus.IsGraphMode ? explorer.GetSelectedSite()?.Url ?? "" : DemoSiteUrl },
            driveId, folderId,
            selectedDriveId, selectedFolderId, null, cancellationToken);
        return View(model);
    }

    [HttpPost]
    [Authorize(Policy = GraphDelegated.PolicyName)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SharePoint(
        SharePointExplorerPageViewModel posted,
        string accion,
        string? currentDriveId,
        string? currentFolderId,
        string? selectedDriveId,
        string? selectedFolderId,
        CancellationToken cancellationToken)
    {
        string? message;
        var saveFailed = false;
        if (authStatus.IsGraphMode && accion == "probar")
        {
            // Prueba real: resuelve el sitio con el token delegado del usuario. Solo la URL escrita se envía; el resto se valida aquí.
            if (ModelState["Configuration.SiteUrl"]?.Errors.Count > 0 || string.IsNullOrWhiteSpace(posted.Configuration.SiteUrl))
            {
                message = "Introduce una URL HTTPS válida de SharePoint.";
            }
            else
            {
                var resolved = await explorer.ResolveSiteAsync(posted.Configuration.SiteUrl, cancellationToken);
                message = resolved.IsSuccess ? $"Acceso verificado al sitio «{resolved.Value!.Nombre}»." : resolved.Message;
                if (!resolved.IsSuccess) return View(await BuildErrorPageAsync(posted.Configuration, message));
                currentDriveId = currentFolderId = selectedDriveId = selectedFolderId = null;
            }
        }
        else if (accion is "guardar" or "guardar-activar" && ModelState.IsValid)
        {
            // Persistencia real: la confirmación se muestra solo si SQL Server terminó la operación con éxito.
            // "guardar" registra la carpeta; "guardar-activar" además la fija como carpeta activa del usuario autenticado.
            if (accion == "guardar-activar")
            {
                var activated = await configurationService.SaveAndActivateAsync(selectedDriveId, selectedFolderId, cancellationToken);
                message = activated.Message;
                saveFailed = !activated.Succeeded;
            }
            else
            {
                var saved = await configurationService.SaveSelectionAsync(selectedDriveId, selectedFolderId, cancellationToken);
                message = saved.Message;
                saveFailed = !saved.IsPersisted;
            }
        }
        else
        {
            message = accion == "probar"
                ? "La conexión real todavía no está implementada. No se realizó ninguna solicitud a Microsoft Graph."
                : "Revisa los datos indicados. No se guardó ninguna configuración.";
        }

        var model = await BuildExplorerPageAsync(
            posted.Configuration, currentDriveId, currentFolderId,
            selectedDriveId, selectedFolderId, message, cancellationToken, saveFailed);
        return View(model);
    }

    [HttpPost]
    [Authorize(Policy = GraphDelegated.PolicyName)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SeleccionarConfiguracion(int carpetaId, CancellationToken cancellationToken)
    {
        var result = await configurationService.ActivateAsync(carpetaId, cancellationToken);
        if (!result.Succeeded)
        {
            TempData["ExplorerError"] = result.Message;
            return RedirectToAction(nameof(SharePoint));
        }

        return RedirectToAction(nameof(SharePoint), new
        {
            driveId = result.DriveId,
            folderId = result.FolderId,
            selectedDriveId = result.DriveId,
            selectedFolderId = result.FolderId
        });
    }

    [HttpPost]
    [Authorize(Policy = GraphDelegated.PolicyName)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SeleccionarCarpeta(
        string driveId,
        string folderId,
        CancellationToken cancellationToken)
    {
        var exists = await explorer.FolderExistsAsync(driveId, folderId, cancellationToken);
        if (!exists.IsSuccess || exists.Value != true)
        {
            TempData["ExplorerError"] = exists.Message;
            return RedirectToAction(nameof(SharePoint));
        }

        // Selección TEMPORAL. En modo real NO es la carpeta activa: /Documentos solo usa la activa guardada en SQL.
        // En modo demostración (sin SQL) la selección temporal hace de carpeta activa.
        if (!authStatus.IsGraphMode && userContext.UserKey is { } userKey)
            store.SetSelection(userKey, new Spagoszohobook.Models.Documents.SelectedFolderRef(driveId, folderId));

        return RedirectToAction(nameof(SharePoint), new
        {
            driveId,
            folderId,
            selectedDriveId = driveId,
            selectedFolderId = folderId
        });
    }

    public IActionResult ZohoBooks() => RedirectToAction("Index", "ZohoBooks")!;

    private Task<SharePointExplorerPageViewModel> BuildErrorPageAsync(SharePointSourceConfiguration configuration, string message) =>
        Task.FromResult(new SharePointExplorerPageViewModel
        {
            Configuration = configuration,
            Message = message,
            HasExplorerError = true,
            IsGraphMode = authStatus.IsGraphMode,
            IsAuthenticated = User.Identity?.IsAuthenticated == true,
            UserName = User.Identity?.Name
        });

    private async Task<SharePointExplorerPageViewModel> BuildExplorerPageAsync(
        SharePointSourceConfiguration configuration,
        string? driveId,
        string? folderId,
        string? selectedDriveId,
        string? selectedFolderId,
        string? message,
        CancellationToken cancellationToken,
        bool messageIsError = false)
    {
        // Primero la carpeta activa: tras un reinicio puede restablecer el sitio que el usuario explora.
        var active = await configurationService.GetActiveAsync(preserveBrowsingSite: true, cancellationToken);
        var saved = await configurationService.ListAsync(cancellationToken);
        var page = await BuildExplorerCoreAsync(configuration, driveId, folderId, selectedDriveId, selectedFolderId, message, cancellationToken, messageIsError);
        page.ActiveFolder = active;
        page.SavedConfigurations = saved.Items;
        page.SavedConfigurationsMessage = saved.Succeeded ? null : saved.Message;
        return page;
    }

    private async Task<SharePointExplorerPageViewModel> BuildExplorerCoreAsync(
        SharePointSourceConfiguration configuration,
        string? driveId,
        string? folderId,
        string? selectedDriveId,
        string? selectedFolderId,
        string? message,
        CancellationToken cancellationToken,
        bool messageIsError)
    {
        var site = explorer.GetSelectedSite();
        if (site is null)
        {
            return new SharePointExplorerPageViewModel
            {
                Configuration = configuration,
                Message = message,
                HasExplorerError = messageIsError,
                IsGraphMode = authStatus.IsGraphMode,
                IsAuthenticated = User.Identity?.IsAuthenticated == true,
                UserName = User.Identity?.Name
            };
        }

        var librariesResult = await explorer.ListDocumentLibrariesAsync(site, cancellationToken);
        var libraries = librariesResult.Value ?? [];
        if (authStatus.IsGraphMode) configuration.SiteId = site.SiteId;
        var effectiveDriveId = libraries.Any(x => x.DriveId == driveId)
            ? driveId!
            : libraries.FirstOrDefault()?.DriveId;
        var explorerError = librariesResult.IsSuccess ? null : librariesResult.Message;
        SharePointFolderContents? contents = null;

        if (!string.IsNullOrEmpty(effectiveDriveId))
        {
            var contentsResult = await explorer.ListFolderItemsAsync(
                effectiveDriveId, string.IsNullOrWhiteSpace(folderId) ? "root" : folderId, cancellationToken);
            if (!contentsResult.IsSuccess && folderId is not null)
            {
                explorerError = contentsResult.Message;
                contentsResult = await explorer.ListFolderItemsAsync(effectiveDriveId, "root", cancellationToken);
            }
            contents = contentsResult.Value;
            explorerError ??= contentsResult.IsSuccess ? null : contentsResult.Message;
        }

        SharePointFolderModel? selectedFolder = null;
        var compatibleCount = 0;
        if (!string.IsNullOrWhiteSpace(selectedDriveId) && !string.IsNullOrWhiteSpace(selectedFolderId))
        {
            var selectedResult = await explorer.ListFolderItemsAsync(selectedDriveId, selectedFolderId, cancellationToken);
            if (selectedResult.IsSuccess && selectedResult.Value is not null)
            {
                selectedFolder = selectedResult.Value.CurrentFolder;
                compatibleCount = selectedResult.Value.Documents.Count(IsCompatible);
                configuration.DriveId = selectedDriveId;
                configuration.FolderItemId = selectedFolder.ItemId;
                configuration.RelativePath = selectedFolder.RutaRelativa;
            }
            else
            {
                explorerError = selectedResult.Message;
            }
        }

        if (TempData["ExplorerError"] is string tempError) explorerError = tempError;
        var selectedLibrary = libraries.FirstOrDefault(x => x.DriveId == selectedFolder?.DriveId);

        return new SharePointExplorerPageViewModel
        {
            Configuration = configuration,
            Site = site,
            Libraries = libraries,
            CurrentDriveId = effectiveDriveId,
            Contents = contents,
            SelectedFolder = selectedFolder,
            SelectedLibraryName = selectedLibrary?.Nombre,
            CompatibleDocumentCount = compatibleCount,
            Message = explorerError ?? message,
            HasExplorerError = !string.IsNullOrEmpty(explorerError) || (messageIsError && !string.IsNullOrEmpty(message)),
            IsGraphMode = authStatus.IsGraphMode,
            IsAuthenticated = User.Identity?.IsAuthenticated == true,
            UserName = User.Identity?.Name,
            IsConnected = authStatus.IsGraphMode && librariesResult.IsSuccess
        };
    }

    private static bool IsCompatible(SharePointDocumentModel document) =>
        document.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
        || document.Extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)
        || document.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase);
}
