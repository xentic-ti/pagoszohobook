using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Spagoszohobook.Services.Configuration;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Services.Cobranzas;

public interface ICobroPdfSource
{
    Task<byte[]> DownloadAsync(CobranzaImportada row, CancellationToken ct);
}
public sealed class SharePointCobroPdfSource(IActiveFolderProvider activeFolder, ISharePointFileContentService content) : ICobroPdfSource
{
    public async Task<byte[]> DownloadAsync(CobranzaImportada row, CancellationToken ct)
    {
        var active = await activeFolder.GetVerifiedActiveAsync(ct);
        if (!active.CanUse || active.Folder?.DriveId != row.VoucherDriveId || string.IsNullOrEmpty(row.VoucherItemId))
            throw new InvalidOperationException("Activa la biblioteca de SharePoint que contiene el comprobante antes de continuar.");
        var result = await content.DownloadAsync(row.VoucherDriveId!, row.VoucherItemId, ct);
        if (!result.IsSuccess || result.Value is null)
            throw new InvalidOperationException("No se pudo leer el PDF de SharePoint: " + result.Message);
        return result.Value;
    }
}

public sealed class CobroRegistrationService(ICobroJournal journal, IZohoCobroValidator validator,
    IZohoCobroApi api, ICobroPdfSource pdfSource)
{
    public static string Key(CobroIntent intent) => Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
    {
        intent.OrganizationId, intent.BankId, intent.Row.Moneda.ToUpperInvariant(), intent.Row.Fecha?.ToString("yyyy-MM-dd"),
        new string(intent.Row.Operacion.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray())
    })));
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static string AttachmentName(CobroIntent intent, string key) =>
        Path.GetFileNameWithoutExtension(intent.Row.VoucherArchivo ?? "comprobante")[..Math.Min(120, Path.GetFileNameWithoutExtension(intent.Row.VoucherArchivo ?? "comprobante").Length)]
        + "_" + key[..12] + ".pdf";

    public async Task<byte[]> ReadPdfAsync(CobranzaImportada row, CancellationToken ct)
    {
        var bytes = await pdfSource.DownloadAsync(row, ct);
        if (bytes.Length > 5 * 1024 * 1024 || bytes.Length < 5 || !bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
            throw new InvalidOperationException("El comprobante debe ser un PDF válido de hasta 5 MB.");
        return bytes;
    }

    public async Task<CobroEntry> RegisterAsync(CobroIntent intent, string user, ZohoBooksToken token, CancellationToken ct)
    {
        if (token.UserKey != user || !intent.Row.EsValida || intent.Row.Fecha is null || intent.Row.Importe <= 0
            || string.IsNullOrWhiteSpace(intent.Row.Operacion) || string.IsNullOrWhiteSpace(intent.Row.VoucherItemId)
            || intent.PaymentMode is not ("banktransfer" or "bankremittance" or "check" or "cash" or "others"))
            throw new InvalidOperationException("La instrucción de pago no es válida.");
        var key = Key(intent);
        await using var lease = await journal.LockAsync(key, ct);
        var entry = await lease.ReadAsync(ct);
        if (entry is not null && (entry.User != user || !SameInstruction(entry.Intent, intent)))
            throw new InvalidOperationException("Esta operación bancaria ya tiene una instrucción guardada con otros datos. Revisa el historial para evitar duplicados.");
        entry ??= new(key, user, intent, "Preparado", null, null, "Pendiente de registro.", DateTimeOffset.UtcNow);
        if (entry.State == "Completo") return entry;
        // Una nueva confirmación puede actualizar el saldo consultado antes de un intento no enviado.
        if (entry.State == "Preparado" && entry.PaymentId is null) entry = entry with { Intent = intent };
        else intent = entry.Intent;
        await lease.SaveAsync(entry, ct);

        async Task<CobroEntry> Save(string state, string message, string? paymentId = null, string? hash = null, long? size = null)
        {
            entry = entry with { State = state, Message = message, PaymentId = paymentId ?? entry.PaymentId,
                PdfHash = hash ?? entry.PdfHash, PdfSize = size ?? entry.PdfSize, UpdatedAt = DateTimeOffset.UtcNow };
            // Una desconexión del navegador no debe impedir guardar el resultado de Zoho.
            await lease.SaveAsync(entry, CancellationToken.None);
            return entry;
        }

        try
        {
            if (entry.PaymentId is null && entry.State is "Creando" or "Revision")
            {
                var recovered = await api.RecoverAsync(token, intent, key, ct);
                if (recovered is null)
                    return await Save("Revision", "El intento anterior no tiene un resultado confirmado. Comprueba Zoho; no se enviará otro pago automáticamente.");
                await Save("PagoCreado", "Pago localizado en Zoho; continúa el adjunto.", recovered);
            }

            var pdf = await ReadPdfAsync(intent.Row, ct);
            var hash = Hash(pdf);
            if ((intent.ExpectedPdfHash is not null && intent.ExpectedPdfHash != hash)
                || (entry.PdfHash is not null && entry.PdfHash != hash))
                throw new InvalidOperationException("El PDF cambió desde la confirmación. Revisa el documento antes de continuar.");

            if (entry.PaymentId is null)
            {
                // Serializar también pagos diferentes que se aplican a una misma factura.
                await using var invoiceLock = await journal.LockAsync(Hash(Encoding.UTF8.GetBytes("Invoice:" + intent.OrganizationId + ":" + intent.InvoiceId)), ct);
                var fresh = (await validator.ValidateAsync(token, intent.OrganizationId, [intent.Row],
                    [new(intent.Row.Cuenta, intent.Row.Moneda, intent.BankId)], ct)).Single();
                if (!fresh.Ready || fresh.Invoice?.Id != intent.InvoiceId || fresh.Invoice.CustomerId != intent.CustomerId
                    || fresh.Invoice.ExchangeRate != intent.ExchangeRate
                    || (intent.InvoiceBalance is not null && fresh.Invoice.Balance != intent.InvoiceBalance))
                    throw new InvalidOperationException("La factura cambió o ya no está lista. " + fresh.Message + " Vuelve a validar antes de registrar.");
                await Save("Creando", "Solicitud de creación en curso.", hash: hash, size: pdf.Length);
                try
                {
                    var paymentId = await api.CreateAsync(token, intent, fresh.Invoice, key, ct);
                    await Save("PagoCreado", "Pago registrado; comprobante pendiente.", paymentId);
                }
                catch (ZohoRejectedException ex) { return await Save("Preparado", ex.Message); }
            }

            var fileName = AttachmentName(intent, key);
            var presence = await api.InspectAttachmentAsync(token, intent, entry.PaymentId!, fileName, ct);
            if (presence == AttachmentPresence.Matching)
                return await Save("Completo", "Pago registrado y comprobante adjunto verificado.");
            if (presence == AttachmentPresence.Other)
                return await Save("AdjuntoPendiente", "El pago tiene otro adjunto. Revisa Zoho antes de añadir el comprobante.");
            if (entry.State == "Adjuntando" && presence == AttachmentPresence.Unknown)
                return await Save("Adjuntando", "No se pudo confirmar el adjunto del intento anterior. Revisa el pago en Zoho antes de volver a subirlo.");
            await Save("Adjuntando", "Subiendo el comprobante al pago.");
            try
            {
                await api.AttachAsync(token, intent, entry.PaymentId!, pdf, fileName, ct);
                return await Save("Completo", "Pago registrado y comprobante adjunto.");
            }
            catch (ZohoRejectedException ex)
            {
                return await Save("AdjuntoPendiente", "El pago ya está registrado; Zoho rechazó el adjunto. " + ex.Message);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            var message = ex is OperationCanceledException ? "La operación agotó el tiempo o se interrumpió; revisa su estado antes de reintentar." : ex.Message;
            var state = entry.State == "Creando" ? "Revision" : entry.State == "Adjuntando" ? "Adjuntando"
                : entry.PaymentId is not null ? "AdjuntoPendiente" : entry.State;
            return await Save(state, message);
        }
    }

    private static bool SameInstruction(CobroIntent a, CobroIntent b) =>
        a.OrganizationId == b.OrganizationId && a.InvoiceId == b.InvoiceId && a.CustomerId == b.CustomerId
        && a.BankId == b.BankId && a.PaymentMode == b.PaymentMode && a.ExchangeRate == b.ExchangeRate
        && a.IssuerRuc == b.IssuerRuc && a.InvoiceTotal == b.InvoiceTotal
        && a.Row.Importe == b.Row.Importe && a.Row.Moneda == b.Row.Moneda && a.Row.Fecha == b.Row.Fecha
        && a.Row.Operacion == b.Row.Operacion && a.Row.VoucherDriveId == b.Row.VoucherDriveId && a.Row.VoucherItemId == b.Row.VoucherItemId;
}
