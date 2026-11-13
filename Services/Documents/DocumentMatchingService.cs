using Spagoszohobook.Models.Documents;

namespace Spagoszohobook.Services.Documents;

public interface IDocumentMatchingService
{
    /// <summary>Calcula vínculos entre los documentos recibidos. No modifica los documentos ni persiste nada.</summary>
    IReadOnlyDictionary<Guid, DocumentMatchSummary> Match(IReadOnlyList<ProcessedDocument> documents);
}

/// <summary>
/// Reglas (en orden de exigencia):
///  1. Serie-número normalizados deben coincidir (FFF1-002791 == FFF1-2791). Sin esto no hay vínculo.
///  2. Si hay varias facturas candidatas con el mismo identificador → Ambiguous (salvo que RUC/nombre desambigüe).
///  3. RUC emisor/receptor contradictorios ⇒ Unmatched. Datos no verificables ⇒ PartialMatch.
///  4. Moneda distinta ⇒ Unmatched; nunca se convierten PEN/USD ni se inventan tipos de cambio.
///  5. Importes: igual al total o al neto de detracción ⇒ coherente; distinto ⇒ PartialMatch (posible pago parcial).
/// Un vínculo NO equivale a conciliación: aquí nunca se declara una factura conciliada.
/// </summary>
public sealed class DocumentMatchingService : IDocumentMatchingService
{
    private sealed record Candidate(ProcessedDocument Doc, InvoiceData Data);

    public IReadOnlyDictionary<Guid, DocumentMatchSummary> Match(IReadOnlyList<ProcessedDocument> documents)
    {
        var links = documents.ToDictionary(d => d.Id, _ => new List<DocumentLink>());
        var invoices = documents
            .Where(d => d.Data is InvoiceData { NormalizedId: not null })
            .Select(d => new Candidate(d, (InvoiceData)d.Data!))
            .ToList();

        foreach (var det in documents.Where(d => d.Data is DetractionData))
        {
            var data = (DetractionData)det.Data!;
            if (data.NormalizedInvoiceId is null)
            {
                links[det.Id].Add(new("Factura", null, null, data.RawInvoiceId ?? "—", MatchStatus.Unmatched,
                    "La constancia no indica un comprobante identificable.", data.Amount, data.Currency));
                continue;
            }

            var (status, reason, invoice) = MatchDetraction(data, invoices);
            links[det.Id].Add(new("Factura", invoice?.Doc.Id, invoice?.Doc.File.Name, data.NormalizedInvoiceId, status, reason, data.Amount, data.Currency));
            if (invoice is not null && status != MatchStatus.Unmatched)
                links[invoice.Doc.Id].Add(new("Detracción", det.Id, det.File.Name, data.NormalizedInvoiceId, status, reason, data.Amount, data.Currency));
        }

        foreach (var bank in documents.Where(d => d.Data is BankPaymentData))
        {
            var data = (BankPaymentData)bank.Data!;
            foreach (var app in data.Applications)
            {
                var (status, reason, invoice, note) = MatchApplication(data, app, invoices);
                links[bank.Id].Add(new("Factura", invoice?.Doc.Id, invoice?.Doc.File.Name, app.NormalizedReference, status, reason, app.Amount, app.Currency, note));
                if (invoice is not null && status != MatchStatus.Unmatched)
                    links[invoice.Doc.Id].Add(new("Pago bancario", bank.Id, bank.File.Name, app.NormalizedReference, status, reason, app.Amount, app.Currency, note));
            }
        }

        return documents
            .Where(d => d.Data is not null)
            .ToDictionary(d => d.Id, d => new DocumentMatchSummary(Summarize(links[d.Id]), links[d.Id]));
    }

    private static MatchStatus Summarize(IReadOnlyList<DocumentLink> links)
    {
        if (links.Count == 0 || links.All(l => l.Status == MatchStatus.Unmatched)) return MatchStatus.Unmatched;
        if (links.Any(l => l.Status == MatchStatus.Ambiguous)) return MatchStatus.Ambiguous;
        return links.All(l => l.Status == MatchStatus.Matched) ? MatchStatus.Matched : MatchStatus.PartialMatch;
    }

