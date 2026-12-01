using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Spagoszohobook.Models;
using Spagoszohobook.Models.Documents;

namespace Spagoszohobook.Services.Documents;

public sealed class DocumentProcessingOptions
{
    public const string SectionName = "DocumentProcessing";
    /// <summary>Tamaño máximo por archivo (MB).</summary>
    public int MaxFileSizeMb { get; set; } = 10;
    /// <summary>Máximo de PDF por ejecución, para acotar el consumo de Graph y memoria.</summary>
    public int MaxFilesPerRun { get; set; } = 50;
    /// <summary>Recurso beta de Graph para tenants que rechazan enlaces temporales de SharePoint.</summary>
    public bool UseBetaContentStreamFallback { get; set; }
    public long MaxFileSizeBytes => Math.Max(1, MaxFileSizeMb) * 1024L * 1024L;
}

/// <summary>Indica si un drive pertenece al sitio que el usuario resolvió (sin exponer la selección).</summary>
public interface IAuthorizedDriveProvider
{
    bool IsAuthorizedDrive(string driveId);
}

public interface IUserContext
{
    bool IsAuthenticated { get; }
    /// <summary>Identificador estable del usuario (oid). Aísla los datos temporales por usuario.</summary>
    string? UserKey { get; }
    /// <summary>Object ID (oid) de Microsoft Entra ID como Guid, o null si no hay sesión o el claim no es válido.</summary>
    Guid? ObjectId => Guid.TryParse(UserKey, out var oid) ? oid : null;
    string? DisplayName => null;
    string? Email => null;
}

public sealed class HttpUserContext(IHttpContextAccessor accessor) : IUserContext
{
    public bool IsAuthenticated => accessor.HttpContext?.User.Identity?.IsAuthenticated == true;
    public string? UserKey
    {
        get
        {
            var user = accessor.HttpContext?.User;
            if (user?.Identity?.IsAuthenticated != true) return null;
            return user.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value
                   ?? user.FindFirst("oid")?.Value
                   ?? user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        }
    }

    public string? DisplayName
    {
        get
        {
            var user = accessor.HttpContext?.User;
            return user?.FindFirst("name")?.Value ?? user?.Identity?.Name;
        }
    }

    public string? Email
    {
        get
        {
            var user = accessor.HttpContext?.User;
            return user?.FindFirst("preferred_username")?.Value
                   ?? user?.FindFirst("email")?.Value
                   ?? user?.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value
                   ?? user?.FindFirst(System.Security.Claims.ClaimTypes.Upn)?.Value;
        }
    }
}

public sealed record FileContent(FileVersion Version, byte[] Bytes);

/// <summary>Acceso de SOLO LECTURA al contenido de archivos. No expone ninguna operación de escritura.</summary>
public interface ISharePointFileContentService
{
    Task<SharePointExplorerResult<FileVersion>> GetVersionAsync(string driveId, string itemId, CancellationToken cancellationToken);
    Task<SharePointExplorerResult<byte[]>> DownloadAsync(string driveId, string itemId, CancellationToken cancellationToken);
}

