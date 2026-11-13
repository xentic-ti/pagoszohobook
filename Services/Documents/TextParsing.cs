using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Spagoszohobook.Services.Documents;

/// <summary>Normalizador de serie-número de comprobantes: FFF1-002791, FFF1-00002791 y FFF1-0000002791 → FFF1-2791.</summary>
public static partial class InvoiceIdNormalizer
{
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = Exact().Match(raw.Trim());
        return m.Success ? Build(m) : null;
    }

    /// <summary>Busca referencias a facturas/boletas/notas (serie que empieza por F, B o E) dentro de un texto.</summary>
    public static IEnumerable<(string Raw, string Normalized)> FindAll(string text) =>
        Embedded().Matches(text).Select(m => (Regex.Replace(m.Value, @"\s+", ""), Build(m))).Where(x => x.Item2 is not null)!;

    private static string Build(Match m)
    {
        var number = m.Groups[2].Value.TrimStart('0');
        return m.Groups[1].Value.ToUpperInvariant() + "-" + (number.Length == 0 ? "0" : number);
    }

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9]{3})\s*[-–—]\s*(\d{1,12})$")]
    private static partial Regex Exact();

    [GeneratedRegex(@"(?<![A-Za-z0-9])([FBEfbe][A-Za-z0-9]{3})\s*[-–—]\s*(\d{1,12})(?!\d)")]
    private static partial Regex Embedded();
}

internal static partial class TextParsing
{
    public const string AmountPattern = @"(\d{1,3}(?:,\d{3})+\.\d{2}|\d+\.\d{2})";
    public const string DatePattern = @"(\d{2}[/-]\d{2}[/-]\d{4})";

    /// <summary>
    /// Texto para clasificar y extraer: NFKC (ligaduras como "ﬁ" U+FB01 → "fi"), mayúsculas y sin tildes (conserva Ñ).
    /// Solo afecta a la copia usada para regex; el texto mostrado al usuario no se modifica.
    /// </summary>
    public static string Fold(string text)
    {
        // NFKC convierte "º" (ordinal) en "o", lo que rompería "Nº"; se unifica antes con el símbolo de grado que ya usan los patrones.
        var protectedText = text.Replace('º', '°').Replace('ª', '°')
            .Normalize(NormalizationForm.FormKC)
            .Replace('ñ', '\u0001').Replace('Ñ', '\u0001');
        var decomposed = protectedText.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().ToUpperInvariant().Replace('\u0001', 'Ñ');
    }

    public static decimal? ParseAmount(string? value) =>
        value is not null && decimal.TryParse(value.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)
            ? d : null;

    public static DateOnly? ParseDate(string? value) =>
        value is not null && DateOnly.TryParseExact(value.Replace('-', '/'), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d : null;

    public static string? Group(string text, string pattern, int group = 1)
    {
        var m = Regex.Match(text, pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline);
        return m.Success && m.Groups[group].Success ? m.Groups[group].Value.Trim() : null;
    }

    public static string? CurrencyFrom(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var t = Fold(token);
        if (t.Contains("DOLAR") || t.Contains("USD") || t.Contains("US$")) return "USD";
        if (t.Contains("SOL") || t.Contains("PEN") || t.Contains("S/")) return "PEN";
        return null;
    }

    /// <summary>Compara razones sociales ignorando puntuación, espacios y mayúsculas (XENTIC S.A.C. == XENTIC SAC).</summary>
    public static bool SameName(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return NameKey(a) == NameKey(b);
    }

    private static string NameKey(string s) => NonAlnum().Replace(Fold(s), "");

    [GeneratedRegex(@"[^A-Z0-9Ñ]")]
    private static partial Regex NonAlnum();

    public static string[] Lines(string text) =>
        text.Split('\n').Select(l => l.Trim()).ToArray();
}
