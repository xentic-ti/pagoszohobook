using System.Text.RegularExpressions;
using Spagoszohobook.Models.Documents;

namespace Spagoszohobook.Services.Documents;

public interface IDocumentClassifier
{
    ClassificationResult Classify(string text);
}

/// <summary>
/// Clasificación por reglas sobre el CONTENIDO (nunca por el nombre del archivo). Cada regla suma puntos
/// por tipo; se exige un mínimo y un margen sobre el segundo candidato, o el resultado es Unknown + revisión.
/// </summary>
public sealed class RuleBasedDocumentClassifier : IDocumentClassifier
{
    private const int MinScore = 4;
    private const int MinMargin = 2;

    private sealed record Rule(DocumentType Type, string Name, string Pattern, int Points);

    private static readonly Rule[] Rules =
    [
        // Factura
        new(DocumentType.Invoice, "FACTURA ELECTRÓNICA", @"FACTURA\s+(?:DE\s+VENTA\s+)?ELECTRONICA", 4),
        new(DocumentType.Invoice, "Serie y número de factura", @"(?<![A-Z0-9])F[A-Z0-9]{3}\s*-\s*\d{1,12}(?!\d)", 1),
        new(DocumentType.Invoice, "RUC", @"\bR\.?U\.?C\.?\b", 1),
        new(DocumentType.Invoice, "Fecha de emisión", @"FECHA\s+(?:DE\s+)?EMISION", 1),
        new(DocumentType.Invoice, "IGV", @"\bIGV\b", 1),
        new(DocumentType.Invoice, "Importe total", @"IMPORTE\s+TOTAL|TOTAL\s+A\s+PAGAR|\bTOTAL\b", 1),

        // Constancia de detracción
        new(DocumentType.DetractionReceipt, "CONSTANCIA DE DEPÓSITO", @"CONSTANCIA\s+DE\s+DEPOSITO", 4),
        new(DocumentType.DetractionReceipt, "Sistema de Pago de Obligaciones Tributarias", @"SISTEMA\s+DE\s+PAGO\s+DE\s+OBLIGACIONES\s+TRIBUTARIAS", 2),
        new(DocumentType.DetractionReceipt, "Número de constancia", @"(?:NUMERO\s+DE\s+CONSTANCIA|CONSTANCIA\s+(?:N|NRO)[º°.]?)", 1),
        new(DocumentType.DetractionReceipt, "Monto del depósito", @"MONTO\s+(?:DEL?\s+)?DEPOSITO|IMPORTE\s+DEPOSITADO", 1),
        new(DocumentType.DetractionReceipt, "Periodo tributario", @"PERIODO\s+TRIBUTARIO", 1),
        new(DocumentType.DetractionReceipt, "Tipo de bien o servicio", @"TIPO\s+DE\s+BIEN", 1),

        // Comprobante bancario
        new(DocumentType.BankPaymentReceipt, "Pago a proveedores", @"PAGO\s+(?:A\s+)?PROVEEDORES", 4),
        new(DocumentType.BankPaymentReceipt, "Beneficiario", @"BENEFICIARIO", 1),
        new(DocumentType.BankPaymentReceipt, "Ordenante", @"ORDENANTE", 1),
        new(DocumentType.BankPaymentReceipt, "Monto abonado", @"MONTO\s+(?:TOTAL\s+)?ABONADO|TOTAL\s+ABONADO|MONTO\s+TOTAL", 1),
        new(DocumentType.BankPaymentReceipt, "Entidad bancaria", @"TELECREDITO|\bBCP\b|BANCO\s+DE\s+CREDITO|\bBBVA\b|INTERBANK|SCOTIABANK", 1),
        new(DocumentType.BankPaymentReceipt, "Referencia de factura", @"(?<![A-Z0-9])F[A-Z0-9]{3}\s*-\s*\d{1,12}(?!\d)", 1)
    ];

    public ClassificationResult Classify(string text)
    {
        var folded = TextParsing.Fold(text ?? "");
        var scores = new Dictionary<DocumentType, int>();
        var evidence = new Dictionary<DocumentType, List<string>>();

        foreach (var rule in Rules)
        {
            if (!Regex.IsMatch(folded, rule.Pattern, RegexOptions.CultureInvariant)) continue;
            scores[rule.Type] = scores.GetValueOrDefault(rule.Type) + rule.Points;
            if (!evidence.TryGetValue(rule.Type, out var list)) evidence[rule.Type] = list = [];
            list.Add(rule.Name);
        }

        var ranked = scores.OrderByDescending(x => x.Value).ToList();
        if (ranked.Count == 0)
            return new(DocumentType.Unknown, 0, [], true, "No se encontró evidencia de ningún tipo documental conocido.");

        var best = ranked[0];
        var second = ranked.Count > 1 ? ranked[1].Value : 0;

        if (best.Value < MinScore)
            return new(DocumentType.Unknown, best.Value, evidence[best.Key], true,
                "Evidencia insuficiente para clasificar el documento.");
        if (best.Value - second < MinMargin)
            return new(DocumentType.Unknown, best.Value, ranked.SelectMany(r => evidence[r.Key]).ToList(), true,
                "Evidencias contradictorias entre tipos documentales.");

        return new(best.Key, best.Value, evidence[best.Key], false, null);
    }
}
