using System.Text;
using System.Text.RegularExpressions;
using Spagoszohobook.Models.Documents;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Spagoszohobook.Services.Documents;

public interface IPdfTextExtractor
{
    PdfTextResult Extract(byte[] content);
}

/// <summary>Extracción local de texto con PdfPig. Sin OCR ni servicios externos.</summary>
public sealed partial class PdfPigTextExtractor : IPdfTextExtractor
{
    /// <summary>Menos caracteres visibles que esto en todo el documento ⇒ se considera sin capa de texto.</summary>
    private const int MinVisibleCharacters = 20;
    private const int MaxPages = 100;

    public PdfTextResult Extract(byte[] content)
    {
        if (content is null || content.Length == 0)
            return new(PdfTextStatus.Corrupt, "", "", 0, "El archivo está vacío.");

        try
        {
            using var pdf = PdfDocument.Open(content);
            var pageCount = pdf.NumberOfPages;
            var raw = new StringBuilder();
            foreach (var page in pdf.GetPages().Take(MaxPages))
            {
                var text = ContentOrderTextExtractor.GetText(page);
                if (string.IsNullOrWhiteSpace(text)) text = page.Text;
                raw.AppendLine(text);
                raw.AppendLine();
            }

            var rawText = raw.ToString();
            var normalized = Normalize(rawText);
            var visible = normalized.Count(c => !char.IsWhiteSpace(c));
            return visible < MinVisibleCharacters
                ? new(PdfTextStatus.RequiresOcr, normalized, rawText, pageCount,
                    "El PDF no contiene una capa de texto utilizable (posible documento escaneado). Requiere OCR.")
                : new(PdfTextStatus.Ok, normalized, rawText, pageCount, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No se incluye el mensaje interno: podría contener fragmentos del documento.
            return new(PdfTextStatus.Corrupt, "", "", 0, "El PDF está dañado o no se pudo leer.");
        }
    }

    internal static string Normalize(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => Spaces().Replace(l.Replace(' ', ' '), " ").Trim());
        return BlankRuns().Replace(string.Join("\n", lines), "\n\n").Trim();
    }

    [GeneratedRegex(@"[ \t]+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\n{3,}")] private static partial Regex BlankRuns();
}
