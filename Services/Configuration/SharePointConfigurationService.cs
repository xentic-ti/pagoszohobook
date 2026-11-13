using Spagoszohobook.Models;
using Spagoszohobook.Models.Documents;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Services.Configuration;

public sealed record ActivationResult(bool Succeeded, string Message, string? DriveId = null, string? FolderId = null);

public enum ActiveFolderState { None, Ready, Unverified, AccessLost, Error }

/// <summary>Carpeta activa del usuario. Ready = guardada y verificada con Graph ahora; Unverified = guardada, no verificada en esta vista.</summary>
public sealed record ActiveFolderResult(
    ActiveFolderState State, string Message, SelectedFolderRef? Folder = null,
    SavedSharePointConfiguration? Configuration = null, DateTime? UpdatedAtUtc = null)
{
    public bool CanUse => State == ActiveFolderState.Ready;
}

/// <summary>Única fuente de la carpeta con la que trabaja /Documentos.</summary>
public interface IActiveFolderProvider
{
    Task<ActiveFolderResult> GetVerifiedActiveAsync(CancellationToken cancellationToken);
}

/// <summary>Modo demostración: sin SQL, la "activa" es la selección temporal en memoria (aislada por usuario).</summary>
public sealed class MemoryActiveFolderProvider(IAnalysisStore store, IUserContext user) : IActiveFolderProvider
{
    public Task<ActiveFolderResult> GetVerifiedActiveAsync(CancellationToken ct)
    {
        if (user.UserKey is not { } key) return Task.FromResult(new ActiveFolderResult(ActiveFolderState.None, "Inicia sesión."));
        var sel = store.GetSelection(key);
        return Task.FromResult(sel is null
            ? new ActiveFolderResult(ActiveFolderState.None, "Selecciona primero una carpeta en Configuración › SharePoint.")
            : new ActiveFolderResult(ActiveFolderState.Ready, "", sel));
    }
}

public interface ISharePointConfigurationService
{
    /// <summary>Guarda la carpeta y la fija como activa del usuario autenticado.</summary>
    Task<ActivationResult> SaveAndActivateAsync(string? driveId, string? folderId, CancellationToken cancellationToken);
    /// <summary>
    /// Carpeta activa persistida del usuario. Con preserveBrowsingSite, no verifica (ni cambia el sitio que el usuario está
    /// explorando) si este es distinto del sitio de la carpeta activa.
    /// </summary>
    Task<ActiveFolderResult> GetActiveAsync(bool preserveBrowsingSite, CancellationToken cancellationToken);

    /// <summary>Guarda la carpeta indicada tras verificarla con Graph (sitio, biblioteca y carpeta consultados por el usuario).</summary>
    Task<SaveResult> SaveSelectionAsync(string? driveId, string? folderId, CancellationToken cancellationToken);
    Task<ListResult> ListAsync(CancellationToken cancellationToken);
    /// <summary>Reactiva una configuración guardada como selección temporal, volviendo a validarla con Graph.</summary>
    Task<ActivationResult> ActivateAsync(int carpetaId, CancellationToken cancellationToken);
}

