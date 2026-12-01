using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spagoszohobook.Services.Cobranzas;

public sealed record ZohoBank(string Id, string Name, string Currency, string? Number = null, string? Institution = null);
public sealed record BankMapping(string Account, string Currency, string BankId);
public sealed record ZohoInvoice(string Id, string Number, string CustomerId, string Customer, string Currency, decimal Balance, string Status, decimal ExchangeRate = 1,
    decimal? Total = null, DateOnly? IssueDate = null);
public sealed record ZohoPayment(string Id, string Reference, string Date, decimal Amount);
public sealed record CobranzaValidation(int Row, string Status, string Message, ZohoInvoice? Invoice = null,
    string? BankId = null, string? BankName = null, string? PaymentId = null)
{
    public bool Ready => Status == "listo";
    public string Label => Status switch
    {
        "listo" => "Listo para registrar", "no_encontrada" => "Factura no encontrada",
        "registrado" => "Ya registrado", "sin_saldo" => "Factura sin saldo",
        _ => "Por revisar"
    };
}
public sealed record ZohoValidationBatch(Guid ImportId, string OrganizationId, string OrganizationName,
    DateTimeOffset CheckedAt, IReadOnlyList<BankMapping> Mappings, IReadOnlyList<CobranzaValidation> Rows);

