using System.ComponentModel.DataAnnotations;

namespace Spagoszohobook.Models;

public record DocumentoViewModel(int Id, string Nombre, string Tipo, DateTime FechaRecepcion, string Origen, string Estado, string Descripcion);

public class DashboardViewModel
{
    public int Recibidos { get; init; }
    public int Pendientes { get; init; }
    public int Procesados { get; init; }
    public int Errores { get; init; }
    public IReadOnlyList<DocumentoViewModel> UltimosDocumentos { get; init; } = [];
}

public class DocumentosIndexViewModel
{
    public string? Nombre { get; init; }
    public string? Tipo { get; init; }
    public string? Estado { get; init; }
    public DateTime? Fecha { get; init; }
    public IReadOnlyList<DocumentoViewModel> Documentos { get; init; } = [];
    public bool IsGraphMode { get; init; }
    public Spagoszohobook.Models.Documents.AnalysisRun? Run { get; init; }
    public string? Message { get; init; }
    public bool MessageIsError { get; init; }
}

public class DocumentoAnalisisViewModel
{
    public required Spagoszohobook.Models.Documents.ProcessedDocument Document { get; init; }
    public IReadOnlyDictionary<Guid, Spagoszohobook.Models.Documents.ProcessedDocument> Related { get; init; } =
        new Dictionary<Guid, Spagoszohobook.Models.Documents.ProcessedDocument>();
}

public record EventoHistorialViewModel(DateTime Fecha, string Modulo, string Accion, string Resultado, string Detalle);
