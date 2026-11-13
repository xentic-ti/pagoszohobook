using System.ComponentModel.DataAnnotations;

namespace Spagoszohobook.Models;

public sealed record SharePointSiteModel(string SiteId, string Nombre, string Url);

public sealed record SharePointLibraryModel(string DriveId, string Nombre, string Descripcion);

public sealed record SharePointFolderModel(
    string ItemId,
    string Nombre,
    string RutaRelativa,
    string DriveId,
    int? CantidadElementos,
    string? ParentItemId = null);

public sealed record SharePointDocumentModel(
    string ItemId,
    string Nombre,
    string Extension,
    long Tamano,
    DateTimeOffset FechaModificacion,
    string UrlSharePoint,
    string DriveId);

public sealed class SharePointSourceConfiguration
{
    [Required(ErrorMessage = "La URL del sitio es obligatoria.")]
    [HttpsSharePointUrl]
    [Display(Name = "URL del sitio SharePoint")]
    public string SiteUrl { get; set; } = "https://demo.sharepoint.com/sites/finanzas";

    [Display(Name = "Site ID (opcional)")]
    public string? SiteId { get; set; }

    public string? DriveId { get; set; }
    public string? FolderItemId { get; set; }
    public string? RelativePath { get; set; }

    [Range(1, 1440, ErrorMessage = "La frecuencia debe estar entre 1 y 1440 minutos.")]
    [Display(Name = "Frecuencia de consulta (minutos)")]
    public int PollingFrequencyMinutes { get; set; } = 15;

    [Display(Name = "Supervisión automática")]
    public bool MonitoringEnabled { get; set; }
}

public sealed class HttpsSharePointUrlAttribute : ValidationAttribute
{
    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text)) return ValidationResult.Success;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase))
        {
            return new ValidationResult("Introduce una URL HTTPS válida de SharePoint.");
        }

        return ValidationResult.Success;
    }
}

public enum SharePointExplorerStatus
{
    Success,
    NotConfigured,
    NotImplemented,
    NotFound,
    InvalidInput,
    Unauthorized,
    Forbidden,
    Throttled,
    TransientError,
    Error
}

public sealed record SharePointExplorerResult<T>(SharePointExplorerStatus Status, T? Value, string Message)
{
    public bool IsSuccess => Status == SharePointExplorerStatus.Success;
    public static SharePointExplorerResult<T> Success(T value) => new(SharePointExplorerStatus.Success, value, string.Empty);
    public static SharePointExplorerResult<T> Failure(SharePointExplorerStatus status, string message) => new(status, default, message);
}

public sealed record SharePointFolderContents(
    SharePointFolderModel CurrentFolder,
    IReadOnlyList<SharePointFolderModel> Breadcrumb,
    IReadOnlyList<SharePointFolderModel> Folders,
    IReadOnlyList<SharePointDocumentModel> Documents);

public sealed class SharePointExplorerPageViewModel
{
    public SharePointSourceConfiguration Configuration { get; set; } = new();
    public SharePointSiteModel Site { get; init; } = new("demo-site", "Sitio financiero (demostración)", "https://demo.sharepoint.com/sites/finanzas");
    public IReadOnlyList<SharePointLibraryModel> Libraries { get; init; } = [];
    public string? CurrentDriveId { get; init; }
    public SharePointFolderContents? Contents { get; init; }
    public SharePointFolderModel? SelectedFolder { get; init; }
    public string? SelectedLibraryName { get; init; }
    public int CompatibleDocumentCount { get; init; }
    public string? Message { get; init; }
    public bool HasExplorerError { get; init; }
    public bool IsGraphMode { get; init; }
    public bool IsAuthenticated { get; init; }
    public string? UserName { get; init; }
    /// <summary>True solo cuando una consulta real a Graph terminó correctamente.</summary>
    public bool IsConnected { get; init; }
    /// <summary>Configuraciones guardadas en SQL Server (catálogo compartido; el esquema actual no las asocia a un usuario).</summary>
    public IReadOnlyList<Spagoszohobook.Services.Configuration.SavedSharePointConfiguration> SavedConfigurations { get; set; } = [];
    public string? SavedConfigurationsMessage { get; set; }
    /// <summary>Carpeta activa del usuario autenticado (persistida en SQL). Distinta de la selección temporal y de las guardadas.</summary>
    public Spagoszohobook.Services.Configuration.ActiveFolderResult? ActiveFolder { get; set; }
}