/// <summary>
/// GET /drives/{driveId}/items/{itemId}/content con el token delegado del usuario.
/// Graph responde 302 a una URL pre-autenticada de SharePoint: se siguen manualmente las redirecciones,
/// el Bearer solo viaja a graph.microsoft.com y la descarga pre-autenticada va SIN Authorization.
/// </summary>
public sealed partial class GraphSharePointFileContentService(
    IHttpClientFactory httpClientFactory,
    IAuthorizedDriveProvider drives,
    IUserContext user,
    GraphAuthStatus authStatus,
    IOptions<DocumentProcessingOptions> options,
    ILogger<GraphSharePointFileContentService> logger) : ISharePointFileContentService
{
    public const string AuthenticatedClient = "MicrosoftGraphContent";
    public const string PreAuthenticatedClient = "SharePointDownload";
    private const int MaxRedirects = 3;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public async Task<SharePointExplorerResult<FileVersion>> GetVersionAsync(
        string driveId, string itemId, CancellationToken cancellationToken)
    {
        if (!Gate<FileVersion>(driveId, itemId, out var failure)) return failure!;

        var client = httpClientFactory.CreateClient(GraphDelegated.HttpClientName);
        using var response = await SendWithRetryAsync(client, new Uri(
            $"drives/{driveId}/items/{Uri.EscapeDataString(itemId)}?$select=id,name,size,eTag,cTag,lastModifiedDateTime,file", UriKind.Relative), cancellationToken);
        if (!response.IsSuccessStatusCode) return Map<FileVersion>(response.StatusCode);

        try
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var root = doc.RootElement;
            if (!root.TryGetProperty("file", out _))
                return Fail<FileVersion>(SharePointExplorerStatus.NotFound, "El elemento no es un archivo.");
            string S(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
            return SharePointExplorerResult<FileVersion>.Success(new FileVersion(
                driveId, itemId, S("name"),
                root.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : 0,
                S("eTag") is { Length: > 0 } e ? e : null,
                S("cTag") is { Length: > 0 } c ? c : null,
                root.TryGetProperty("lastModifiedDateTime", out var lm) && lm.TryGetDateTimeOffset(out var when) ? when : null));
        }
        catch (System.Text.Json.JsonException)
        {
            return Fail<FileVersion>(SharePointExplorerStatus.Error, "Microsoft Graph devolvió una respuesta no válida.");
        }
    }

    public async Task<SharePointExplorerResult<byte[]>> DownloadAsync(
        string driveId, string itemId, CancellationToken cancellationToken)
    {
        if (!Gate<byte[]>(driveId, itemId, out var failure)) return failure!;

        var max = options.Value.MaxFileSizeBytes;
        var uri = new Uri($"drives/{driveId}/items/{Uri.EscapeDataString(itemId)}/content", UriKind.Relative);
        HttpClient client = httpClientFactory.CreateClient(AuthenticatedClient);
        var downloadingFromSharePoint = false;
        var temporaryTokenInLink = false;

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var response = await SendWithRetryAsync(client, uri, cancellationToken);

            if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location;
                if (location is null) return Fail<byte[]>(SharePointExplorerStatus.Error, "Redirección de descarga sin destino.");
                var baseUri = uri.IsAbsoluteUri ? uri : new Uri(client.BaseAddress!, uri);
                var target = location.IsAbsoluteUri ? location : new Uri(baseUri, location);

                if (target.Scheme != Uri.UriSchemeHttps)
                    return Fail<byte[]>(SharePointExplorerStatus.Error, "Redirección de descarga no permitida.");
                if (string.Equals(target.Host, "graph.microsoft.com", StringComparison.OrdinalIgnoreCase)
                    && target.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal))
                {
                    client = httpClientFactory.CreateClient(AuthenticatedClient);
                    downloadingFromSharePoint = false;
                }
                else if (SharePointHost().IsMatch(target.Host))
                {
                    client = httpClientFactory.CreateClient(PreAuthenticatedClient); // sin Bearer
                    downloadingFromSharePoint = true;
                    temporaryTokenInLink = target.Query.Contains("tempauth=", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    logger.LogWarning("Se rechazó una redirección de descarga hacia un host no autorizado.");
                    return Fail<byte[]>(SharePointExplorerStatus.Error, "La descarga redirigió a un destino no autorizado.");
                }
                uri = target;
                continue;
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                if (downloadingFromSharePoint && options.Value.UseBetaContentStreamFallback)
                    return await DownloadViaContentStreamAsync(driveId, itemId, max, temporaryTokenInLink, cancellationToken);
                return Fail<byte[]>(SharePointExplorerStatus.Forbidden, downloadingFromSharePoint
                    ? "SharePoint rechazó el enlace temporal de descarga (HTTP 403). El Excel aparece en la lista, pero no se pudo leer su contenido."
                    : "Microsoft Graph denegó la descarga del Excel (HTTP 403). Ver el archivo en la lista no confirma permiso para leer su contenido.");
            }
            if (!response.IsSuccessStatusCode) return Map<byte[]>(response.StatusCode);

            return await ReadContentAsync(response, max, cancellationToken);
        }

        return Fail<byte[]>(SharePointExplorerStatus.Error, "Demasiadas redirecciones en la descarga.");
    }

    private async Task<SharePointExplorerResult<byte[]>> DownloadViaContentStreamAsync(
        string driveId, string itemId, long max, bool temporaryTokenInLink, CancellationToken ct)
    {
        // El recurso beta devuelve bytes desde Graph con el token delegado; no se usa el enlace temporal rechazado.
        var url = new Uri($"https://graph.microsoft.com/beta/drives/{driveId}/items/{Uri.EscapeDataString(itemId)}/contentStream");
        var graph = httpClientFactory.CreateClient(AuthenticatedClient);
        using var response = await SendWithRetryAsync(graph, url, ct);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            logger.LogWarning("La descarga alternativa de Graph beta terminó con HTTP {StatusCode}.", (int)response.StatusCode);
            var errorCode = await ReadGraphErrorCodeAsync(response, ct);
            var codeDetail = errorCode is null ? "" : $" Código Graph: {errorCode}.";
            var linkDetail = temporaryTokenInLink
                ? " El enlace de SharePoint sí incluía un token temporal."
                : " El enlace de SharePoint no incluía un token temporal.";
            return Fail<byte[]>(response.StatusCode == HttpStatusCode.Forbidden
                ? SharePointExplorerStatus.Forbidden : SharePointExplorerStatus.Error,
                $"SharePoint rechazó la descarga (403) y Graph beta respondió HTTP {(int)response.StatusCode}.{codeDetail}{linkDetail}");
        }
        return await ReadContentAsync(response, max, ct);
    }

    private static async Task<string?> ReadGraphErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[8192];
            var count = await stream.ReadAsync(buffer, ct);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            var code = json.RootElement.GetProperty("error").GetProperty("code").GetString();
            return code is { Length: > 0 and <= 80 } && code.All(c => char.IsLetterOrDigit(c) || c is '_' or '-')
                ? code : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<SharePointExplorerResult<byte[]>> ReadContentAsync(
        HttpResponseMessage response, long max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > max)
            return Fail<byte[]>(SharePointExplorerStatus.InvalidInput, TooLarge(max));
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) return Fail<byte[]>(SharePointExplorerStatus.InvalidInput, TooLarge(max));
            buffer.Write(chunk, 0, read);
        }
        return SharePointExplorerResult<byte[]>.Success(buffer.ToArray());
    }

    public static string TooLarge(long maxBytes) =>
        $"El archivo supera el tamaño máximo permitido ({maxBytes / (1024 * 1024)} MB).";

    private bool Gate<T>(string driveId, string itemId, out SharePointExplorerResult<T>? failure)
    {
        failure = null;
        if (!authStatus.IsGraphMode || !authStatus.IsAzureAdConfigured)
            failure = Fail<T>(SharePointExplorerStatus.NotConfigured, authStatus.ConfigurationError ?? "La conexión real con Microsoft Graph no está activada.");
        else if (!user.IsAuthenticated)
            failure = Fail<T>(SharePointExplorerStatus.Unauthorized, "Inicia sesión para leer documentos de SharePoint.");
        else if (!DriveId().IsMatch(driveId ?? "") || !ItemId().IsMatch(itemId ?? "") || itemId == "root")
            failure = Fail<T>(SharePointExplorerStatus.InvalidInput, "Los identificadores del archivo no son válidos.");
        else if (!drives.IsAuthorizedDrive(driveId!))
            failure = Fail<T>(SharePointExplorerStatus.InvalidInput, "La biblioteca no corresponde al sitio seleccionado.");
        return failure is null;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri); // solo GET: este servicio no escribe
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
                await Delay(TimeSpan.FromSeconds(attempt), ct);
                continue;
            }
            catch (HttpRequestException)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt >= MaxAttempts) return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
                continue;
            }

            if ((int)response.StatusCode is 429 or 502 or 503 or 504 && attempt < MaxAttempts)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt);
                response.Dispose();
                await Delay(wait > MaxRetryDelay ? MaxRetryDelay : wait, ct);
                continue;
            }
            if (!response.IsSuccessStatusCode && (int)response.StatusCode >= 400)
                logger.LogWarning("Descarga de archivo desde {Host} respondió HTTP {StatusCode}.",
                    uri.IsAbsoluteUri ? uri.Host : "graph.microsoft.com", (int)response.StatusCode);
            return response;
        }
    }

    private static SharePointExplorerResult<T> Map<T>(HttpStatusCode code) => code switch
    {
        HttpStatusCode.Unauthorized => Fail<T>(SharePointExplorerStatus.Unauthorized, "La sesión no es válida o expiró. Inicia sesión nuevamente."),
        HttpStatusCode.Forbidden => Fail<T>(SharePointExplorerStatus.Forbidden, "Tu usuario no tiene permiso para leer este archivo."),
        HttpStatusCode.NotFound => Fail<T>(SharePointExplorerStatus.NotFound, "El archivo no existe o no es visible para tu usuario."),
        HttpStatusCode.TooManyRequests => Fail<T>(SharePointExplorerStatus.Throttled, "Microsoft Graph limitó temporalmente las solicitudes. Inténtalo más tarde."),
        >= HttpStatusCode.InternalServerError => Fail<T>(SharePointExplorerStatus.TransientError, "Microsoft Graph no respondió correctamente. Inténtalo de nuevo."),
        _ => Fail<T>(SharePointExplorerStatus.Error, "Microsoft Graph rechazó la solicitud.")
    };

    private static SharePointExplorerResult<T> Fail<T>(SharePointExplorerStatus s, string m) => SharePointExplorerResult<T>.Failure(s, m);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*\.sharepoint\.com$", RegexOptions.IgnoreCase)] private static partial Regex SharePointHost();
    [GeneratedRegex(@"^b![A-Za-z0-9_\-=]{1,200}$")] private static partial Regex DriveId();
    [GeneratedRegex(@"^[A-Za-z0-9!_\-=.]{1,200}$")] private static partial Regex ItemId();
}
