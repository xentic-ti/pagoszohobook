using System.Globalization;

namespace Spagoszohobook.Models.Documents;

public enum DocumentType { Unknown = 0, Invoice, DetractionReceipt, BankPaymentReceipt }

public enum PdfTextStatus { Ok, RequiresOcr, Corrupt }

public enum DocumentProcessingStatus
{
    Processed,
    NeedsReview,
    RequiresOcr,
    Corrupt,
    TooLarge,
    DownloadFailed,
    Unsupported
}

public enum MatchStatus { Matched, PartialMatch, Ambiguous, Unmatched }

public sealed record PdfTextResult(PdfTextStatus Status, string Text, string RawText, int PageCount, string? Message);

public sealed record ClassificationResult(
    DocumentType Type, int Score, IReadOnlyList<string> Evidence, bool RequiresReview, string? Reason);

/// <summary>Campo para mostrar en pantalla. Value == null significa "no identificado" (nunca se inventa).</summary>
public sealed record ExtractedField(string Key, string Label, string? Value)
{
    public bool IsIdentified => !string.IsNullOrWhiteSpace(Value);
}

public interface IExtractedDocumentData
{
    IReadOnlyList<ExtractedField> ToFields();
}

public sealed record ExtractionOutcome<T>(T Data, IReadOnlyList<string> Warnings) where T : IExtractedDocumentData;

internal static class FieldFormat
{
    public static string? Date(DateOnly? d) => d?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    public static string? Money(decimal? m) => m?.ToString("0.00", CultureInfo.InvariantCulture);
    public static string? Join(IReadOnlyList<string> items) => items.Count == 0 ? null : string.Join(" | ", items);
}

/// <summary>Línea de detalle de la factura. Los componentes que no se pueden separar quedan en null.</summary>
public sealed record InvoiceLineItem(string Description, decimal? Quantity, string? Unit, decimal? UnitPrice, decimal? Amount)
{
    public override string ToString() => string.Join(" | ",
        Description, Quantity?.ToString("0.####", CultureInfo.InvariantCulture) ?? "—", Unit ?? "—",
        FieldFormat.Money(UnitPrice) ?? "—", FieldFormat.Money(Amount) ?? "—");
}

public sealed record InvoiceData(
    string? IssuerRuc, string? IssuerName,
    string? ReceiverRuc, string? ReceiverName,
    string? DocumentTypeName,
    string? RawId, string? NormalizedId,
    DateOnly? IssueDate, DateOnly? DueDate,
    string? Currency,
    decimal? Subtotal, decimal? Igv, decimal? Total,
    decimal? DetractionPercent, decimal? DetractionAmount,
    string? PaymentTerms,
    IReadOnlyList<string> Lines, IReadOnlyList<string> PurchaseOrders,
    string? Observations,
    IReadOnlyList<InvoiceLineItem>? Items = null) : IExtractedDocumentData
{
    public IReadOnlyList<ExtractedField> ToFields() =>
    [
        new("issuerRuc", "RUC emisor", IssuerRuc),
        new("issuerName", "Razón social emisor", IssuerName),
        new("receiverRuc", "RUC receptor", ReceiverRuc),
        new("receiverName", "Razón social receptor", ReceiverName),
        new("docType", "Tipo de comprobante", DocumentTypeName),
        new("id", "Serie y número", RawId),
        new("normalizedId", "Identificador normalizado", NormalizedId),
        new("issueDate", "Fecha de emisión", FieldFormat.Date(IssueDate)),
        new("dueDate", "Fecha de vencimiento", FieldFormat.Date(DueDate)),
        new("currency", "Moneda", Currency),
        new("subtotal", "Base imponible", FieldFormat.Money(Subtotal)),
        new("igv", "IGV", FieldFormat.Money(Igv)),
        new("total", "Total", FieldFormat.Money(Total)),
        new("detractionPercent", "Detracción (%)", DetractionPercent?.ToString("0.##", CultureInfo.InvariantCulture)),
        new("detractionAmount", "Detracción (monto S/)", FieldFormat.Money(DetractionAmount)),
        new("paymentTerms", "Forma de pago", PaymentTerms),
        new("lines", "Conceptos", FieldFormat.Join(Lines)),
        new("items", "Detalle (descripción | cantidad | unidad | precio | importe)",
            FieldFormat.Join((Items ?? []).Select(i => i.ToString()).ToList())),
        new("purchaseOrders", "Órdenes de compra", FieldFormat.Join(PurchaseOrders)),
        new("observations", "Observaciones", Observations)
    ];
}

public sealed record DetractionData(
    string? ReceiptNumber,
    string? SupplierRuc, string? AcquirerRuc,
    string? OperationType, string? GoodOrServiceType,
    string? RawInvoiceId, string? NormalizedInvoiceId,
    string? TaxPeriod,
    decimal? Amount, string? Currency,
    DateOnly? PaymentDate,
    string? OperationNumber,
    string? DetractionAccount,
    DateTime? PaymentDateTime = null) : IExtractedDocumentData
{
    public IReadOnlyList<ExtractedField> ToFields() =>
    [
        new("receiptNumber", "Número de constancia", ReceiptNumber),
        new("supplierRuc", "RUC proveedor", SupplierRuc),
        new("acquirerRuc", "RUC adquiriente", AcquirerRuc),
        new("operationType", "Tipo de operación", OperationType),
        new("goodType", "Tipo de bien o servicio", GoodOrServiceType),
        new("invoiceId", "Comprobante", RawInvoiceId),
        new("normalizedInvoiceId", "Comprobante normalizado", NormalizedInvoiceId),
        new("taxPeriod", "Periodo tributario", TaxPeriod),
        new("amount", "Monto depositado", FieldFormat.Money(Amount)),
        new("currency", "Moneda", Currency),
        new("paymentDate", "Fecha y hora de pago",
            PaymentDateTime?.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture) ?? FieldFormat.Date(PaymentDate)),
        new("operationNumber", "Número de operación", OperationNumber),
        new("account", "Cuenta de detracciones", DetractionAccount)
    ];
}

