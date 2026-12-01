namespace Spagoszohobook.Services.Cobranzas;

public sealed record CobroIntent(string OrganizationId, string OrganizationName, CobranzaImportada Row,
    string InvoiceId, string CustomerId, string BankId, string BankName, string PaymentMode, decimal ExchangeRate = 1,
    string? ExpectedPdfHash = null, string? IssuerRuc = null, decimal? InvoiceTotal = null, DateOnly? InvoiceDate = null,
    string? BankNumber = null, string? BankInstitution = null, decimal? InvoiceBalance = null, string? Notes = null);
public sealed record CobroEntry(string Key, string User, CobroIntent Intent, string State, string? PaymentId,
    string? PdfHash, string Message, DateTimeOffset UpdatedAt, long? PdfSize = null);
public interface ICobroLease : IAsyncDisposable
{
    Task<CobroEntry?> ReadAsync(CancellationToken ct);
    Task SaveAsync(CobroEntry entry, CancellationToken ct);
}
public interface ICobroJournal
{
    Task<ICobroLease> LockAsync(string key, CancellationToken ct);
    Task<IReadOnlyList<CobroEntry>> ListAsync(string user, CancellationToken ct);
    Task<CobroIntent> PrepareAsync(CobroIntent intent, CancellationToken ct) => Task.FromResult(intent);
}

