using System.Globalization;
using System.Text.RegularExpressions;
using Spagoszohobook.Models.Documents;
using static Spagoszohobook.Services.Documents.TextParsing;

namespace Spagoszohobook.Services.Documents;

/// <summary>Reglas de extracción tolerantes al diseño (etiqueta y valor en la misma línea, en líneas distintas o en bloques).</summary>
internal static class ExtractorHelpers
{
    private const string Num = @"\d{1,3}(?:,\d{3})*\.\d{2,6}|\d+\.\d{2,6}";
    private const string Unit = @"(?:UNIDADES|UNIDAD|UNID|UND|NIU|ZZ|SERVICIOS?|SERV|HORAS?|HRS?|MESES|MES|GLB|GLOBAL|LICENCIAS?|LIC|DIAS?|KGS?|LTS?|M2|M3|MTS?|CAJAS?|PAQUETES?|PZA|PIEZAS?)";
    private static readonly Regex TrailingNumber = new(@"\s+(" + Num + @")\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex HeaderWords = new(
        @"^(?:ITEM|COD(?:IGO)?\.?|CANT(?:IDAD)?\.?|UNIDAD|UND\.?|UNID\.?|MEDIDA|DESCRIPCION|CONCEPTO|DETALLE|VALOR|UNITARIO|PRECIO|UNIT\.?|IMPORTE|V/U|P/U|DE|DEL|TOTAL|VENTA|DSCTO\.?|DESCUENTO|IGV|[\s/.\-])+$",
        RegexOptions.CultureInvariant);
    private static readonly string[] DateFormats = ["dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy H:mm:ss", "dd/MM/yyyy HH:mm", "dd/MM/yyyy H:mm"];

    // ------------------------------------------------------------ Vencimiento
    /// <summary>
    /// Primera fecha posterior a la etiqueta VENCIMIENTO que no sea la de emisión. Cubre "Fecha de Vencimiento: 02/06/2026",
    /// valor en la línea siguiente, bloque de etiquetas seguido de bloque de valores y tablas de cuotas.
    /// </summary>
    public static DateOnly? DueDate(string text, DateOnly? issueDate)
    {
        foreach (Match label in Regex.Matches(text, @"VENC(?:IMIENTO|\.)?", RegexOptions.CultureInvariant))
        {
            var tail = text.Substring(label.Index + label.Length, Math.Min(250, text.Length - label.Index - label.Length));
            foreach (Match d in Regex.Matches(tail, DatePattern))
            {
                var date = ParseDate(d.Groups[1].Value);
                if (date is not null && date != issueDate) return date;
            }
        }
        return null;
    }

    // ------------------------------------------------------------ Forma de pago
    public static string? PaymentTerms(string text, string[] lines)
    {
        string? value = null;
        for (var i = 0; i < lines.Length && value is null; i++)
        {
            var m = Regex.Match(lines[i], @"(?:FORMA|CONDICION(?:ES)?|TIPO)\s+DE\s+PAGO\s*[:\-]?\s*(.*)$", RegexOptions.CultureInvariant);
            if (!m.Success) continue;
            value = m.Groups[1].Value.Trim();
            if (value.Length == 0) value = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0) ?? "";
            var stop = Regex.Match(value, @"\b(?:FECHA|MONEDA|VENC|OBSERV|ORDEN|GUIA|CUOTA|RUC)\b|\d");
            if (stop.Success) value = value[..stop.Index].Trim();
            if (value.Length == 0) value = null;
        }

        value ??= Regex.Match(text, @"\bCREDITO\s+POR\s+PAGAR\b|\bCONTADO\b|\bCREDITO\b", RegexOptions.CultureInvariant) is { Success: true } g
            ? g.Value : null;
        if (value is null) return null;

