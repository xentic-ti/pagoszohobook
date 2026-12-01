using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Spagoszohobook.Services.Cobranzas;

public enum AttachmentPresence { Missing, Matching, Unknown, Other }
public interface IZohoCobroApi
{
    Task<string> CreateAsync(ZohoBooksToken token, CobroIntent intent, ZohoInvoice invoice, string key, CancellationToken ct);
    Task<string?> RecoverAsync(ZohoBooksToken token, CobroIntent intent, string key, CancellationToken ct);
    Task<AttachmentPresence> InspectAttachmentAsync(ZohoBooksToken token, CobroIntent intent, string paymentId, string fileName, CancellationToken ct);
    Task AttachAsync(ZohoBooksToken token, CobroIntent intent, string paymentId, byte[] pdf, string fileName, CancellationToken ct);
}
public sealed class ZohoRejectedException(string message) : InvalidOperationException(message);

public sealed class ZohoCobroApi(HttpClient http) : IZohoCobroApi
{
    private static string Marker(string key) => "XENTIC:" + key;
    public static string PaymentNotes(CobroIntent intent, string key)
    {
        var notes = intent.Notes?.Trim() ?? $"Cobranza {intent.Row.Voucher}. {Marker(key)}";
        return notes.Contains(Marker(key), StringComparison.Ordinal) ? notes : $"{notes} {Marker(key)}".Trim();
    }
    private static string Date(CobroIntent intent) => intent.Row.Fecha!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async Task<string> CreateAsync(ZohoBooksToken token, CobroIntent intent, ZohoInvoice invoice, string key, CancellationToken ct)
    {
        using var request = Request(token, intent, HttpMethod.Post, "customerpayments");
        request.Content = JsonContent.Create(new
        {
            customer_id = invoice.CustomerId, payment_mode = intent.PaymentMode, amount = intent.Row.Importe,
            date = Date(intent), reference_number = intent.Row.Operacion, account_id = intent.BankId,
            exchange_rate = invoice.ExchangeRate,
            description = PaymentNotes(intent, key),
            invoices = new[] { new { invoice_id = invoice.Id, amount_applied = intent.Row.Importe } }
        });
        // Un POST de pago nunca se reintenta automáticamente.
        var json = await SendAsync(request, ct);
        var id = S(json.GetProperty("payment"), "payment_id");
        if (id.Length == 0) throw new InvalidOperationException("Zoho no confirmó el identificador del pago. Se requiere verificar el resultado antes de reintentar.");
        return id;
    }

    public async Task<string?> RecoverAsync(ZohoBooksToken token, CobroIntent intent, string key, CancellationToken ct)
    {
        using var request = Request(token, intent, HttpMethod.Get, $"invoices/{Uri.EscapeDataString(intent.InvoiceId)}/payments");
        var json = await SendAsync(request, ct);
        var candidates = json.GetProperty("payments").EnumerateArray()
            .Where(p => S(p, "reference_number") == intent.Row.Operacion && S(p, "date") == Date(intent)
                && p.GetProperty("amount").GetDecimal() == intent.Row.Importe).Select(p => S(p, "payment_id")).Distinct().ToArray();
        var matches = new List<string>();
        foreach (var id in candidates)
        {
            var payment = await PaymentAsync(token, intent, id, ct);
            if (S(payment, "description").Contains(Marker(key), StringComparison.Ordinal)
                && S(payment, "customer_id") == intent.CustomerId && S(payment, "account_id") == intent.BankId
                && payment.GetProperty("amount").GetDecimal() == intent.Row.Importe)
                matches.Add(id);
        }
        return matches.Count == 1 ? matches[0] : null;
    }

    public async Task<AttachmentPresence> InspectAttachmentAsync(ZohoBooksToken token, CobroIntent intent,
        string paymentId, string fileName, CancellationToken ct)
    {
        var payment = await PaymentAsync(token, intent, paymentId, ct);
        if (payment.TryGetProperty("documents", out var documents) && documents.ValueKind == JsonValueKind.Array)
        {
            if (documents.EnumerateArray().Any(d => S(d, "file_name") == fileName || S(d, "document_name") == fileName))
                return AttachmentPresence.Matching;
            return documents.GetArrayLength() == 0 ? AttachmentPresence.Missing : AttachmentPresence.Other;
        }
        if (S(payment, "attachment_name") is { Length: > 0 } name)
            return name == fileName ? AttachmentPresence.Matching : AttachmentPresence.Other;
        if (payment.TryGetProperty("has_attachment", out var has) && has.ValueKind == JsonValueKind.False)
            return AttachmentPresence.Missing;
        return AttachmentPresence.Unknown;
    }

    public async Task AttachAsync(ZohoBooksToken token, CobroIntent intent, string paymentId, byte[] pdf, string fileName, CancellationToken ct)
    {
        // Ruta aislada: el recurso de adjuntos de pagos no está incluido en el OpenAPI público de Zoho.
        // Un rechazo deja el pago creado y el adjunto pendiente; nunca se sustituye por un adjunto de factura.
        using var request = Request(token, intent, HttpMethod.Post, $"customerpayments/{Uri.EscapeDataString(paymentId)}/attachment");
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(pdf);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "attachment", fileName);
        request.Content = form;
        await SendAsync(request, ct);
    }

    private async Task<JsonElement> PaymentAsync(ZohoBooksToken token, CobroIntent intent, string id, CancellationToken ct)
    {
        using var request = Request(token, intent, HttpMethod.Get, "customerpayments/" + Uri.EscapeDataString(id));
        return (await SendAsync(request, ct)).GetProperty("payment");
    }
    private static HttpRequestMessage Request(ZohoBooksToken token, CobroIntent intent, HttpMethod method, string path)
    {
        if (intent.OrganizationId.Length == 0 || !intent.OrganizationId.All(char.IsAsciiDigit))
            throw new InvalidOperationException("Organización de Zoho no válida.");
        var request = new HttpRequestMessage(method, new Uri(ZohoBooksOAuthService.ApiBase(token),
            "/books/v3/" + path + "?organization_id=" + Uri.EscapeDataString(intent.OrganizationId)));
        request.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", token.AccessToken);
        return request;
    }
    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var message = $"Zoho respondió HTTP {(int)response.StatusCode}. Revisa la autorización y los permisos del módulo de pagos.";
            if ((int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.RequestTimeout)
                throw new ZohoRejectedException(message);
            throw new InvalidOperationException(message);
        }
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (json.RootElement.GetProperty("code").GetInt32() != 0)
            throw new ZohoRejectedException("Zoho rechazó la operación. Código: " + json.RootElement.GetProperty("code").ToString());
        return json.RootElement.Clone();
    }
    private static string S(JsonElement item, string key) => item.TryGetProperty(key, out var value) ? value.ToString() : "";
}
