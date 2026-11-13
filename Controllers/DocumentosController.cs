using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Identity.Web;
using Spagoszohobook.Models;
using Spagoszohobook.Models.Documents;
using Spagoszohobook.Services;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Controllers;

// En modo demostración la política permite el acceso; con SharePoint:Provider=Graph exige usuario autenticado.
[Authorize(Policy = GraphDelegated.PolicyName)]
[AuthorizeForScopes(Scopes = ["User.Read", "Sites.ReadWrite.All", "Files.ReadWrite.All"])]
public class DocumentosController(
    GraphAuthStatus authStatus,
    IDocumentProcessingService processing) : Controller
{
    public IActionResult Index(string? nombre, string? tipo, string? estado, DateTime? fecha)
    {
        var query = DemoData.Documentos.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(nombre)) query = query.Where(x => x.Nombre.Contains(nombre, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(tipo)) query = query.Where(x => x.Tipo.Equals(tipo, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(estado)) query = query.Where(x => x.Estado.Equals(estado, StringComparison.OrdinalIgnoreCase));
        if (fecha.HasValue) query = query.Where(x => x.FechaRecepcion.Date == fecha.Value.Date);

        return View(new DocumentosIndexViewModel
        {
            Nombre = nombre, Tipo = tipo, Estado = estado, Fecha = fecha, Documentos = query.ToList(),
            IsGraphMode = authStatus.IsGraphMode,
            Run = authStatus.IsGraphMode ? processing.GetCurrentRun() : null,
            Message = TempData["AnalysisMessage"] as string,
            MessageIsError = TempData["AnalysisError"] is true
        });
    }

    /// <summary>Ejecución manual. No lee identificadores del cliente: la carpeta sale de la selección del usuario en el servidor.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Analizar(bool reprocesar, CancellationToken cancellationToken)
    {
        if (!authStatus.IsGraphMode)
        {
            TempData["AnalysisMessage"] = "El análisis real requiere SharePoint:Provider=Graph. El modo demostración no lee archivos.";
            TempData["AnalysisError"] = true;
            return RedirectToAction(nameof(Index));
        }

        var result = await processing.AnalyzeSelectedFolderAsync(reprocesar, cancellationToken);
        TempData["AnalysisMessage"] = result.IsSuccess
            ? $"Análisis completado: {result.Value!.Documents.Count} PDF procesado(s). Resultados temporales, sin guardar."
            : result.Message;
        TempData["AnalysisError"] = !result.IsSuccess;
        return RedirectToAction(nameof(Index));
    }

    public IActionResult DetalleAnalisis(Guid id)
    {
        // Solo se resuelve dentro de la ejecución del usuario autenticado: otro usuario obtiene 404.
        var document = authStatus.IsGraphMode ? processing.GetDocument(id) : null;
        if (document is null) return NotFound();
        var related = processing.GetCurrentRun()!.Documents.ToDictionary(d => d.Id);
        return View(new DocumentoAnalisisViewModel { Document = document, Related = related });
    }

    public IActionResult Detalle(int id)
    {
        var documento = DemoData.Documentos.FirstOrDefault(x => x.Id == id);
        return documento is null ? NotFound() : View(documento);
    }
}