/// <summary>Solo GET a Zoho Books: consulta y valida, sin registrar pagos.</summary>
public interface IZohoCobroValidator
{
    Task<IReadOnlyList<CobranzaValidation>> ValidateAsync(ZohoBooksToken token, string org,
        IReadOnlyList<CobranzaImportada> rows, IReadOnlyList<BankMapping> mappings, CancellationToken ct);
}
public sealed class ZohoCobranzasService(HttpClient http) : IZohoCobroValidator
{
    public async Task<IReadOnlyList<ZohoBank>> BanksAsync(ZohoBooksToken token, string org, CancellationToken ct)
    {
        var items = await ListAsync(token, org, "bankaccounts", "bankaccounts", "", ct);
        return items.Where(x => S(x, "is_active") != "False" && S(x, "is_active") != "false"
                && S(x, "account_type") is "bank" or "cash")
            .Select(x => new ZohoBank(S(x, "account_id"), S(x, "account_name"), S(x, "currency_code"), S(x, "account_number"), S(x, "bank_name")))
            .Where(x => x.Id.Length > 0 && x.Currency.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<CobranzaValidation>> ValidateAsync(ZohoBooksToken token, string org,
        IReadOnlyList<CobranzaImportada> rows, IReadOnlyList<BankMapping> mappings, CancellationToken ct)
    {
        var banks = await BanksAsync(token, org, ct);
        var invoices = new Dictionary<string, ZohoInvoice?>(StringComparer.OrdinalIgnoreCase);
        var payments = new Dictionary<string, IReadOnlyList<ZohoPayment>>();
        var result = new List<CobranzaValidation>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!row.EsValida || row.VoucherArchivo is null || row.Fecha is null || row.Importe <= 0
                || string.IsNullOrWhiteSpace(row.Operacion))
            {
                result.Add(new(row.Fila, "revisar", row.Observacion.Length > 0 ? row.Observacion : "Revisa fecha, importe, operación y comprobante."));
                continue;
            }
            if (!Regex.IsMatch(row.Documento.Trim(), @"^[A-Za-z0-9]+-[A-Za-z0-9]+$"))
            {
                result.Add(new(row.Fila, "revisar", "Se requiere una única factura por fila; revisa y distribuye los documentos múltiples."));
                continue;
            }
            var number = row.Documento.Trim();
            if (!invoices.TryGetValue(number, out var invoice))
            {
                var found = await ListAsync(token, org, "invoices", "invoices", "&invoice_number=" + Uri.EscapeDataString(number), ct);
                var exact = found.Where(x => S(x, "invoice_number").Equals(number, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (exact.Length > 1)
                {
                    result.Add(new(row.Fila, "revisar", "Zoho devolvió varias facturas con ese número."));
                    continue;
                }
                invoice = null;
                if (exact.Length == 1)
                {
                    var detail = await GetAsync(token, org, "invoices/" + Uri.EscapeDataString(S(exact[0], "invoice_id")), "", ct);
                    var x = detail.GetProperty("invoice");
                    invoice = new(S(x, "invoice_id"), S(x, "invoice_number"), S(x, "customer_id"), S(x, "customer_name"),
                        S(x, "currency_code"), D(x, "balance"), S(x, "status"),
                        x.TryGetProperty("exchange_rate", out var rate) ? rate.GetDecimal() : 1,
                        x.TryGetProperty("total", out var total) ? total.GetDecimal() : null,
                        DateOnly.TryParseExact(S(x, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var issueDate) ? issueDate : null);
                }
                invoices[number] = invoice;
            }
            var bankId = mappings.SingleOrDefault(x => x.Account == row.Cuenta && x.Currency == row.Moneda)?.BankId;
            var bank = banks.SingleOrDefault(x => x.Id == bankId);
            IReadOnlyList<ZohoPayment> previous = [];
            if (invoice is not null)
            {
                if (!payments.TryGetValue(invoice.Id, out previous!))
                {
                    var list = await ListAsync(token, org, "invoices/" + Uri.EscapeDataString(invoice.Id) + "/payments", "payments", "", ct);
                    previous = list.Select(x => new ZohoPayment(S(x, "payment_id"), S(x, "reference_number"), S(x, "date"), D(x, "amount"))).ToArray();
                    payments[invoice.Id] = previous;
                }
            }
            result.Add(Evaluate(row, invoice, bank, previous));
        }
        // No dar por listas dos filas cuya suma exceda el saldo de la misma factura.
        var exceeded = result.Where(x => x.Ready).GroupBy(x => x.Invoice!.Id)
            .Where(g => g.Sum(v => rows.Single(r => r.Fila == v.Row).Importe) > g.First().Invoice!.Balance)
            .Select(g => g.Key).ToHashSet();
        var duplicated = rows.GroupBy(x => (x.Cuenta, x.Moneda, x.Fecha, x.Operacion))
            .Where(g => g.Count() > 1).SelectMany(g => g.Select(x => x.Fila)).ToHashSet();
        return result.Select(x => x.Ready && duplicated.Contains(x.Row)
            ? x with { Status = "revisar", Message = "Operación bancaria repetida en el Excel; revisa la distribución antes de registrar." }
            : x.Ready && exceeded.Contains(x.Invoice!.Id)
                ? x with { Status = "revisar", Message = "La suma de las cobranzas de esta factura supera su saldo pendiente." } : x).ToArray();
    }

    public static CobranzaValidation Evaluate(CobranzaImportada row, ZohoInvoice? invoice, ZohoBank? bank,
        IReadOnlyList<ZohoPayment> payments)
    {
        CobranzaValidation R(string status, string message, string? paymentId = null) =>
            new(row.Fila, status, message, invoice, bank?.Id, bank?.Name, paymentId);
        if (invoice is null) return R("no_encontrada", "No se encontró el número exacto en la organización seleccionada.");
        if (!invoice.Number.Equals(row.Documento.Trim(), StringComparison.OrdinalIgnoreCase)
            || invoice.Id.Length == 0 || invoice.CustomerId.Length == 0)
            return R("revisar", "La factura de Zoho no contiene identificadores válidos o el número no coincide.");
        if (Normalize(invoice.Customer) != Normalize(row.Cliente)) return R("revisar", "El cliente de Zoho no coincide con el cliente del Excel.");
        if (!invoice.Currency.Equals(row.Moneda, StringComparison.OrdinalIgnoreCase)) return R("revisar", "La moneda de la factura no coincide con el Excel.");
        if (invoice.Status is "draft" or "void") return R("revisar", "La factura está en borrador o anulada.");
        var reference = Normalize(row.Operacion);
        var existing = payments.FirstOrDefault(p => reference.Length > 0 && Normalize(p.Reference) == reference);
        if (existing is not null)
            return existing.Amount == row.Importe && existing.Date == row.Fecha?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                ? R("registrado", "Ya existe un pago aplicado a esta factura con la misma referencia, fecha e importe.", existing.Id)
                : R("revisar", "Existe un pago con esa referencia, pero su fecha o importe difiere.", existing.Id);
        if (invoice.Balance <= 0) return R("sin_saldo", "La factura no tiene saldo pendiente; comprueba sus pagos y créditos.");
        if (row.Importe <= 0 || row.Importe > invoice.Balance) return R("revisar", "El importe debe ser positivo y no superar el saldo de la factura.");
        if (payments.Any(p => p.Amount == row.Importe && p.Date == row.Fecha?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            return R("revisar", "Hay un pago con igual fecha e importe y otra referencia; comprueba si corresponde a esta operación.");
        if (bank is null) return R("revisar", "Selecciona la cuenta de depósito correspondiente en Zoho.");
        if (!bank.Currency.Equals(row.Moneda, StringComparison.OrdinalIgnoreCase)) return R("revisar", "La moneda de la cuenta de depósito no coincide.");
        return R("listo", row.Importe < invoice.Balance ? "Validado como pago parcial." : "Validado para cubrir el saldo pendiente.");
    }

    private async Task<IReadOnlyList<JsonElement>> ListAsync(ZohoBooksToken token, string org, string path,
        string collection, string query, CancellationToken ct)
    {
        var result = new List<JsonElement>();
        for (var page = 1; page <= 100; page++)
        {
            var json = await GetAsync(token, org, path, query + $"&page={page}&per_page=200", ct);
            result.AddRange(json.GetProperty(collection).EnumerateArray().Select(x => x.Clone()));
            if (!json.TryGetProperty("page_context", out var context)
                || !context.TryGetProperty("has_more_page", out var more) || !more.GetBoolean()) return result;
        }
        throw new InvalidOperationException("La consulta de Zoho supera el límite de páginas; no se completó la validación.");
    }

    private async Task<JsonElement> GetAsync(ZohoBooksToken token, string org, string path, string query, CancellationToken ct)
    {
        if (org.Length == 0 || !org.All(char.IsAsciiDigit)) throw new InvalidOperationException("Organización de Zoho no válida.");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ZohoBooksOAuthService.ApiBase(token),
            "/books/v3/" + path + "?organization_id=" + Uri.EscapeDataString(org) + query));
        request.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", token.AccessToken);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Zoho respondió HTTP {(int)response.StatusCode}. Autoriza de nuevo la conexión con permisos de lectura de facturas y cuentas bancarias; si es 429, espera antes de reintentar.");
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (json.RootElement.GetProperty("code").GetInt32() != 0)
            throw new InvalidOperationException("Zoho rechazó la consulta. Revisa los permisos de la conexión y la organización.");
        return json.RootElement.Clone();
    }

    private static string S(JsonElement x, string key) => x.TryGetProperty(key, out var value) ? value.ToString() : "";
    private static decimal D(JsonElement x, string key) => x.GetProperty(key).GetDecimal();
    private static string Normalize(string text) => new(text.Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(c))
        .Select(char.ToUpperInvariant).ToArray());
}
