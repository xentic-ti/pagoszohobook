using System.Text.RegularExpressions;
using Spagoszohobook.Models.Documents;
using static Spagoszohobook.Services.Documents.TextParsing;

namespace Spagoszohobook.Services.Documents;

public interface IInvoiceExtractor { ExtractionOutcome<InvoiceData> Extract(string text); }
public interface IDetractionExtractor { ExtractionOutcome<DetractionData> Extract(string text); }
public interface IBankPaymentExtractor { ExtractionOutcome<BankPaymentData> Extract(string text); }

internal static class Rx
{
    public const RegexOptions O = RegexOptions.CultureInvariant | RegexOptions.Multiline;
    public const string Id = @"([FBE][A-Z0-9]{3}\s*-\s*\d{1,12})";
    public static readonly Regex Ruc = new(@"(?<!\d)(\d{11})(?!\d)", RegexOptions.CultureInvariant);
    public static readonly Regex Company = new(
        @"([A-Z0-9Ñ][A-Z0-9Ñ&.,'\- ]{2,70}?)\s+(S\.?\s?A\.?\s?C\.?|S\.?\s?R\.?\s?L\.?|E\.?\s?I\.?\s?R\.?\s?L\.?|S\.?\s?A\.?)(?![A-Z0-9])",
        RegexOptions.CultureInvariant);
    public static readonly Regex LeadingLabel = new(
        @"^(?:CLIENTE|SENOR(?:\(ES\)|ES)?|RAZON\s+SOCIAL|ADQUIRIENTE|EMISOR|PROVEEDOR|DENOMINACION|NOMBRE)\s*[:\-]?\s*",
        RegexOptions.CultureInvariant);

    public static string? CompanyIn(string line)
    {
        var m = Company.Match(line);
        if (!m.Success) return null;
        var name = LeadingLabel.Replace(m.Value.Trim(), "").Trim(' ', ',', '-', ':');
        return name.Length == 0 ? null : name;
    }
}