        var v = Regex.Replace(value, @"\s+", " ");
        return v switch
        {
            _ when v.StartsWith("CREDITO POR PAGAR") => "CRÉDITO POR PAGAR",
            "CREDITO" => "Crédito",
            "CONTADO" => "Contado",
            _ => v
        };
    }

    // ------------------------------------------------------------ Conceptos
    /// <summary>Separa descripción, cantidad, unidad, precio unitario e importe. Lo que no se puede separar queda en null.</summary>
    public static List<InvoiceLineItem> ParseItems(IEnumerable<string> conceptLines)
    {
        var items = new List<InvoiceLineItem>();
        var pending = new List<string>();

        foreach (var raw in conceptLines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || HeaderWords.IsMatch(line)) continue;

            if (!Regex.IsMatch(line, Num))
            {
                pending.Add(line); // descripción repartida en varias líneas
                continue;
            }

            var row = string.Join(" ", pending.Append(line));
            pending.Clear();
            var item = ParseRow(row);
            if (item is not null) items.Add(item);
        }

        if (pending.Count > 0)
        {
            var text = string.Join(" ", pending);
            if (items.Count > 0) items[^1] = items[^1] with { Description = items[^1].Description + " " + text };
            else items.Add(new InvoiceLineItem(text, null, null, null, null));
        }
        return items;
    }

    private static InvoiceLineItem? ParseRow(string row)
    {
        var numbers = new List<string>();
        while (numbers.Count < 4 && TrailingNumber.Match(row) is { Success: true } m)
        {
            numbers.Insert(0, m.Groups[1].Value);
            row = row[..m.Index];
        }
        row = row.Trim();

        decimal? amount = numbers.Count > 0 ? ParseAmount(numbers[^1]) : null;
        decimal? unitPrice = numbers.Count > 1 ? ParseAmount(numbers[^2]) : null;
        decimal? quantity = null;
        string? unit = null;

        Match q;
        if ((q = Regex.Match(row, @"^(\d+(?:\.\d+)?)\s+(" + Unit + @")\b\s*", RegexOptions.CultureInvariant)).Success
            || (q = Regex.Match(row, @"^(" + Unit + @")\s+(\d+(?:\.\d+)?)\b\s*", RegexOptions.CultureInvariant)).Success)
        {
            var (qty, un) = char.IsDigit(q.Groups[1].Value[0]) ? (q.Groups[1].Value, q.Groups[2].Value) : (q.Groups[2].Value, q.Groups[1].Value);
            quantity = ParseQuantity(qty); unit = un; row = row[q.Length..].Trim();
        }
        else if ((q = Regex.Match(row, @"\s+(\d+(?:\.\d+)?)\s+(" + Unit + @")\s*$", RegexOptions.CultureInvariant)).Success
                 || (q = Regex.Match(row, @"\s+(" + Unit + @")\s+(\d+(?:\.\d+)?)\s*$", RegexOptions.CultureInvariant)).Success)
        {
            var (qty, un) = char.IsDigit(q.Groups[1].Value[0]) ? (q.Groups[1].Value, q.Groups[2].Value) : (q.Groups[2].Value, q.Groups[1].Value);
            quantity = ParseQuantity(qty); unit = un; row = row[..q.Index].Trim();
        }
        else if ((q = Regex.Match(row, @"^(\d+(?:\.\d+)?)\s+(?=[A-Z])", RegexOptions.CultureInvariant)).Success)
        {
            quantity = ParseQuantity(q.Groups[1].Value); row = row[q.Length..].Trim();
        }

        return row.Length == 0 && amount is null ? null : new InvoiceLineItem(row, quantity, unit, unitPrice, amount);
    }

    private static decimal? ParseQuantity(string v) =>
        decimal.TryParse(v, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d) ? d : null;

    // ------------------------------------------------------------ Detracción: fecha y hora
    /// <summary>
    /// Fecha y hora de pago. La etiqueta debe ir seguida SOLO de separadores (espacios, saltos, ':' o '-') y luego la fecha:
    /// así funciona en una línea continua ("...Fecha y hora de pago 03/07/2026 15:51:19 Periodo Tributario...") y no puede
    /// saltar a la fecha de otra etiqueta posterior. La hora es opcional y debe seguir inmediatamente a la fecha.
    /// </summary>
    public static (DateOnly? Date, DateTime? DateTime) PaymentDateTime(string text)
    {
        const string Label = @"FECHA\s*(?:/|Y)?\s*(?:HORA\s+)?(?:DE\s+)?(?:PAGO|DEPOSITO)";
        var m = Regex.Match(text, Label + @"[\s:\-]*" + DatePattern + @"(?:[ \t]+(\d{1,2}:\d{2}(?::\d{2})?))?",
            RegexOptions.CultureInvariant);

        if (!m.Success)
        {
            // Sin etiqueta reconocible: solo si el documento contiene exactamente una fecha con hora.
            var all = Regex.Matches(text, DatePattern + @"[ \t]+(\d{1,2}:\d{2}:\d{2})", RegexOptions.CultureInvariant);
            if (all.Count != 1) return (null, null);
            m = all[0];
        }

        var date = ParseDate(m.Groups[1].Value);
        if (date is null) return (null, null);
        DateTime? dt = null;
        if (m.Groups[2].Success
            && DateTime.TryParseExact(m.Groups[1].Value.Replace('-', '/') + " " + m.Groups[2].Value, DateFormats,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            dt = parsed;
        return (date, dt);
    }

    // ------------------------------------------------------------ Banco
    /// <summary>Valor de una etiqueta: misma línea o, si está vacía, la siguiente línea no vacía.</summary>
    public static string? LabelValue(string[] lines, string labelPattern)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var m = Regex.Match(lines[i], @"(?:" + labelPattern + @")\s*[:\-]?\s*(.*)$", RegexOptions.CultureInvariant);
            if (!m.Success) continue;
            var v = m.Groups[1].Value.Trim();
            if (v.Length == 0) v = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0) ?? "";
            if (v.Length > 0) return v;
        }
        return null;
    }

    /// <summary>Quita lo que no es el nombre (RUC, cuentas, referencias, importes) cuando el valor comparte línea con otras columnas.</summary>
    public static string? CleanParty(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = Regex.Replace(value, @"^[\d\s\-]+", "").Trim();
        if (Regex.IsMatch(v, @"^(?:ORDENANTE|BENEFICIARIO|MONEDA|FECHA|CUENTA|IMPORTE|MONTO|BANCO)\b")) return null;
        if (Rx.CompanyIn(v) is { } company) return company;
        var stop = Regex.Match(v, @"\b(?:RUC|DOCUMENTO|CUENTA|IMPORTE|MONTO|MONEDA|FECHA|BANCO|N[º°])\b|\d{4,}|[FBE][A-Z0-9]{3}\s*-\s*\d");
        if (stop.Success) v = v[..stop.Index];
        v = v.Trim(' ', ',', '-', ':');
        return v.Length == 0 ? null : v;
    }

    /// <summary>
    /// Total abonado. Prueba etiquetas de más a menos específicas (valor tras salto de línea o con moneda antes/después);
    /// si hay aplicaciones con importe, prefiere el candidato que coincide con su suma.
    /// </summary>
    public static (decimal? Total, string? Currency, bool Inferred) BankTotal(string text, decimal? applicationsSum)
    {
        string[] labels =
        [
            @"(?:MONTO|IMPORTE)\s+TOTAL\s+ABONADO|TOTAL\s+ABONADO|MONTO\s+ABONADO|IMPORTE\s+ABONADO",
            @"MONTO\s+TOTAL|IMPORTE\s+TOTAL|TOTAL\s+GENERAL|TOTAL\s+PAGADO|TOTAL\s+A\s+PAGAR|MONTO\s+A\s+PAGAR|TOTAL\s+(?:DE\s+LA\s+)?OPERACION|IMPORTE\s+DE\s+LA\s+OPERACION|TOTAL\s+TRANSFERIDO",
            @"\bTOTAL\b"
        ];
        const string Cur = @"(US\$|USD|S/\.?|PEN|DOLARES(?:\s+AMERICANOS)?|SOLES)";

        var candidates = new List<(decimal Amount, string? Currency)>();
        foreach (var label in labels)
        {
            var m = Regex.Match(text,
                @"(?:" + label + @")[^\d]{0,60}?(?:" + Cur + @"\s*)?" + AmountPattern + @"(?:\s*" + Cur + @")?",
                RegexOptions.CultureInvariant);
            if (!m.Success) continue;
            var amount = ParseAmount(m.Groups[2].Value);
            if (amount is null) continue;
            var cur = CurrencyFrom(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Success ? m.Groups[3].Value : null);
            candidates.Add((amount.Value, cur));
        }

        if (applicationsSum is { } sum)
        {
            var hit = candidates.FirstOrDefault(c => c.Amount == sum);
            if (hit != default) return (hit.Amount, hit.Currency, false);
        }
        if (candidates.Count > 0) return (candidates[0].Amount, candidates[0].Currency, false);

        // Último recurso, basado en evidencia del documento: un importe que aparece tal cual y coincide con la suma de aplicaciones.
        if (applicationsSum is { } s2 && Regex.Matches(text, AmountPattern).Any(x => ParseAmount(x.Groups[1].Value) == s2))
            return (s2, null, true);
        return (null, null, false);
    }
}
