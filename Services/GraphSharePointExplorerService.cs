using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Spagoszohobook.Models;

namespace Spagoszohobook.Services;

/// <summary>
/// Lectura de SharePoint mediante Microsoft Graph con el token DELEGADO del usuario (el HttpClient "MicrosoftGraph"
/// añade el token). Solo lectura: no descarga ni procesa archivos. Reglas de seguridad:
///  - Nunca se acepta una URL de Graph de la interfaz; las rutas se construyen aquí con identificadores validados y escapados.
///  - Solo se sigue @odata.nextLink si conserva https, host graph.microsoft.com y ruta /v1.0/.
///  - Los drives consultados deben pertenecer al sitio que el usuario resolvió (selección guardada en memoria por usuario).
///  - Una MicrosoftIdentityWebChallengeUserException NO se captura: sube hasta [AuthorizeForScopes] para pedir sesión/consentimiento.
/// </summary>
public sealed partial class GraphSharePointExplorerService(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    IMemoryCache cache,
    GraphAuthStatus authStatus,
    ILogger<GraphSharePointExplorerService> logger) : ISharePointExplorerService, Documents.IAuthorizedDriveProvider
{
    private const int MaxAttempts = 3;
    private const int MaxPages = 50;
    private const int MaxBreadcrumbDepth = 12;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SelectionLifetime = TimeSpan.FromMinutes(30);
    private static readonly string[] CompatibleExtensions = [".pdf", ".xml", ".zip", ".xlsx", ".jpg", ".jpeg", ".png", ".webp"];

    /// <summary>Permite a las pruebas evitar esperas reales.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    private sealed record Selection(SharePointSiteModel Site, Dictionary<string, string> Libraries);

    /// <summary>True si el drive pertenece a las bibliotecas del sitio que el usuario resolvió.</summary>
    public bool IsAuthorizedDrive(string driveId) =>
        DriveIdRegex().IsMatch(driveId ?? "") && GetSelection()?.Libraries.ContainsKey(driveId!) == true;

    // ---------------------------------------------------------------- Sitio

    public SharePointSiteModel? GetSelectedSite() => GetSelection()?.Site;

    public async Task<SharePointExplorerResult<SharePointSiteModel>> ResolveSiteAsync(
        string siteUrl, CancellationToken cancellationToken)
    {
        if (!TryGetGate<SharePointSiteModel>(out var gate)) return gate!;
        if (!TryParseSiteUrl(siteUrl, out var host, out var serverRelativePath))
            return Fail<SharePointSiteModel>(SharePointExplorerStatus.InvalidInput,
                "Introduce una URL HTTPS válida de un sitio de SharePoint (por ejemplo https://contoso.sharepoint.com/sites/finanzas).");

        var path = serverRelativePath is null
            ? $"sites/{host}?$select=id,displayName,webUrl"
            : $"sites/{host}:{serverRelativePath}?$select=id,displayName,webUrl";

        using var call = await GetAsync("ResolveSite", path, cancellationToken);
        if (!call.Ok) return Fail<SharePointSiteModel>(call);

        var root = call.Doc!.RootElement;
        var id = Str(root, "id");
        var webUrl = Str(root, "webUrl");
        if (!SiteIdRegex().IsMatch(id)
            || !Uri.TryCreate(webUrl, UriKind.Absolute, out var webUri)
            || !string.Equals(webUri.Host, host, StringComparison.OrdinalIgnoreCase))
            return Fail<SharePointSiteModel>(SharePointExplorerStatus.Error,
                "Microsoft Graph devolvió un sitio que no corresponde a la URL indicada.");

        var site = new SharePointSiteModel(id, Str(root, "displayName") is { Length: > 0 } name ? name : host, webUrl);
        SetSelection(new Selection(site, new Dictionary<string, string>(StringComparer.Ordinal)));
        return SharePointExplorerResult<SharePointSiteModel>.Success(site);
    }

    // ----------------------------------------------------------- Bibliotecas

    public async Task<SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>> ListDocumentLibrariesAsync(
        SharePointSiteModel site, CancellationToken cancellationToken)
    {
        if (!TryGetGate<IReadOnlyList<SharePointLibraryModel>>(out var gate)) return gate!;
        var selection = GetSelection();
        if (selection is null || selection.Site.SiteId != site.SiteId)
            return Fail<IReadOnlyList<SharePointLibraryModel>>(SharePointExplorerStatus.InvalidInput,
                "El sitio consultado no corresponde al sitio seleccionado. Vuelve a probar el acceso al sitio.");

        var libraries = new List<SharePointLibraryModel>();
        string? next = $"sites/{selection.Site.SiteId}/drives?$select=id,name,description,driveType";
        var pages = 0;
        while (next is not null)
        {
            if (++pages > MaxPages) break;
            using var call = await GetAsync("ListLibraries", next, cancellationToken);
            if (!call.Ok) return Fail<IReadOnlyList<SharePointLibraryModel>>(call);

            foreach (var item in Values(call.Doc!.RootElement))
            {
                var id = Str(item, "id");
                if (!DriveIdRegex().IsMatch(id)) continue;
                if (Str(item, "driveType") is { Length: > 0 } type && type != "documentLibrary") continue;
                var description = Str(item, "description");
                libraries.Add(new(id, Str(item, "name"), description.Length > 0 ? description : "Biblioteca de documentos"));
            }
            next = NextLink(call.Doc.RootElement);
        }

        // Los drives permitidos para el resto de operaciones son exactamente los del sitio seleccionado.
        SetSelection(selection with { Libraries = libraries.ToDictionary(l => l.DriveId, l => l.Nombre, StringComparer.Ordinal) });
        return SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>.Success(libraries);
    }

    // -------------------------------------------------------------- Carpetas

    public async Task<SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>> ListFoldersAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken)
    {
        var contents = await ListFolderItemsAsync(driveId, folderItemId, cancellationToken);
        return contents.IsSuccess
            ? SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>.Success(contents.Value!.Folders)
            : Fail<IReadOnlyList<SharePointFolderModel>>(contents.Status, contents.Message);
    }

    public async Task<SharePointExplorerResult<SharePointFolderContents>> ListFolderItemsAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken)
    {
        if (!TryAuthorizeDrive<SharePointFolderContents>(driveId, folderItemId, out var itemPath, out var libraryName, out var error))
            return error!;

        var current = await GetFolderAsync(driveId, itemPath!, libraryName!, cancellationToken);
        if (!current.IsSuccess) return Fail<SharePointFolderContents>(current.Status, current.Message);
        var folder = current.Value!;

        var folders = new List<SharePointFolderModel>();
        var documents = new List<SharePointDocumentModel>();
        string? next = $"drives/{driveId}/{itemPath}/children?$select=id,name,size,lastModifiedDateTime,webUrl,folder,file&$top=200";
        var pages = 0;
        while (next is not null)
        {
            if (++pages > MaxPages) break;
            using var call = await GetAsync("ListChildren", next, cancellationToken);
            if (!call.Ok) return Fail<SharePointFolderContents>(call);

            foreach (var item in Values(call.Doc!.RootElement))
            {
                var id = Str(item, "id");
                var name = Str(item, "name");
                if (!ItemIdRegex().IsMatch(id) || name.Length == 0) continue;

                if (item.TryGetProperty("folder", out var folderFacet))
                {
                    int? count = folderFacet.TryGetProperty("childCount", out var c) && c.TryGetInt32(out var n) ? n : null;
                    folders.Add(new(id, name, JoinPath(folder.RutaRelativa, name), driveId, count, folder.ItemId));
                }
                else if (item.TryGetProperty("file", out _))
                {
                    var extension = Path.GetExtension(name).ToLowerInvariant();
                    if (!CompatibleExtensions.Contains(extension)) continue;
                    documents.Add(ToDocument(item, id, name, extension, driveId));
                }
            }
            next = NextLink(call.Doc.RootElement);
        }

        var breadcrumb = await BuildBreadcrumbAsync(driveId, folder, libraryName!, cancellationToken);
        if (!breadcrumb.IsSuccess) return Fail<SharePointFolderContents>(breadcrumb.Status, breadcrumb.Message);

        return SharePointExplorerResult<SharePointFolderContents>.Success(
            new(folder, breadcrumb.Value!, folders, documents));
    }

    public async Task<SharePointExplorerResult<bool>> FolderExistsAsync(
        string driveId, string folderItemId, CancellationToken cancellationToken)
    {
        if (!TryAuthorizeDrive<bool>(driveId, folderItemId, out var itemPath, out var libraryName, out var error))
            return error!;

        var result = await GetFolderAsync(driveId, itemPath!, libraryName!, cancellationToken);
        if (result.IsSuccess) return SharePointExplorerResult<bool>.Success(true);
        // 404 (o un elemento que no es carpeta) significa "no existe"; no es una conexión errónea.
        return result.Status == SharePointExplorerStatus.NotFound
            ? SharePointExplorerResult<bool>.Success(false)
            : Fail<bool>(result.Status, result.Message);
    }

    // ------------------------------------------------------------- Archivos

    public async Task<SharePointExplorerResult<SharePointDocumentModel>> GetFileMetadataAsync(
        string driveId, string itemId, CancellationToken cancellationToken)
    {
        if (itemId == "root")
            return Fail<SharePointDocumentModel>(SharePointExplorerStatus.InvalidInput, "El identificador recibido no es válido.");
        if (!TryAuthorizeDrive<SharePointDocumentModel>(driveId, itemId, out var itemPath, out _, out var error))
            return error!;

        using var call = await GetAsync("FileMetadata",
            $"drives/{driveId}/{itemPath}?$select=id,name,size,lastModifiedDateTime,webUrl,file,folder", cancellationToken);
        if (!call.Ok) return Fail<SharePointDocumentModel>(call);

        var root = call.Doc!.RootElement;
        var name = Str(root, "name");
        if (!root.TryGetProperty("file", out _))
            return Fail<SharePointDocumentModel>(SharePointExplorerStatus.NotFound, "El elemento solicitado no es un archivo.");
        return SharePointExplorerResult<SharePointDocumentModel>.Success(
            ToDocument(root, Str(root, "id"), name, Path.GetExtension(name).ToLowerInvariant(), driveId));
    }

    // ---------------------------------------------------------- Auxiliares

    private async Task<SharePointExplorerResult<SharePointFolderModel>> GetFolderAsync(
        string driveId, string itemPath, string libraryName, CancellationToken cancellationToken)
    {
        using var call = await GetAsync("GetFolder",
            $"drives/{driveId}/{itemPath}?$select=id,name,parentReference,folder,root", cancellationToken);
        if (!call.Ok) return Fail<SharePointFolderModel>(call);

        var root = call.Doc!.RootElement;
        if (!root.TryGetProperty("folder", out var facet))
            return Fail<SharePointFolderModel>(SharePointExplorerStatus.NotFound, "El elemento solicitado no es una carpeta.");

        var id = Str(root, "id");
        if (!ItemIdRegex().IsMatch(id))
            return Fail<SharePointFolderModel>(SharePointExplorerStatus.Error, "Microsoft Graph devolvió un identificador no válido.");

        int? count = facet.TryGetProperty("childCount", out var c) && c.TryGetInt32(out var n) ? n : null;
        var parentId = root.TryGetProperty("parentReference", out var parent) ? Str(parent, "id") : "";
        if (root.TryGetProperty("root", out _))
            return SharePointExplorerResult<SharePointFolderModel>.Success(new(id, libraryName, "/", driveId, count));

        var parentPath = root.TryGetProperty("parentReference", out var pr) ? Str(pr, "path") : "";
        var marker = parentPath.IndexOf("root:", StringComparison.Ordinal);
        var basePath = marker >= 0 ? parentPath[(marker + 5)..] : "";
        return SharePointExplorerResult<SharePointFolderModel>.Success(new(
            id, Str(root, "name"), JoinPath(basePath.Length == 0 ? "/" : basePath, Str(root, "name")), driveId, count,
            ItemIdRegex().IsMatch(parentId) ? parentId : null));
    }

    private async Task<SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>> BuildBreadcrumbAsync(
        string driveId, SharePointFolderModel folder, string libraryName, CancellationToken cancellationToken)
    {
        var chain = new List<SharePointFolderModel> { folder };
        var current = folder;
        for (var depth = 0; current.ParentItemId is not null && depth < MaxBreadcrumbDepth; depth++)
        {
            var parent = await GetFolderAsync(driveId, $"items/{current.ParentItemId}", libraryName, cancellationToken);
            if (!parent.IsSuccess) return Fail<IReadOnlyList<SharePointFolderModel>>(parent.Status, parent.Message);
            current = parent.Value!;
            chain.Add(current);
        }
        chain.Reverse();
        return SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>.Success(chain);
    }

    private bool TryAuthorizeDrive<T>(
        string driveId, string itemId, out string? itemPath, out string? libraryName, out SharePointExplorerResult<T>? error)
    {
        itemPath = null; libraryName = null; error = null;
        if (!TryGetGate<T>(out error)) return false;

        if (!DriveIdRegex().IsMatch(driveId ?? "") || !(itemId == "root" || ItemIdRegex().IsMatch(itemId ?? "")))
        {
            error = Fail<T>(SharePointExplorerStatus.InvalidInput, "Los parámetros de navegación no son válidos.");
            return false;
        }

        var selection = GetSelection();
        if (selection is null || !selection.Libraries.TryGetValue(driveId!, out libraryName))
        {
            error = Fail<T>(SharePointExplorerStatus.InvalidInput,
                "La biblioteca no corresponde al sitio seleccionado. Vuelve a probar el acceso al sitio.");
            return false;
        }

        itemPath = itemId == "root" ? "root" : $"items/{Uri.EscapeDataString(itemId!)}";
        return true;
    }

    /// <summary>Toda operación real exige modo Graph activo, configuración completa y usuario autenticado.</summary>
    private bool TryGetGate<T>(out SharePointExplorerResult<T>? failure)
    {
        failure = null;
        if (!authStatus.IsGraphMode || !authStatus.IsAzureAdConfigured)
            failure = Fail<T>(SharePointExplorerStatus.NotConfigured,
                authStatus.ConfigurationError ?? "La conexión real con Microsoft Graph no está activada.");
        else if (httpContextAccessor.HttpContext?.User.Identity?.IsAuthenticated != true)
            failure = Fail<T>(SharePointExplorerStatus.Unauthorized, "Inicia sesión para consultar SharePoint.");
        return failure is null;
    }

    private sealed class GraphCall(bool ok, SharePointExplorerStatus status, string message, JsonDocument? doc) : IDisposable
    {
        public bool Ok { get; } = ok;
        public SharePointExplorerStatus Status { get; } = status;
        public string Message { get; } = message;
        public JsonDocument? Doc { get; } = doc;
        public void Dispose() => Doc?.Dispose();
    }

    /// <summary>GET con reintentos acotados. Solo acepta rutas relativas o un nextLink validado del propio Graph.</summary>
    private async Task<GraphCall> GetAsync(string operation, string pathOrNextLink, CancellationToken cancellationToken)
    {
        if (!TryBuildUri(pathOrNextLink, out var uri))
            return new(false, SharePointExplorerStatus.InvalidInput, "Dirección de Microsoft Graph no permitida.", null);

        var client = httpClientFactory.CreateClient(GraphDelegated.HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpResponseMessage? response = null;
            try
            {
                response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                var code = (int)response.StatusCode;

                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    return new(true, SharePointExplorerStatus.Success, "", await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken));
                }

                var transient = code is 429 or 502 or 503 or 504;
                if (transient && attempt < MaxAttempts)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt);
                    await Delay(wait > MaxRetryDelay ? MaxRetryDelay : wait, cancellationToken);
                    continue;
                }

                logger.LogWarning("Graph {Operation} terminó con HTTP {StatusCode}.", operation, code);
                return MapError(response.StatusCode);
            }
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
                await Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
            }
            catch (HttpRequestException)
            {
                logger.LogWarning("Graph {Operation} falló por un error de red.", operation);
                return new(false, SharePointExplorerStatus.TransientError, TransientMessage, null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Timeout del HttpClient, no cancelación del usuario.
                if (attempt >= MaxAttempts)
                    return new(false, SharePointExplorerStatus.TransientError, TransientMessage, null);
            }
            catch (JsonException)
            {
                return new(false, SharePointExplorerStatus.Error, "Microsoft Graph devolvió una respuesta no válida.", null);
            }
            finally
            {
                response?.Dispose();
            }
        }
    }

    private const string TransientMessage = "Microsoft Graph no respondió correctamente. Inténtalo de nuevo en unos momentos.";

    private static GraphCall MapError(HttpStatusCode code) => code switch
    {
        HttpStatusCode.Unauthorized => new(false, SharePointExplorerStatus.Unauthorized,
            "La sesión no es válida o expiró. Cierra sesión e inicia sesión nuevamente.", null),
        HttpStatusCode.Forbidden => new(false, SharePointExplorerStatus.Forbidden,
            "Tu usuario no tiene permiso para acceder a este recurso de SharePoint.", null),
        HttpStatusCode.NotFound => new(false, SharePointExplorerStatus.NotFound,
            "El recurso solicitado no existe o no es visible para tu usuario.", null),
        HttpStatusCode.TooManyRequests => new(false, SharePointExplorerStatus.Throttled,
            "Microsoft Graph limitó temporalmente las solicitudes. Inténtalo de nuevo en unos momentos.", null),
        >= HttpStatusCode.InternalServerError => new(false, SharePointExplorerStatus.TransientError, TransientMessage, null),
        _ => new(false, SharePointExplorerStatus.Error, "Microsoft Graph rechazó la solicitud.", null)
    };

    internal static bool TryBuildUri(string pathOrNextLink, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(pathOrNextLink)) return false;

        if (Uri.TryCreate(pathOrNextLink, UriKind.Absolute, out var absolute))
        {
            // Solo nextLink propio de Graph.
            if (absolute.Scheme != Uri.UriSchemeHttps
                || !string.Equals(absolute.Host, "graph.microsoft.com", StringComparison.OrdinalIgnoreCase)
                || !absolute.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal))
                return false;
            uri = absolute;
            return true;
        }

        if (pathOrNextLink.StartsWith('/') || pathOrNextLink.StartsWith("//") || pathOrNextLink.Contains("://")
            || !Uri.TryCreate(pathOrNextLink, UriKind.Relative, out var relative))
            return false;
        uri = relative;
        return true;
    }

    internal static bool TryParseSiteUrl(string? value, out string host, out string? serverRelativePath)
    {
        host = ""; serverRelativePath = null;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps
            || !url.IsDefaultPort
            || !string.IsNullOrEmpty(url.UserInfo)
            || !SharePointHostRegex().IsMatch(url.Host))
            return false;

        host = url.Host.ToLowerInvariant();
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();
        if (segments.Length == 0) return true; // sitio raíz del tenant
        if (segments.Length >= 2 && segments[0].ToLowerInvariant() is "sites" or "teams")
        {
            if (segments.Take(2).Any(x => x is "." or ".." || x.Contains('/') || x.Contains((char)92))) return false;
            serverRelativePath = "/" + segments[0].ToLowerInvariant() + "/" + Uri.EscapeDataString(segments[1]);
            return true;
        }
        return false;
    }

    private static SharePointDocumentModel ToDocument(JsonElement item, string id, string name, string extension, string driveId) =>
        new(id, name, extension,
            item.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : 0,
            item.TryGetProperty("lastModifiedDateTime", out var date) && date.TryGetDateTimeOffset(out var when) ? when : default,
            Str(item, "webUrl"), driveId);

    private static IEnumerable<JsonElement> Values(JsonElement root) =>
        root.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static string? NextLink(JsonElement root) =>
        root.TryGetProperty("@odata.nextLink", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;

    private static string Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static string JoinPath(string basePath, string name) =>
        (basePath == "/" ? "" : basePath.TrimEnd('/')) + "/" + name;

    private static SharePointExplorerResult<T> Fail<T>(SharePointExplorerStatus status, string message) =>
        SharePointExplorerResult<T>.Failure(status, message);

    private static SharePointExplorerResult<T> Fail<T>(GraphCall call) => Fail<T>(call.Status, call.Message);

    // Selección del usuario (sitio + bibliotecas permitidas) en memoria; no contiene tokens.
    private string? UserKey()
    {
        var user = httpContextAccessor.HttpContext?.User;
        var id = user?.FindFirstValue("http://schemas.microsoft.com/identity/claims/objectidentifier")
                 ?? user?.FindFirstValue("oid") ?? user?.FindFirstValue(ClaimTypes.NameIdentifier);
        return string.IsNullOrEmpty(id) ? null : "sp-selection:" + id;
    }

    private Selection? GetSelection() =>
        UserKey() is { } key && cache.TryGetValue(key, out Selection? s) ? s : null;

    private void SetSelection(Selection selection)
    {
        if (UserKey() is { } key)
            cache.Set(key, selection, new MemoryCacheEntryOptions { SlidingExpiration = SelectionLifetime });
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*\.sharepoint\.com$", RegexOptions.IgnoreCase)]
    private static partial Regex SharePointHostRegex();
    [GeneratedRegex(@"^[A-Za-z0-9.\-]+,[0-9a-fA-F\-]{36},[0-9a-fA-F\-]{36}$")]
    private static partial Regex SiteIdRegex();
    [GeneratedRegex(@"^b![A-Za-z0-9_\-=]{1,200}$")]
    private static partial Regex DriveIdRegex();
    [GeneratedRegex(@"^[A-Za-z0-9!_\-=.]{1,200}$")]
    private static partial Regex ItemIdRegex();
}