public sealed class RegexInvoiceExtractor : IInvoiceExtractor
{
    public ExtractionOutcome<InvoiceData> Extract(string rawText)
    {
        var text = Fold(rawText ?? "");
        var lines = Lines(text);
        var warnings = new List<string>();

        // --- Identificador
        var rawId = Group(text, Rx.Id)?.Replace(" ", "");
        var normalizedId = InvoiceIdNormalizer.Normalize(rawId);

        // --- Emisor / receptor
        var rucs = Rx.Ruc.Matches(text).Select(m => m.Value).Distinct().ToList();
        var issuerRuc = Group(text, @"R\.?U\.?C\.?\s*(?:N[º°.]?)?\s*[:\-]?\s*(\d{11})") ?? rucs.FirstOrDefault();

        string? issuerName = null, receiverName = null, receiverRuc = null;
        for (var i = 0; i < lines.Length && issuerName is null; i++)
        {
            if (Regex.IsMatch(lines[i], @"^(?:CLIENTE|SENOR|ADQUIRIENTE)")) break;
            issuerName = Rx.CompanyIn(lines[i]);
        }

        var receiverIdx = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^(?:CLIENTE|SENOR(?:\(ES\)|ES)?|ADQUIRIENTE)(?![A-Z])"));
        if (receiverIdx >= 0)
        {
            var window = string.Join("\n", lines.Skip(receiverIdx).Take(3));
            receiverName = Rx.CompanyIn(lines[receiverIdx]) ?? Rx.CompanyIn(window);
            receiverRuc = Rx.Ruc.Matches(window).Select(m => m.Value).FirstOrDefault(r => r != issuerRuc);
        }
        receiverRuc ??= rucs.FirstOrDefault(r => r != issuerRuc);
        if (receiverName is null)
        {
            receiverName = Regex.Matches(text, Rx.Company.ToString()).Select(m => Rx.CompanyIn(m.Value))
                .FirstOrDefault(n => n is not null && n != issuerName);
        }

        // --- Fechas
        var issueDate = ParseDate(Group(text, @"FECHA\s+(?:DE\s+)?EMISION\s*[:\-]?\s*" + DatePattern));
        var dueDate = ExtractorHelpers.DueDate(text, issueDate);

        // --- Importes
        var total = ParseAmount(Group(text, @"IMPORTE\s+TOTAL[^\d\n]{0,30}" + AmountPattern)
            ?? Group(text, @"TOTAL\s+A\s+PAGAR[^\d\n]{0,30}" + AmountPattern)
            ?? Group(text, @"TOTAL\s+VENTA[^\d\n]{0,30}" + AmountPattern)
            ?? Regex.Matches(text, @"(?<!SUB)\bTOTAL\b(?!\s+(?:VALOR|DESCUENTO|IGV))[^\d\n]{0,30}" + AmountPattern, Rx.O)
                .Select(m => m.Groups[1].Value).LastOrDefault());
        var subtotal = ParseAmount(Group(text, @"(?:OP\.?\s*GRAVADAS?|OPERACION\s+GRAVADA|TOTAL\s+VALOR\s+DE\s+VENTA|SUB\s*TOTAL|BASE\s+IMPONIBLE|VALOR\s+DE\s+VENTA|GRAVADA)[^\d\n]{0,30}" + AmountPattern));
        var igv = ParseAmount(Group(text, @"\bIGV\b\s*(?:\(?\s*\d{1,2}(?:\.\d+)?\s*%\s*\)?)?[^\d\n]{0,30}" + AmountPattern));

        // --- Moneda: etiqueta explícita; si no, el símbolo junto al total. Nunca se asume.
        var currency = CurrencyFrom(Group(text, @"MONEDA\s*[:\-]?\s*(DOLARES?(?:\s+AMERICANOS?)?|NUEVOS?\s+SOLES|SOLES|USD|PEN|US\$)"));
        currency ??= CurrencyFrom(Group(text, @"(?:IMPORTE\s+TOTAL|TOTAL\s+A\s+PAGAR)\s*[:\-]?\s*(US\$|USD|S/\.?)"));
        if (currency is null) warnings.Add("No se pudo determinar la moneda del comprobante.");

        // --- Detracción indicada (porcentaje y monto en soles en la misma línea o la siguiente)
        decimal? detPercent = null, detAmount = null;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!Regex.IsMatch(lines[i], @"DETRACCION")) continue;
            var window = lines[i] + " " + (i + 1 < lines.Length ? lines[i + 1] : "");
            var pct = Group(window, @"(\d{1,2}(?:\.\d+)?)\s*%");
            var amt = Group(window, @"S/\.?\s*" + AmountPattern) ?? Group(window, @"MONTO[^\d]{0,30}" + AmountPattern);
            if (pct is null && amt is null) continue;
            detPercent = ParseAmount(pct is not null && !pct.Contains('.') ? pct + ".00" : pct);
            detAmount = ParseAmount(amt);
            break;
        }

        // --- Forma de pago
        var paymentTerms = ExtractorHelpers.PaymentTerms(text, lines);

        // --- Conceptos
        var concepts = new List<string>();
        var start = Array.FindIndex(lines, l => Regex.IsMatch(l, @"\bDESCRIPCION\b"));
        if (start < 0) start = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^(?:CONCEPTO|DETALLE)\b"));
        if (start >= 0)
        {
            foreach (var l in lines.Skip(start + 1))
            {
                if (l.Length == 0) continue;
                if (Regex.IsMatch(l, @"^(?:SON\b|OP\.?\s*GRAVADA|SUB\s*TOTAL|TOTAL|IGV|IMPORTE\s+TOTAL|VALOR\s+DE\s+VENTA|OBSERV|FORMA\s+DE\s+PAGO)")) break;
                concepts.Add(l);
                if (concepts.Count >= 30) break;
            }
        }

        var items = ExtractorHelpers.ParseItems(concepts);
        if (concepts.Count > 0 && items.Count == 0)
            warnings.Add("No se pudieron separar los componentes del concepto (cantidad, unidad, precio, importe).");
        else if (items.Any(i => i.Amount is null))
            warnings.Add("Algún concepto no muestra importe separable; se conserva solo la descripción.");

        // --- Órdenes de compra y observaciones
        var orders = Regex.Matches(text, @"(?:ORDEN\s+DE\s+COMPRA|\bO\.?/?C\.?)\s*(?:N[º°.]*)?\s*[:#\-]?\s*([A-Z0-9][A-Z0-9\-/]{2,})", Rx.O)
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var observations = Group(text, @"OBSERVACION(?:ES)?\s*[:\-]?\s*(.+)$");

        var docTypeName = Regex.IsMatch(text, @"FACTURA\s+ELECTRONICA") ? "Factura electrónica"
            : normalizedId?.StartsWith('F') == true ? "Factura"
            : normalizedId?.StartsWith('B') == true ? "Boleta" : null;

        // --- Advertencias
        if (rawId is null) warnings.Add("No se identificó la serie y número del comprobante.");
        if (issuerRuc is null) warnings.Add("No se identificó el RUC del emisor.");
        if (receiverRuc is null) warnings.Add("No se identificó el RUC del receptor.");
        if (issueDate is null) warnings.Add("No se identificó la fecha de emisión.");
        if (total is null) warnings.Add("No se identificó el importe total.");
        if (subtotal is not null && igv is not null && total is not null && Math.Abs(subtotal.Value + igv.Value - total.Value) > 0.02m)
            warnings.Add($"Base imponible ({subtotal:0.00}) + IGV ({igv:0.00}) no coincide con el total ({total:0.00}).");

        return new(new InvoiceData(issuerRuc, issuerName, receiverRuc, receiverName, docTypeName, rawId, normalizedId,
            issueDate, dueDate, currency, subtotal, igv, total, detPercent, detAmount, paymentTerms,
            concepts, orders, observations, items), warnings);
    }
}