    private static (MatchStatus, string, Candidate?) MatchDetraction(DetractionData d, List<Candidate> invoices)
    {
        var candidates = invoices.Where(i => i.Data.NormalizedId == d.NormalizedInvoiceId).ToList();
        if (candidates.Count == 0)
            return (MatchStatus.Unmatched, $"No hay una factura {d.NormalizedInvoiceId} en la carpeta analizada.", null);

        if (candidates.Count > 1 && d.SupplierRuc is not null)
            candidates = candidates.Where(c => c.Data.IssuerRuc == d.SupplierRuc).ToList();
        if (candidates.Count != 1)
            return (MatchStatus.Ambiguous, $"Hay {Math.Max(candidates.Count, 2)} facturas candidatas con el identificador {d.NormalizedInvoiceId}.", null);

        var inv = candidates[0];
        var notes = new List<string>();
        var verified = 0;
        var downgrade = false;

        if (d.SupplierRuc is not null && inv.Data.IssuerRuc is not null)
        {
            if (d.SupplierRuc != inv.Data.IssuerRuc)
                return (MatchStatus.Unmatched, "El identificador coincide pero el RUC del proveedor difiere del emisor de la factura.", inv);
            verified++;
        }
        else { downgrade = true; notes.Add("RUC del proveedor no verificable."); }

        if (d.AcquirerRuc is not null && inv.Data.ReceiverRuc is not null)
        {
            if (d.AcquirerRuc != inv.Data.ReceiverRuc)
                return (MatchStatus.Unmatched, "El identificador coincide pero el RUC del adquiriente difiere del receptor de la factura.", inv);
            verified++;
        }
        else { downgrade = true; notes.Add("RUC del adquiriente no verificable."); }

        if (d.Amount is not null && inv.Data.DetractionAmount is not null)
        {
            if (d.Amount == inv.Data.DetractionAmount) { verified++; notes.Add("El monto coincide con la detracción indicada en la factura."); }
            else { downgrade = true; notes.Add($"El monto depositado ({d.Amount:0.00}) difiere de la detracción indicada en la factura ({inv.Data.DetractionAmount:0.00})."); }
        }
        else { downgrade = true; notes.Add("Monto de detracción no comparable."); }

        var prefix = $"Identificador {d.NormalizedInvoiceId} coincide; {verified} verificación(es) adicional(es). ";
        return (downgrade ? MatchStatus.PartialMatch : MatchStatus.Matched, prefix + string.Join(" ", notes), inv);
    }

    private static (MatchStatus, string, Candidate?, string?) MatchApplication(BankPaymentData b, PaymentApplication app, List<Candidate> invoices)
    {
        var candidates = invoices.Where(i => i.Data.NormalizedId == app.NormalizedReference).ToList();
        if (candidates.Count == 0)
            return (MatchStatus.Unmatched, $"No hay una factura {app.NormalizedReference} en la carpeta analizada.", null, null);

        if (candidates.Count > 1 && b.Beneficiary is not null)
            candidates = candidates.Where(c => TextParsing.SameName(c.Data.IssuerName, b.Beneficiary)).ToList();
        if (candidates.Count != 1)
            return (MatchStatus.Ambiguous, $"Hay {Math.Max(candidates.Count, 2)} facturas candidatas con el identificador {app.NormalizedReference}.", null, null);

        var inv = candidates[0];
        var notes = new List<string>();
        var downgrade = false;
        string? amountNote = null;

        // Moneda: PEN y USD nunca son equivalentes.
        if (app.Currency is not null && inv.Data.Currency is not null)
        {
            if (app.Currency != inv.Data.Currency)
                return (MatchStatus.Unmatched, $"Moneda distinta ({app.Currency} en el pago, {inv.Data.Currency} en la factura); no se realizan conversiones.", inv, null);
        }
        else { downgrade = true; notes.Add("Moneda no verificable."); }

        if (b.Beneficiary is not null && inv.Data.IssuerName is not null && !TextParsing.SameName(b.Beneficiary, inv.Data.IssuerName))
        { downgrade = true; notes.Add("El beneficiario no coincide con el emisor de la factura."); }
        if (b.Payer is not null && inv.Data.ReceiverName is not null && !TextParsing.SameName(b.Payer, inv.Data.ReceiverName))
        { downgrade = true; notes.Add("El ordenante no coincide con el receptor de la factura."); }

        if (app.Amount is null || inv.Data.Total is null)
        {
            downgrade = true; notes.Add("Importe no comparable.");
        }
        else if (app.Amount == inv.Data.Total)
        {
            notes.Add("El monto aplicado coincide con el total de la factura.");
            amountNote = "Importe igual al total de la factura (la referencia es la evidencia principal).";
        }
        else if (inv.Data.DetractionPercent is not null
                 && app.Amount == inv.Data.Total - Math.Round(inv.Data.Total.Value * inv.Data.DetractionPercent.Value / 100m, 2, MidpointRounding.AwayFromZero))
        {
            notes.Add("El vínculo se basa en la referencia del comprobante; el importe es compatible con el total menos la detracción (coincidencia porcentual, no es conciliación).");
            amountNote = $"Importe compatible con el total menos una detracción del {inv.Data.DetractionPercent:0.##} % (cálculo en la misma moneda). Es una coincidencia porcentual: no demuestra la detracción pagada ni concilia la factura.";
        }
        else if (app.Amount < inv.Data.Total)
        {
            downgrade = true; notes.Add($"Monto aplicado ({app.Amount:0.00}) menor al total ({inv.Data.Total:0.00}): posible pago parcial.");
            amountNote = "Importe menor al total: posible pago parcial o retención no documentada.";
        }
        else
        {
            downgrade = true; notes.Add($"Monto aplicado ({app.Amount:0.00}) mayor al total de la factura ({inv.Data.Total:0.00}).");
        }

        return (downgrade ? MatchStatus.PartialMatch : MatchStatus.Matched,
            $"Identificador {app.NormalizedReference} coincide. " + string.Join(" ", notes), inv, amountNote);
    }
}
