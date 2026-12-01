using System.Globalization;
using System.Text;
using System.Text.Json;
using Spagoszohobook.Models;
using Spagoszohobook.Services.Configuration;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Services.Cobranzas;

public sealed record CobranzaImportResult(string FolderId, string FolderPath, string Excel, string VoucherFolderPath,
    IReadOnlyList<CobranzaImportada> Rows, IReadOnlyList<string> VoucherFiles)
{
    public string? WorkbookDriveId { get; init; }
    public string? WorkbookItemId { get; init; }
    public DateTimeOffset ImportedAt { get; init; } = DateTimeOffset.UtcNow;
    public Guid ImportId { get; init; } = Guid.NewGuid();
    public ZohoValidationBatch? Validation { get; init; }
}

/// <summary>Lee una carpeta de la biblioteca activa elegida en el explorador.</summary>
public sealed class SharePointCobranzasImportService(
    IActiveFolderProvider activeFolder,
    ISharePointExplorerService explorer,
    ISharePointFileContentService content,
    FlujoEfectivoReader reader,
    IHttpClientFactory? httpClients = null)
{
    public async Task<(SharePointFolderContents? Contents, string? Error)> BrowseAsync(string? folderId, CancellationToken ct)
    {
        var active = await activeFolder.GetVerifiedActiveAsync(ct);
        if (!active.CanUse || active.Folder is null)
            return (null, active.Message.Length > 0 ? active.Message : "Activa una carpeta de SharePoint en Configuración.");
        var result = await explorer.ListFolderItemsAsync(active.Folder.DriveId,
            string.IsNullOrWhiteSpace(folderId) ? "root" : folderId, ct);
        return result.IsSuccess ? (result.Value, null) : (null, result.Message);
    }

    public async Task<(CobranzaImportResult? Import, string? Error)> ImportAsync(
        string? folderId, string? workbookId, string? voucherFolderId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folderId)) return (null, "Selecciona una carpeta de SharePoint.");
        var (batch, error) = await BrowseAsync(folderId, ct);
        if (batch is null) return (null, error);
        var workbook = batch.Documents.SingleOrDefault(x => x.ItemId == workbookId && x.Extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase));
        if (workbook is null) return (null, "Selecciona un Excel .xlsx de la carpeta mostrada.");
        var (voucherFolder, voucherError) = await ResolveVoucherFolderAsync(batch, voucherFolderId, ct);
        if (voucherFolder is null) return (null, voucherError);
        string? directReadError = null;
        // Leer las celdas en Graph evita la redirección a download.aspx que puede devolver 403.
        if (httpClients is not null)
        {
            var graph = httpClients.CreateClient(GraphDelegated.HttpClientName);
            var endpoint = $"drives/{Uri.EscapeDataString(workbook.DriveId)}/items/{Uri.EscapeDataString(workbook.ItemId)}"
                + "/workbook/worksheets/Tabla_FlujoEfectivoXENTIC/usedRange(valuesOnly=true)?$select=values,text,rowIndex,columnIndex";
            using var response = await graph.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
            {
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > 25 * 1024 * 1024)
                        return (null, "La hoja del Excel supera el tamaño máximo permitido para su lectura.");
                    buffer.Write(chunk, 0, read);
                }
                buffer.Position = 0;
                using var json = await JsonDocument.ParseAsync(buffer, cancellationToken: ct);
                return (BuildResult(batch, voucherFolder, workbook.Nombre, reader.ReadGraphRange(json.RootElement)) with { WorkbookDriveId = workbook.DriveId, WorkbookItemId = workbook.ItemId }, null);
            }
            directReadError = $"La lectura directa de Excel respondió HTTP {(int)response.StatusCode}. ";
            // Si el servicio de Excel no puede abrir el libro, conservar la descarga estándar.
        }
        var download = await content.DownloadAsync(workbook.DriveId, workbook.ItemId, ct);
        if (!download.IsSuccess || download.Value is null)
            return (null, directReadError + "No se pudo descargar el Excel: " + download.Message);
        using var stream = new MemoryStream(download.Value, writable: false);
        return (BuildResult(batch, voucherFolder, workbook.Nombre, reader.Read(stream)) with { WorkbookDriveId = workbook.DriveId, WorkbookItemId = workbook.ItemId }, null);
    }

    private async Task<(SharePointFolderContents? Folder, string? Error)> ResolveVoucherFolderAsync(
        SharePointFolderContents batch, string? voucherFolderId, CancellationToken ct)
    {
        SharePointFolderContents voucherFolder = batch;
        if (!string.IsNullOrWhiteSpace(voucherFolderId) && voucherFolderId != batch.CurrentFolder.ItemId)
        {
            // Solo se permite una subcarpeta visible en la carpeta del Excel; el navegador no elige un ID arbitrario.
            var selected = batch.Folders.SingleOrDefault(x => x.ItemId == voucherFolderId);
            if (selected is null) return (null, "Selecciona una subcarpeta de comprobantes válida.");
            var listed = await explorer.ListFolderItemsAsync(selected.DriveId, selected.ItemId, ct);
            if (!listed.IsSuccess || listed.Value is null) return (null, listed.Message);
            voucherFolder = listed.Value;
        }
        return (voucherFolder, null);
    }

    private static CobranzaImportResult BuildResult(SharePointFolderContents batch,
        SharePointFolderContents voucherFolder, string excelName, IReadOnlyList<CobranzaImportada> rows)
    {
        var vouchers = voucherFolder.Documents.Where(x => x.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)).ToArray();
        var enriched = rows.Select(row => MatchVoucher(row, vouchers)).ToArray();
        var reused = enriched.Where(x => x.VoucherArchivo is not null).GroupBy(x => x.VoucherArchivo!, StringComparer.OrdinalIgnoreCase)
            .Where(x => x.Count() > 1).Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        enriched = enriched.Select(x => x.VoucherArchivo is not null && reused.Contains(x.VoucherArchivo)
            ? x with { Observacion = AddIssue(x.Observacion, "El mismo PDF coincide con varias filas; revisa la asignación") } : x).ToArray();
        return new CobranzaImportResult(batch.CurrentFolder.ItemId, batch.CurrentFolder.RutaRelativa, excelName,
            voucherFolder.CurrentFolder.RutaRelativa, enriched,
            vouchers.Select(x => x.Nombre).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());
    }


    internal static CobranzaImportada MatchVoucher(CobranzaImportada row, IReadOnlyList<SharePointDocumentModel> documents)
    {
        if (row.Documento.Contains("POR IDENTIFICAR", StringComparison.OrdinalIgnoreCase)
            || row.Documento.Contains("3XXX", StringComparison.OrdinalIgnoreCase))
            return row with { Observacion = AddIssue(row.Observacion, "Documento pendiente de identificar por el agente") };
        var invoice = Normalize(row.Documento);
        var client = Normalize(row.Cliente);
        var date = row.Fecha?.ToString("ddMMyy", CultureInfo.InvariantCulture);
        if (invoice.Length > 0 && client.Length > 0 && date is not null)
        {
            var agentMatches = documents.Where(file =>
            {
                var stem = Normalize(Path.GetFileNameWithoutExtension(file.Nombre));
                return stem.StartsWith(invoice, StringComparison.Ordinal)
                    && stem.Length >= invoice.Length + client.Length + date.Length
                    && stem.AsSpan(invoice.Length).StartsWith(client, StringComparison.Ordinal)
                    && stem.AsSpan(invoice.Length + client.Length).StartsWith(date, StringComparison.Ordinal);
            }).ToArray();
            if (agentMatches.Length == 1)
                return row with { VoucherArchivo = agentMatches[0].Nombre, VoucherUrl = agentMatches[0].UrlSharePoint,
                    VoucherDriveId = agentMatches[0].DriveId, VoucherItemId = agentMatches[0].ItemId,
                    Identificacion = "Factura, cliente y fecha en nombre de PDF" };
            if (agentMatches.Length > 1)
                return row with { Observacion = AddIssue(row.Observacion, "Varios PDFs coinciden con factura, cliente y fecha") };
        }
        var number = Normalize(row.Voucher);
        if (number.Length >= 4)
        {
            var matches = documents.Where(file =>
            {
                var stem = Normalize(Path.GetFileNameWithoutExtension(file.Nombre));
                return stem == number || (number.Length >= 8 && stem.Contains(number, StringComparison.Ordinal));
            }).ToArray();
            if (matches.Length == 1)
                return row with { VoucherArchivo = matches[0].Nombre, VoucherUrl = matches[0].UrlSharePoint,
                    VoucherDriveId = matches[0].DriveId, VoucherItemId = matches[0].ItemId,
                    Identificacion = "Número de voucher en nombre de PDF" };
            if (matches.Length > 1)
                return row with { Observacion = AddIssue(row.Observacion, "Varios PDFs contienen el número de voucher") };
        }
        return row with { Observacion = AddIssue(row.Observacion, "Comprobante no identificado en la carpeta seleccionada; revisa factura, cliente y fecha") };
    }

    private static string Normalize(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        return new string(decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
    }
    private static string AddIssue(string previous, string issue) => previous.Length == 0 ? issue : previous + "; " + issue;
}