public sealed class RegexDetractionExtractor : IDetractionExtractor
{
    public ExtractionOutcome<DetractionData> Extract(string rawText)
    {
        var text = Fold(rawText ?? "");
        var warnings = new List<string>();

        var receipt = Group(text, @"(?:NUMERO\s+DE\s+CONSTANCIA|CONSTANCIA\s+(?:N|NRO)[º°.]?|N[º°]\s*(?:DE\s+)?CONSTANCIA)\s*[:\-]?\s*(\d{6,12})");
        var supplierRuc = Group(text, @"(?:PROVEEDOR|VENDEDOR|PRESTADOR|TRANSPORTISTA)[^\d]{0,80}?(\d{11})(?!\d)");
        var acquirerRuc = Group(text, @"(?:ADQUIRIENTE|CLIENTE|USUARIO\s+DEL\s+SERVICIO)[^\d]{0,80}?(\d{11})(?!\d)");
        var opType = Group(text, @"TIPO\s+DE\s+OPERACION\s*[:\-]?\s*(.+)$");
        var goodType = Group(text, @"TIPO\s+DE\s+BIEN(?:\s+O\s+SERVICIO)?\s*[:\-]?\s*(\d{3})");
        var rawInvoice = Group(text, @"(?:COMPROBANTE|FACTURA)[^\n]{0,60}?" + Rx.Id)?.Replace(" ", "")
            ?? Group(text, Rx.Id)?.Replace(" ", "");
        var period = Group(text, @"PERIODO\s+TRIBUTARIO\s*[:\-]?\s*(\d{6})");

        var amountMatch = Regex.Match(text, @"(?:MONTO\s+(?:DEL?\s+)?DEPOSITO|IMPORTE\s+DEPOSITADO)\s*[:\-]?\s*(S/\.?|SOLES)?\s*" + AmountPattern, Rx.O);
        var amount = amountMatch.Success ? ParseAmount(amountMatch.Groups[2].Value) : null;
        // Solo se asigna moneda si el documento la muestra junto al monto.
        var currency = amountMatch.Success && amountMatch.Groups[1].Success ? "PEN" : null;

        var (paymentDate, paymentDateTime) = ExtractorHelpers.PaymentDateTime(text);
        var operationNumber = Group(text, @"(?:NUMERO\s+DE\s+OPERACION|N[º°]\s*(?:DE\s+)?OPERACION)\s*[:\-]?\s*(\d{6,})");
        var account = Group(text, @"CUENTA[^\d\n]{0,40}(\d[\d\-]{7,})");

        if (receipt is null) warnings.Add("No se identificó el número de constancia.");
        if (rawInvoice is null) warnings.Add("No se identificó el comprobante relacionado.");
        if (amount is null) warnings.Add("No se identificó el monto del depósito.");
        else if (currency is null) warnings.Add("El monto del depósito no muestra moneda; se deja sin asignar.");
        if (paymentDate is null) warnings.Add("No se identificó la fecha de pago.");
        else if (paymentDateTime is null) warnings.Add("La fecha de pago no incluye hora identificable.");
        if (supplierRuc is null) warnings.Add("No se identificó el RUC del proveedor.");
        if (acquirerRuc is null) warnings.Add("No se identificó el RUC del adquiriente.");

        return new(new DetractionData(receipt, supplierRuc, acquirerRuc, opType, goodType, rawInvoice,
            InvoiceIdNormalizer.Normalize(rawInvoice), period, amount, currency, paymentDate, operationNumber, account, paymentDateTime), warnings);
    }
}