public sealed record PaymentApplication(
    string RawReference, string NormalizedReference, decimal? Amount, string? Currency);

public sealed record BankPaymentData(
    string? Bank, string? Payer, string? Beneficiary,
    DateOnly? OperationDate, string? Currency, decimal? TotalAmount,
    string? OperationId,
    IReadOnlyList<PaymentApplication> Applications) : IExtractedDocumentData
{
    public IReadOnlyList<ExtractedField> ToFields() =>
    [
        new("bank", "Entidad bancaria", Bank),
        new("payer", "Ordenante", Payer),
        new("beneficiary", "Beneficiario", Beneficiary),
        new("operationDate", "Fecha de operación", FieldFormat.Date(OperationDate)),
        new("currency", "Moneda", Currency),
        new("total", "Monto total abonado", FieldFormat.Money(TotalAmount)),
        new("operationId", "Identificador de operación", OperationId),
        new("applications", "Aplicaciones de pago", FieldFormat.Join(
            Applications.Select(a => $"{a.NormalizedReference}: {a.Currency} {FieldFormat.Money(a.Amount) ?? "—"}").ToList()))
    ];
}

/// <summary>
/// Conciliación contable. Es un concepto distinto de "vinculado": vincular documentos solo prueba que se refieren al
/// mismo comprobante. Esta fase nunca concilia; el estado queda reservado para la integración contable futura.
/// </summary>
public enum ReconciliationState { NotEvaluated = 0 }

public sealed record DocumentLink(
    string Kind, Guid? TargetId, string? TargetName, string Reference,
    MatchStatus Status, string Reason, decimal? Amount, string? Currency,
    string? AmountNote = null,
    ReconciliationState Reconciliation = ReconciliationState.NotEvaluated);

public sealed record DocumentMatchSummary(
    MatchStatus Status, IReadOnlyList<DocumentLink> Links,
    ReconciliationState Reconciliation = ReconciliationState.NotEvaluated);

/// <summary>Identidad/versión de un archivo en SharePoint.</summary>
public sealed record FileVersion(
    string DriveId, string ItemId, string Name, long Size,
    string? ETag, string? CTag, DateTimeOffset? ModifiedAt);

public sealed record ProcessedDocument(
    Guid Id,
    FileVersion File,
    DocumentProcessingStatus Status,
    DocumentType Type,
    ClassificationResult? Classification,
    IExtractedDocumentData? Data,
    IReadOnlyList<ExtractedField> Fields,
    IReadOnlyList<string> Warnings,
    string Text,
    string? Message,
    string? ContentHash,
    DateTimeOffset ProcessedAt,
    bool ReusedFromRegistry = false,
    DocumentMatchSummary? Match = null)
{
    public int IdentifiedFieldCount => Fields.Count(f => f.IsIdentified);
}

public sealed record SelectedFolderRef(string DriveId, string FolderItemId);

public sealed record AnalysisRun(
    DateTimeOffset StartedAt,
    SelectedFolderRef Folder,
    string FolderName,
    string FolderPath,
    IReadOnlyList<ProcessedDocument> Documents,
    int UnsupportedFileCount,
    bool Truncated);

/// <summary>Etiquetas en español para la interfaz.</summary>
public static class DocumentLabels
{
    public static string Type(DocumentType t) => t switch
    {
        DocumentType.Invoice => "Factura",
        DocumentType.DetractionReceipt => "Constancia de detracción",
        DocumentType.BankPaymentReceipt => "Comprobante bancario",
        _ => "Desconocido"
    };

    public static string Status(DocumentProcessingStatus s) => s switch
    {
        DocumentProcessingStatus.Processed => "Analizado",
        DocumentProcessingStatus.NeedsReview => "Requiere revisión",
        DocumentProcessingStatus.RequiresOcr => "Requiere OCR",
        DocumentProcessingStatus.Corrupt => "PDF dañado",
        DocumentProcessingStatus.TooLarge => "Supera el límite",
        DocumentProcessingStatus.DownloadFailed => "Error de lectura",
        _ => "No compatible"
    };

    public static string StatusCss(DocumentProcessingStatus s) => s switch
    {
        DocumentProcessingStatus.Processed => "status-procesado",
        DocumentProcessingStatus.NeedsReview or DocumentProcessingStatus.RequiresOcr => "status-pendiente",
        _ => "status-error"
    };

    public static string Match(MatchStatus s) => s switch
    {
        MatchStatus.Matched => "Vinculado",
        MatchStatus.PartialMatch => "Vínculo parcial",
        MatchStatus.Ambiguous => "Ambiguo",
        _ => "Sin vínculo"
    };

    public static string MatchCss(MatchStatus s) => s switch
    {
        MatchStatus.Matched => "status-procesado",
        MatchStatus.PartialMatch or MatchStatus.Ambiguous => "status-pendiente",
        _ => "status-neutral"
    };
}
