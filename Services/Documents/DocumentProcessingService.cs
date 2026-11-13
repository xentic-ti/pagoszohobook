using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Spagoszohobook.Models;
using Spagoszohobook.Models.Documents;

namespace Spagoszohobook.Services.Documents;

public interface IDocumentProcessingService
{
    /// <summary>Analiza manualmente los PDF de la carpeta seleccionada por el usuario. Solo lectura.</summary>
    Task<SharePointExplorerResult<AnalysisRun>> AnalyzeSelectedFolderAsync(bool forceReprocess, CancellationToken cancellationToken);
    AnalysisRun? GetCurrentRun();
    ProcessedDocument? GetDocument(Guid id);
    /// <summary>Procesa bytes ya obtenidos (sin SharePoint): extracción → clasificación → campos.</summary>
    ProcessedDocument ProcessContent(FileVersion file, byte[] content);
}

public sealed class DocumentProcessingService(
    ISharePointExplorerService explorer,
    ISharePointFileContentService content,
    IPdfTextExtractor pdf,
    IDocumentClassifier classifier,
    IInvoiceExtractor invoices,
    IDetractionExtractor detractions,
    IBankPaymentExtractor banks,
    IDocumentMatchingService matching,
    IAnalysisStore store,
    Spagoszohobook.Services.Configuration.IActiveFolderProvider activeFolder,
    IUserContext user,
    IOptions<DocumentProcessingOptions> options,
    TimeProvider clock,
    ILogger<DocumentProcessingService> logger) : IDocumentProcessingService
{
    public async Task<SharePointExplorerResult<AnalysisRun>> AnalyzeSelectedFolderAsync(
        bool forceReprocess, CancellationToken cancellationToken)
    {
        if (user.UserKey is not { } userKey)
            return Fail(SharePointExplorerStatus.Unauthorized, "Inicia sesión para analizar documentos.");

        // Solo se usa la carpeta ACTIVA del usuario, revalidada con Graph (si perdió el acceso, no se procesa nada).
        var active = await activeFolder.GetVerifiedActiveAsync(cancellationToken);
        if (!active.CanUse || active.Folder is not { } selection)
            return Fail(active.State == Spagoszohobook.Services.Configuration.ActiveFolderState.AccessLost
                    ? SharePointExplorerStatus.Forbidden : SharePointExplorerStatus.InvalidInput,
                string.IsNullOrWhiteSpace(active.Message) || active.State == Spagoszohobook.Services.Configuration.ActiveFolderState.None
                    ? "Define primero una carpeta activa: selecciona una carpeta en Configuración › SharePoint y actívala."
                    : active.Message);

        // El explorador valida que el drive pertenezca al sitio seleccionado y que los identificadores sean seguros.
        var listing = await explorer.ListFolderItemsAsync(selection.DriveId, selection.FolderItemId, cancellationToken);
        if (!listing.IsSuccess || listing.Value is null) return Fail(listing.Status, listing.Message);

        var started = clock.GetUtcNow();
        var all = listing.Value.Documents;
        var pdfs = all.Where(d => d.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)).ToList();
        var unsupported = all.Count - pdfs.Count;
        var truncated = pdfs.Count > options.Value.MaxFilesPerRun;
        pdfs = pdfs.Take(options.Value.MaxFilesPerRun).ToList();

        var results = new List<ProcessedDocument>();
        foreach (var file in pdfs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await ProcessFileAsync(userKey, file, forceReprocess, cancellationToken));
        }

        var links = matching.Match(results);
        var final = results.Select(d => links.TryGetValue(d.Id, out var m) ? d with { Match = m } : d).ToList();
        var run = new AnalysisRun(started, selection, listing.Value.CurrentFolder.Nombre,
            listing.Value.CurrentFolder.RutaRelativa, final, unsupported, truncated);
        store.SetRun(userKey, run);
        logger.LogInformation("Análisis completado: {Files} archivo(s) PDF.", final.Count);
        return SharePointExplorerResult<AnalysisRun>.Success(run);
    }

    public AnalysisRun? GetCurrentRun() => user.UserKey is { } k ? store.GetRun(k) : null;

    public ProcessedDocument? GetDocument(Guid id) =>
        GetCurrentRun()?.Documents.FirstOrDefault(d => d.Id == id);

    private async Task<ProcessedDocument> ProcessFileAsync(
        string userKey, SharePointDocumentModel listed, bool force, CancellationToken ct)
    {
        var placeholder = new FileVersion(listed.DriveId, listed.ItemId, listed.Nombre, listed.Tamano, null, null, listed.FechaModificacion);

        var version = await content.GetVersionAsync(listed.DriveId, listed.ItemId, ct);
        if (!version.IsSuccess || version.Value is null)
            return Failed(placeholder, DocumentProcessingStatus.DownloadFailed, version.Message);
        var file = version.Value with { Name = string.IsNullOrEmpty(version.Value.Name) ? listed.Nombre : version.Value.Name };

        if (!force && store.FindReusable(userKey, file) is { } known)
            return known with { ReusedFromRegistry = true };

        if (file.Size > options.Value.MaxFileSizeBytes)
            return Failed(file, DocumentProcessingStatus.TooLarge, GraphSharePointFileContentService.TooLarge(options.Value.MaxFileSizeBytes));

        var download = await content.DownloadAsync(file.DriveId, file.ItemId, ct);
        if (!download.IsSuccess || download.Value is null)
            return Failed(file, download.Status == SharePointExplorerStatus.InvalidInput && download.Message.Contains("tamaño")
                ? DocumentProcessingStatus.TooLarge : DocumentProcessingStatus.DownloadFailed, download.Message);

        var hash = Convert.ToHexString(SHA256.HashData(download.Value));
        if (!force && store.FindByHash(userKey, hash) is { } sameContent)
        {
            var reused = sameContent with { Id = Guid.NewGuid(), File = file, ReusedFromRegistry = true, Match = null };
            store.Remember(userKey, reused);
            return reused;
        }

        var processed = ProcessContent(file, download.Value) with { ContentHash = hash };
        store.Remember(userKey, processed);
        return processed;
    }

    public ProcessedDocument ProcessContent(FileVersion file, byte[] bytes)
    {
        var now = clock.GetUtcNow();
        if (!bytes.AsSpan().StartsWith("%PDF-"u8))
            return Failed(file, DocumentProcessingStatus.Unsupported, "El contenido no es un PDF.");

        var text = pdf.Extract(bytes);
        if (text.Status == PdfTextStatus.Corrupt)
            return Failed(file, DocumentProcessingStatus.Corrupt, text.Message ?? "PDF dañado.");
        if (text.Status == PdfTextStatus.RequiresOcr)
            return new(Guid.NewGuid(), file, DocumentProcessingStatus.RequiresOcr, DocumentType.Unknown, null, null, [],
                [text.Message ?? "Requiere OCR."], text.Text, text.Message, null, now);

        var classification = classifier.Classify(text.Text);
        IExtractedDocumentData? data = null;
        IReadOnlyList<string> warnings = [];
        switch (classification.Type)
        {
            case DocumentType.Invoice:
                var inv = invoices.Extract(text.Text); data = inv.Data; warnings = inv.Warnings; break;
            case DocumentType.DetractionReceipt:
                var det = detractions.Extract(text.Text); data = det.Data; warnings = det.Warnings; break;
            case DocumentType.BankPaymentReceipt:
                var bank = banks.Extract(text.Text); data = bank.Data; warnings = bank.Warnings; break;
            default:
                warnings = [classification.Reason ?? "Tipo de documento no reconocido."]; break;
        }

        var status = classification.Type == DocumentType.Unknown || classification.RequiresReview
            ? DocumentProcessingStatus.NeedsReview : DocumentProcessingStatus.Processed;
        return new(Guid.NewGuid(), file, status, classification.Type, classification, data,
            data?.ToFields() ?? [], warnings, text.Text, null, null, now);
    }

    private ProcessedDocument Failed(FileVersion file, DocumentProcessingStatus status, string message) =>
        new(Guid.NewGuid(), file, status, DocumentType.Unknown, null, null, [], [message], "", message, null, clock.GetUtcNow());

    private static SharePointExplorerResult<AnalysisRun> Fail(SharePointExplorerStatus s, string m) =>
        SharePointExplorerResult<AnalysisRun>.Failure(s, m);
}