public sealed class RegexBankPaymentExtractor : IBankPaymentExtractor
{
    public ExtractionOutcome<BankPaymentData> Extract(string rawText)
    {
        var text = Fold(rawText ?? "");
        var lines = Lines(text);
        var warnings = new List<string>();

        var bank = Regex.IsMatch(text, @"TELECREDITO|\bBCP\b|BANCO\s+DE\s+CREDITO") ? "BCP"
            : Regex.IsMatch(text, @"\bBBVA\b") ? "BBVA"
            : Regex.IsMatch(text, @"INTERBANK") ? "Interbank"
            : Regex.IsMatch(text, @"SCOTIABANK") ? "Scotiabank" : null;

        var payer = Group(text, @"ORDENANTE\s*[:\-]?\s*(.+)$");
        var beneficiary = ExtractorHelpers.CleanParty(
            ExtractorHelpers.LabelValue(lines, @"(?:NOMBRE\s+DEL\s+)?BENEFICIARIO"));
        var opDate = ParseDate(Group(text, @"FECHA\s+(?:DE\s+)?(?:OPERACION|PROCESO|PAGO)\s*[:\-]?\s*" + DatePattern))
            ?? ParseDate(Group(text, DatePattern));

        var currency = CurrencyFrom(Group(text, @"MONEDA\s*[:\-]?\s*(DOLARES?(?:\s+AMERICANOS?)?|SOLES|USD|PEN|US\$)"));

        // Solo si el número de operación existe y contiene dígitos; si no, se deja sin identificar.
        var opId = Group(text, @"(?:NUMERO\s+DE\s+OPERACION|N[º°]\s*(?:DE\s+)?OPERACION|CODIGO\s+DE\s+OPERACION)[ \t]*[:\-]?[ \t]*((?=[0-9A-Z]*\d)[0-9A-Z]{6,})");

        // Aplicaciones: cada línea con una referencia de factura y un importe (en la misma línea o la siguiente).
        var applications = new List<PaymentApplication>();
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var (raw, normalized) in InvoiceIdNormalizer.FindAll(lines[i]))
            {
                var amounts = Regex.Matches(lines[i], AmountPattern).Select(m => m.Groups[1].Value).ToList();
                if (amounts.Count == 0 && i + 1 < lines.Length && InvoiceIdNormalizer.FindAll(lines[i + 1]).Count() == 0)
                    amounts = Regex.Matches(lines[i + 1], AmountPattern).Select(m => m.Groups[1].Value).ToList();
                var amount = amounts.Count > 0 ? ParseAmount(amounts[^1]) : null;
                if (amount is null) warnings.Add($"La referencia {normalized} no tiene un monto identificable.");
                applications.Add(new PaymentApplication(raw, normalized, amount, currency));
            }
        }

        // Beneficiario sin etiqueta: empresa que aparece en la tabla de aplicaciones y no es el ordenante.
        if (beneficiary is null)
        {
            beneficiary = lines.Where(l => InvoiceIdNormalizer.FindAll(l).Any()).Select(l => Rx.CompanyIn(l))
                .FirstOrDefault(n => n is not null && !TextParsing.SameName(n, payer));
            if (beneficiary is not null) warnings.Add("Beneficiario inferido de la tabla de aplicaciones (sin etiqueta explícita).");
        }

        decimal? appSum = applications.Count > 0 && applications.All(a => a.Amount is not null)
            ? applications.Sum(a => a.Amount!.Value) : null;
        var (total, totalCurrency, inferred) = ExtractorHelpers.BankTotal(text, appSum);
        currency ??= totalCurrency;
        if (inferred) warnings.Add("El monto total no tiene etiqueta reconocible; se tomó el importe del documento que coincide con la suma de las aplicaciones.");
        if (currency is null) warnings.Add("No se pudo determinar la moneda de la operación.");
        if (currency is not null)
            for (var k = 0; k < applications.Count; k++)
                applications[k] = applications[k] with { Currency = applications[k].Currency ?? currency };

        if (payer is null) warnings.Add("No se identificó el ordenante.");
        if (beneficiary is null) warnings.Add("No se identificó el beneficiario.");
        if (opDate is null) warnings.Add("No se identificó la fecha de operación.");
        if (total is null) warnings.Add("No se identificó el monto total abonado.");
        if (applications.Count == 0) warnings.Add("No se identificaron referencias de facturas.");
        else if (total is not null && appSum is null)
            warnings.Add("No se puede verificar la suma de aplicaciones: alguna aplicación no tiene monto.");
        else if (total is not null && appSum != total.Value)
            warnings.Add($"La suma de aplicaciones ({applications.Sum(a => a.Amount!.Value):0.00}) no coincide con el monto total ({total:0.00}).");

        return new(new BankPaymentData(bank, payer, beneficiary, opDate, currency, total, opId, applications), warnings);
    }
}