/// <summary>
/// Orquesta autenticación + validación con Graph + persistencia. Nada llega a SQL sin haber sido consultado antes
/// por el propio usuario mediante su token delegado; los nombres y rutas vienen de Graph, no del formulario.
/// </summary>
public sealed class SharePointConfigurationService(
    ISharePointExplorerService explorer,
    ISharePointConfigurationStore store,
    IUserContext user,
    GraphAuthStatus authStatus) : ISharePointConfigurationService, IActiveFolderProvider
{
    private const string NotSignedIn = "Debes iniciar sesión para gestionar configuraciones de SharePoint.";
    private const string NoIdentity = "No se pudo identificar tu cuenta de Entra ID (oid o correo ausentes).";
    private const string DemoMode = "El modo demostración no escribe en la base de datos. Activa SharePoint:Provider=Graph para guardar configuraciones reales.";

    public async Task<SaveResult> SaveSelectionAsync(string? driveId, string? folderId, CancellationToken ct)
    {
        if (!user.IsAuthenticated || user.UserKey is null) return new(SaveStatus.Rejected, NotSignedIn);
        if (!authStatus.IsGraphMode) return new(SaveStatus.Rejected, DemoMode);
        if (string.IsNullOrWhiteSpace(driveId) || string.IsNullOrWhiteSpace(folderId))
            return new(SaveStatus.Rejected, "Primero selecciona una carpeta con «Seleccionar esta carpeta».");

        var site = explorer.GetSelectedSite();
        if (site is null) return new(SaveStatus.Rejected, "Primero verifica el acceso al sitio con «Probar conexión».");

        var verified = await VerifyAsync(site, driveId, folderId, ct);
        if (!verified.Ok) return new(SaveStatus.Rejected, verified.Message);

        return await store.SaveAsync(new SharePointConfigurationToSave(
            site.Url, site.Nombre, site.SiteId, driveId, verified.Library!.Nombre,
            verified.Folder!.ItemId, verified.Folder.Nombre, verified.Folder.RutaRelativa), ct);
    }

    public Task<ListResult> ListAsync(CancellationToken ct) =>
        !user.IsAuthenticated
            ? Task.FromResult(new ListResult(false, [], NotSignedIn))
            : store.ListAsync(ct);

    public async Task<ActivationResult> ActivateAsync(int carpetaId, CancellationToken ct)
    {
        if (!user.IsAuthenticated) return new(false, NotSignedIn);
        if (!authStatus.IsGraphMode) return new(false, DemoMode);
        if (Identity() is not { } identity) return new(false, NoIdentity);

        var saved = await store.GetAsync(carpetaId, ct);
        if (saved is null) return new(false, "La configuración indicada no existe o no está activa.");
        if (string.IsNullOrWhiteSpace(saved.FolderItemId))
            return new(false, "La configuración guardada no tiene identificador de carpeta y no puede activarse.");

        // El acceso se vuelve a comprobar con el token del usuario actual: guardar una carpeta no concede permisos a nadie.
        var access = await EnsureAccessAsync(saved, ct);
        if (!access.Ok) return new(false, access.Message);

        // El UsuarioId nunca viene del cliente: se deriva del oid del token validado.
        var persisted = await store.SetActiveAsync(identity, saved.CarpetaId, ct);
        if (!persisted.Succeeded) return new(false, persisted.Message);

        return new(true, $"Carpeta activa: {saved.LibraryName}{saved.RelativePath}.", saved.DriveId, saved.FolderItemId);
    }

    public async Task<ActivationResult> SaveAndActivateAsync(string? driveId, string? folderId, CancellationToken ct)
    {
        var saved = await SaveSelectionAsync(driveId, folderId, ct);
        if (!saved.IsPersisted || saved.Configuration is null) return new(false, saved.Message);
        var activated = await ActivateAsync(saved.Configuration.CarpetaId, ct);
        return activated.Succeeded
            ? activated with { Message = $"{saved.Message} {activated.Message}" }
            : new(false, $"La configuración quedó guardada, pero no se pudo activar. {activated.Message}");
    }

    public async Task<ActiveFolderResult> GetActiveAsync(bool preserveBrowsingSite, CancellationToken ct)
    {
        if (!user.IsAuthenticated) return new(ActiveFolderState.None, NotSignedIn);
        if (!authStatus.IsGraphMode) return new(ActiveFolderState.None, DemoMode);
        if (user.ObjectId is not { } oid) return new(ActiveFolderState.Error, NoIdentity);

        var lookup = await store.GetActiveAsync(oid, ct);
        if (!lookup.Succeeded) return new(ActiveFolderState.Error, lookup.Message);
        if (lookup.Selection is null) return new(ActiveFolderState.None, "No hay una carpeta activa guardada.");

        var saved = lookup.Selection.Configuration;
        var updated = lookup.Selection.UpdatedAtUtc;
        var folder = string.IsNullOrWhiteSpace(saved.FolderItemId) ? null : new SelectedFolderRef(saved.DriveId, saved.FolderItemId);
        if (folder is null) return new(ActiveFolderState.Error, "La carpeta activa no tiene identificador de SharePoint.", null, saved, updated);

        if (preserveBrowsingSite && explorer.GetSelectedSite() is { } browsing
            && !string.Equals(browsing.Url, saved.SiteUrl, StringComparison.OrdinalIgnoreCase))
            return new(ActiveFolderState.Unverified, "", folder, saved, updated);

        var access = await EnsureAccessAsync(saved, ct);
        return access.Ok
            ? new(ActiveFolderState.Ready, "", folder, saved, updated)
            : new(ActiveFolderState.AccessLost,
                $"Ya no tienes acceso a la carpeta activa; no se utilizará. {access.Message}".Trim(), null, saved, updated);
    }

    public Task<ActiveFolderResult> GetVerifiedActiveAsync(CancellationToken ct) => GetActiveAsync(false, ct);

    private UserIdentity? Identity() =>
        user.ObjectId is { } oid && !string.IsNullOrWhiteSpace(user.Email)
            ? new UserIdentity(oid, user.DisplayName ?? user.Email, user.Email)
            : null;

    private async Task<Verification> EnsureAccessAsync(SavedSharePointConfiguration saved, CancellationToken ct)
    {
        var resolved = await explorer.ResolveSiteAsync(saved.SiteUrl, ct);
        if (!resolved.IsSuccess || resolved.Value is null)
            return new(false, $"No se pudo verificar el acceso al sitio guardado. {resolved.Message}".Trim());
        return await VerifyAsync(resolved.Value, saved.DriveId, saved.FolderItemId!, ct);
    }

    private sealed record Verification(bool Ok, string Message, SharePointLibraryModel? Library = null, SharePointFolderModel? Folder = null);

    private async Task<Verification> VerifyAsync(SharePointSiteModel site, string driveId, string folderId, CancellationToken ct)
    {
        var libraries = await explorer.ListDocumentLibrariesAsync(site, ct);
        if (!libraries.IsSuccess) return new(false, libraries.Message);
        var library = libraries.Value?.FirstOrDefault(x => string.Equals(x.DriveId, driveId, StringComparison.Ordinal));
        if (library is null) return new(false, "La biblioteca no pertenece al sitio verificado o no tienes acceso a ella.");

        var contents = await explorer.ListFolderItemsAsync(driveId, folderId, ct);
        if (!contents.IsSuccess || contents.Value is null) return new(false, contents.Message);
        return new(true, "", library, contents.Value.CurrentFolder);
    }
}
