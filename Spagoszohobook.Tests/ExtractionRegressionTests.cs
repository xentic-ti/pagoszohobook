using Spagoszohobook.Models.Documents;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Tests;

/// <summary>
/// Regresiones de la corrección de campos. Los textos pasan por PDF reales generados localmente + extractor de texto,
/// y se comprueban los valores resultantes (el motor no contiene valores fijos). Cada caso reproduce un diseño distinto
/// de etiqueta/valor, porque el texto de los PDF reales de SharePoint no está disponible en el repositorio.
/// </summary>
public class ExtractionRegressionTests
{
    private static readonly PdfPigTextExtractor Pdf = new();
    private static readonly RegexInvoiceExtractor Invoices = new();
    private static readonly RegexDetractionExtractor Detractions = new();
    private static readonly RegexBankPaymentExtractor Banks = new();

    private static string Text(params string[] lines)
    {
        var r = Pdf.Extract(TestDocuments.Pdf(lines));
        Assert.Equal(PdfTextStatus.Ok, r.Status);
        return r.Text;
    }

    // ============================================================ Factura
    [Theory]
    [InlineData("Fecha de Vencimiento: 02/06/2026")]
    [InlineData("Fecha Vencimiento : 02/06/2026")]
    [InlineData("Fecha de Vencimiento")]            // valor en la línea siguiente
    public void Invoice_DueDate_AcrossLayouts(string dueLine)
    {
        var lines = dueLine.EndsWith("Vencimiento")
            ? new[] { "FACTURA ELECTRONICA", "FFF1-002791", "Fecha de Emision: 18/05/2026", dueLine, "02/06/2026", "Importe Total: USD 479.20" }
            : ["FACTURA ELECTRONICA", "FFF1-002791", "Fecha de Emision: 18/05/2026", dueLine, "Importe Total: USD 479.20"];
        var d = Invoices.Extract(Text(lines)).Data;
        Assert.Equal(new DateOnly(2026, 5, 18), d.IssueDate);
        Assert.Equal(new DateOnly(2026, 6, 2), d.DueDate);
    }

    [Fact]
    public void Invoice_DueDate_LabelBlockFollowedByValueBlock()
    {
        // Etiquetas en bloque y luego los valores: la emisión no debe confundirse con el vencimiento.
        var d = Invoices.Extract(Text("FACTURA ELECTRONICA", "FFF1-002791", "Fecha de Emision: 18/05/2026",
            "Fecha de Vencimiento", "Forma de pago", "02/06/2026", "Credito")).Data;
        Assert.Equal(new DateOnly(2026, 6, 2), d.DueDate);
    }

    [Fact]
    public void Invoice_DueDate_NeverReturnsTheIssueDate()
    {
        var d = Invoices.Extract(Text("FACTURA ELECTRONICA", "FFF1-002791", "Fecha de Emision: 18/05/2026", "Fecha de Vencimiento:")).Data;
        Assert.Null(d.DueDate);
    }

    [Theory]
    [InlineData("Forma de pago: CREDITO POR PAGAR")]
    [InlineData("Forma de pago: Credito por pagar")]
    [InlineData("Condicion de pago: CREDITO POR PAGAR")]
    public void Invoice_PaymentTerms_CreditoPorPagar(string line)
    {
        var d = Invoices.Extract(Text("FACTURA ELECTRONICA", "FFF1-002791", line, "Importe Total: USD 479.20")).Data;
        Assert.Equal("CRÉDITO POR PAGAR", d.PaymentTerms);
    }

    [Fact]
    public void Invoice_PaymentTerms_ValueOnNextLine_AndAccents()
    {
        // Texto con tildes tal como lo entrega un PDF real (Fold las normaliza).
        var o = Invoices.Extract("FACTURA ELECTRÓNICA\nFFF1-002791\nForma de pago\nCRÉDITO POR PAGAR\nFecha de vencimiento\n02/06/2026");
        Assert.Equal("CRÉDITO POR PAGAR", o.Data.PaymentTerms);
    }

    [Theory]
    [InlineData("Forma de pago: Credito", "Crédito")]
    [InlineData("Forma de pago: Contado", "Contado")]
    public void Invoice_PaymentTerms_PreviousValuesStillWork(string line, string expected) =>
        Assert.Equal(expected, Invoices.Extract(Text("FACTURA ELECTRONICA", "FFF1-002791", line)).Data.PaymentTerms);

    [Fact]
    public void Invoice_PaymentTerms_AbsentStaysNull() =>
        Assert.Null(Invoices.Extract(Text("FACTURA ELECTRONICA", "FFF1-002791", "Importe Total: USD 1.00")).Data.PaymentTerms);

    [Theory]
    // cantidad + unidad al inicio
    [InlineData("1.00 UNIDAD Suscripcion Microsoft Azure abril 2026 406.10 406.10", "Suscripcion Microsoft Azure abril 2026", 1.00, "UNIDAD", 406.10, 406.10)]
    // descripción primero, cantidad y unidad después
    [InlineData("Suscripcion Microsoft Azure abril 2026 1 UND 406.10 406.10", "Suscripcion Microsoft Azure abril 2026", 1.0, "UND", 406.10, 406.10)]
    // solo precio e importe
    [InlineData("Suscripcion Microsoft Azure abril 2026 406.10 406.10", "Suscripcion Microsoft Azure abril 2026", null, null, 406.10, 406.10)]
    // un único importe
    [InlineData("Suscripcion Microsoft Azure abril 2026 406.10", "Suscripcion Microsoft Azure abril 2026", null, null, null, 406.10)]
    // miles con coma
    [InlineData("2 UNIDAD Licencias 1,250.00 2,500.00", "Licencias", 2.0, "UNIDAD", 1250.00, 2500.00)]
    public void Items_AreSeparatedWhenPossible(string row, string description, double? qty, string? unit, double? price, double? amount)
    {
        var item = Assert.Single(ExtractorHelpers.ParseItems(["CANT UNIDAD DESCRIPCION VALOR UNITARIO IMPORTE", TextParsing.Fold(row)]));
        Assert.Equal(TextParsing.Fold(description), item.Description);
        Assert.Equal(qty is null ? null : (decimal)qty, item.Quantity);
        Assert.Equal(unit, item.Unit);
        Assert.Equal(price is null ? null : (decimal)price, item.UnitPrice);
        Assert.Equal(amount is null ? null : (decimal)amount, item.Amount);
    }

    [Fact]
    public void Items_DescriptionOnOneLine_NumbersOnNext()
    {
        var item = Assert.Single(ExtractorHelpers.ParseItems(["SUSCRIPCION MICROSOFT AZURE", "ABRIL 2026", "1.00 UNIDAD 406.10 406.10"]));
        Assert.Equal("SUSCRIPCION MICROSOFT AZURE ABRIL 2026", item.Description);
        Assert.Equal(1.00m, item.Quantity);
        Assert.Equal("UNIDAD", item.Unit);
        Assert.Equal(406.10m, item.Amount);
    }

    [Fact]
    public void Items_NoNumbers_KeepOnlyDescription()
    {
        var item = Assert.Single(ExtractorHelpers.ParseItems(["SERVICIO DE CONSULTORIA"]));
        Assert.Equal("SERVICIO DE CONSULTORIA", item.Description);
        Assert.Null(item.Amount);
        Assert.Null(item.UnitPrice);
    }

    [Fact]
    public void Invoice_ConceptsFromPdf_AreStructured_AndOtherFieldsRemain()
    {
        var o = Invoices.Extract(Text("XENTIC S.A.C.", "RUC: 20521435357", "FACTURA ELECTRONICA", "FFF1-002791",
            "Fecha de Emision: 18/05/2026", "Fecha de Vencimiento: 02/06/2026",
            "Senor(es): BUILDING SYSTEMS PERU S.A.C.", "RUC: 20609793806", "Moneda: DOLARES AMERICANOS",
            "Forma de pago: CREDITO POR PAGAR",
            "Cant. Unidad Descripcion Valor Unitario Importe",
            "1.00 UNIDAD Suscripcion Microsoft Azure abril 2026 406.10 406.10",
            "Op. Gravada: USD 406.10", "IGV (18%): USD 73.10", "Importe Total: USD 479.20"));
        var d = o.Data;
        var item = Assert.Single(d.Items!);
        Assert.Equal(1.00m, item.Quantity);
        Assert.Equal("UNIDAD", item.Unit);
        Assert.Equal(406.10m, item.UnitPrice);
        Assert.Equal(406.10m, item.Amount);
        Assert.Contains("MICROSOFT AZURE", item.Description);
        // campos que ya funcionaban
        Assert.Equal("FFF1-2791", d.NormalizedId);
        Assert.Equal(479.20m, d.Total);
        Assert.Equal(73.10m, d.Igv);
        Assert.Equal("20521435357", d.IssuerRuc);
        Assert.Equal("20609793806", d.ReceiverRuc);
        Assert.Equal("USD", d.Currency);
        Assert.Equal(new DateOnly(2026, 6, 2), d.DueDate);
        Assert.Equal("CRÉDITO POR PAGAR", d.PaymentTerms);
        Assert.Contains(d.ToFields(), f => f.Key == "items" && f.IsIdentified);
    }

    // ============================================================ Detracción
    [Theory]
    [InlineData("Fecha y hora de pago: 03/07/2026 15:51:19")]
    [InlineData("Fecha de pago: 03/07/2026 15:51:19")]
    [InlineData("Fecha/Hora de pago: 03/07/2026 15:51:19")]
    public void Detraction_PaymentDateTime_SameLine(string line)
    {
        var d = Detractions.Extract(Text("CONSTANCIA DE DEPOSITO", "Numero de constancia: 308976839", line)).Data;
        Assert.Equal(new DateOnly(2026, 7, 3), d.PaymentDate);
        Assert.Equal(new DateTime(2026, 7, 3, 15, 51, 19), d.PaymentDateTime);
        Assert.Equal("03/07/2026 15:51:19", d.ToFields().Single(f => f.Key == "paymentDate").Value);
    }

    [Fact]
    public void Detraction_PaymentDateTime_ValueOnNextLine()
    {
        var d = Detractions.Extract(Text("CONSTANCIA DE DEPOSITO", "Fecha y hora de pago", "03/07/2026 15:51:19", "Periodo tributario: 202605")).Data;
        Assert.Equal(new DateTime(2026, 7, 3, 15, 51, 19), d.PaymentDateTime);
        Assert.Equal("202605", d.TaxPeriod);
    }

    [Fact]
    public void Detraction_DateWithoutTime_KeepsDateAndWarns()
    {
        var o = Detractions.Extract(Text("CONSTANCIA DE DEPOSITO", "Fecha de pago: 03/07/2026"));
        Assert.Equal(new DateOnly(2026, 7, 3), o.Data.PaymentDate);
        Assert.Null(o.Data.PaymentDateTime);
        Assert.Contains(o.Warnings, w => w.Contains("hora"));
    }

    [Fact]
    public void Detraction_AllOtherFieldsRemain()
    {
        var d = Detractions.Extract(Text(TestDocuments.DetractionLines.Select(l =>
            l.StartsWith("Fecha de pago") ? "Fecha y hora de pago: 03/07/2026 15:51:19" : l).ToArray())).Data;
        var remaining = d.ToFields().Where(f => f.Key is not ("paymentDate" or "account")).ToList();
        Assert.All(remaining, f => Assert.True(f.IsIdentified, f.Key));
        Assert.Equal(11, remaining.Count);   // 13 campos menos fecha/hora y cuenta (ausente en el documento)
        Assert.Equal(new DateTime(2026, 7, 3, 15, 51, 19), d.PaymentDateTime);
    }

    // ============================================================ Banco
    [Fact]
    public void Bank_Beneficiary_ValueOnNextLine()
    {
        var d = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Ordenante: BUILDING SYSTEMS PERU SAC", "Beneficiario", "XENTIC SAC",
            "FFF1-0000002791 USD 431.28", "FFF1-0000002874 USD 150.63", "Monto total abonado: USD 581.91")).Data;
        Assert.Equal("XENTIC SAC", d.Beneficiary);
    }

    [Fact]
    public void Bank_Beneficiary_SharingLineWithOtherColumns()
    {
        var d = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Ordenante: BUILDING SYSTEMS PERU SAC",
            "Beneficiario: XENTIC SAC RUC 20521435357 Cuenta 19412345678095", "FFF1-0000002791 USD 431.28", "FFF1-0000002874 USD 150.63")).Data;
        Assert.Equal("XENTIC SAC", d.Beneficiary);
    }

    [Fact]
    public void Bank_Beneficiary_WithoutLabel_IsInferredFromTable_WithWarning()
    {
        var o = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Ordenante: BUILDING SYSTEMS PERU SAC",
            "XENTIC SAC FFF1-0000002791 USD 431.28", "XENTIC SAC FFF1-0000002874 USD 150.63", "Monto total abonado: USD 581.91"));
        Assert.Equal("XENTIC SAC", o.Data.Beneficiary);
        Assert.Contains(o.Warnings, w => w.Contains("inferido"));
    }

    [Theory]
    [InlineData("Monto total abonado: USD 581.91")]
    [InlineData("Monto total abonado: 581.91 USD")]
    [InlineData("Importe total: US$ 581.91")]
    [InlineData("Total abonado USD 581.91")]
    [InlineData("Monto total a pagar: USD 581.91")]
    public void Bank_Total_AcrossLabelsAndCurrencyPositions(string totalLine)
    {
        var d = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Beneficiario: XENTIC SAC",
            "FFF1-0000002791 USD 431.28", "FFF1-0000002874 USD 150.63", totalLine)).Data;
        Assert.Equal(581.91m, d.TotalAmount);
        Assert.Equal("USD", d.Currency);
    }

    [Fact]
    public void Bank_Total_ValueOnNextLine()
    {
        var d = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Beneficiario: XENTIC SAC",
            "FFF1-0000002791 USD 431.28", "FFF1-0000002874 USD 150.63", "Monto total abonado", "USD 581.91")).Data;
        Assert.Equal(581.91m, d.TotalAmount);
        Assert.Equal("USD", d.Currency);
    }

    [Fact]
    public void Bank_Total_PrefersCandidateEqualToApplicationsSum()
    {
        // "Importe total" aparece primero con otro valor (comisión); el que cuadra con las aplicaciones gana.
        var d = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Total comision: USD 3.50",
            "FFF1-0000002791 USD 431.28", "FFF1-0000002874 USD 150.63", "Monto total abonado: USD 581.91")).Data;
        Assert.Equal(581.91m, d.TotalAmount);
    }

    [Fact]
    public void Bank_Total_WithoutLabel_IsInferredFromApplicationsSum_WithWarning()
    {
        var o = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Resumen 581.91",
            "FFF1-0000002791 USD 431.28", "FFF1-0000002874 USD 150.63"));
        Assert.Equal(581.91m, o.Data.TotalAmount);
        Assert.Contains(o.Warnings, w => w.Contains("coincide con la suma"));
    }

    [Fact]
    public void Bank_OperationNumber_StaysNullWhenAbsent()
    {
        var d = Banks.Extract(Text(TestDocuments.BankLines)).Data;
        Assert.Null(d.OperationId);
        Assert.Contains(d.ToFields(), f => f.Key == "operationId" && !f.IsIdentified);
    }

    [Theory]
    [InlineData("Numero de operacion:")]                       // etiqueta sin valor
    [InlineData("Codigo de operacion: BENEFICIARIO")]          // palabra sin dígitos
    public void Bank_OperationNumber_NeverTakesWordsOrOtherLines(string line)
    {
        var d = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", line, "RUC 20521435357", "FFF1-0000002791 USD 431.28")).Data;
        Assert.Null(d.OperationId);
    }

    [Fact]
    public void Bank_OperationNumber_IsExtractedWhenPresent()
    {
        var d = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Numero de operacion: 004512398", "FFF1-0000002791 USD 431.28")).Data;
        Assert.Equal("004512398", d.OperationId);
    }

    [Fact]
    public void Bank_Applications_ArePreserved_AndSumMatchesTotal_WithoutWarning()
    {
        var o = Banks.Extract(Text(TestDocuments.BankLines));
        Assert.Equal(["FFF1-2791", "FFF1-2874"], o.Data.Applications.Select(a => a.NormalizedReference).ToArray());
        Assert.Equal([431.28m, 150.63m], o.Data.Applications.Select(a => a.Amount!.Value).ToArray());
        Assert.Equal(o.Data.TotalAmount, o.Data.Applications.Sum(a => a.Amount!.Value));
        Assert.DoesNotContain(o.Warnings, w => w.Contains("suma"));
    }

    [Fact]
    public void Bank_SumMismatch_RegistersWarning()
    {
        var o = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Beneficiario: XENTIC SAC",
            "FFF1-0000002791 USD 431.28", "FFF1-0000002874 USD 150.63", "Monto total abonado: USD 600.00"));
        Assert.Equal(600.00m, o.Data.TotalAmount);
        Assert.Contains(o.Warnings, w => w.Contains("no coincide") && w.Contains("581.91") && w.Contains("600.00"));
    }

    [Fact]
    public void Bank_ApplicationWithoutAmount_WarnsThatSumCannotBeVerified()
    {
        var o = Banks.Extract(Text("BCP Telecredito", "Pago a proveedores", "Beneficiario: XENTIC SAC",
            "FFF1-0000002791", "FFF1-0000002874 USD 150.63", "Monto total abonado: USD 581.91"));
        Assert.Contains(o.Warnings, w => w.Contains("no tiene un monto") || w.Contains("verificar la suma"));
    }

    // ============================================================ Vinculación
    private static ProcessedDocument Doc(string name, IExtractedDocumentData d, DocumentType t) =>
        new(Guid.NewGuid(), new FileVersion("b!d", name, name, 1, null, null, null), DocumentProcessingStatus.Processed, t, null,
            d, d.ToFields(), [], "", null, null, DateTimeOffset.UtcNow);

    private static (ProcessedDocument inv, ProcessedDocument det, ProcessedDocument bank) Sample()
    {
        var inv = Doc("f.pdf", Invoices.Extract(Text(TestDocuments.InvoiceLines)).Data, DocumentType.Invoice);
        var det = Doc("d.pdf", Detractions.Extract(Text(TestDocuments.DetractionLines)).Data, DocumentType.DetractionReceipt);
        var bank = Doc("b.pdf", Banks.Extract(Text(TestDocuments.BankLines)).Data, DocumentType.BankPaymentReceipt);
        return (inv, det, bank);
    }

    [Fact]
    public void Matching_Linked_IsNotReconciled_AndPercentageIsOnlyANote()
    {
        var (inv, det, bank) = Sample();
        var m = new DocumentMatchingService().Match([inv, det, bank]);

        var link = m[bank.Id].Links.Single(l => l.Reference == "FFF1-2791");
        Assert.Equal(MatchStatus.Matched, link.Status);                 // vínculo por referencia
        Assert.Contains("coincidencia porcentual", link.AmountNote);
        Assert.Contains("no demuestra", link.AmountNote);
        Assert.All(m.Values, s =>
        {
            Assert.Equal(ReconciliationState.NotEvaluated, s.Reconciliation);
            Assert.All(s.Links, l => Assert.Equal(ReconciliationState.NotEvaluated, l.Reconciliation));
        });
    }

    [Fact]
    public void Matching_PercentageWithoutReference_NeverLinks()
    {
        // 90 % del total, pero el pago cita otra factura: no hay vínculo.
        var (inv, _, _) = Sample();
        var bank = Doc("b.pdf", new BankPaymentData("BCP", "BUILDING SYSTEMS PERU SAC", "XENTIC SAC", null, "USD", 431.28m, null,
            [new PaymentApplication("FFF1-0000009999", "FFF1-9999", 431.28m, "USD")]), DocumentType.BankPaymentReceipt);
        Assert.Equal(MatchStatus.Unmatched, new DocumentMatchingService().Match([inv, bank])[bank.Id].Status);
    }

    [Fact]
    public void Matching_PartialAmount_IsPartialMatch_NotMatched()
    {
        var (inv, _, _) = Sample();
        var bank = Doc("b.pdf", new BankPaymentData("BCP", "BUILDING SYSTEMS PERU SAC", "XENTIC SAC", null, "USD", 100m, null,
            [new PaymentApplication("FFF1-2791", "FFF1-2791", 100m, "USD")]), DocumentType.BankPaymentReceipt);
        var link = new DocumentMatchingService().Match([inv, bank])[bank.Id].Links.Single();
        Assert.Equal(MatchStatus.PartialMatch, link.Status);
        Assert.Equal("USD", link.Currency);   // moneda original, sin conversión
        Assert.Equal(100m, link.Amount);
    }

    [Fact]
    public void Matching_MixedCurrencies_AreNotEquivalent()
    {
        var (inv, det, _) = Sample();
        // La constancia está en PEN (165.00) y la factura en USD: ambas monedas se conservan tal cual.
        var m = new DocumentMatchingService().Match([inv, det]);
        var detLink = m[det.Id].Links.Single();
        Assert.Equal("PEN", detLink.Currency);
        Assert.Equal(165.00m, detLink.Amount);
        Assert.Equal("USD", ((InvoiceData)inv.Data!).Currency);
    }
}

/// <summary>Regresión con texto REAL entregado por PdfPig (sin saltos de línea, todo en una línea continua).</summary>
public class DetractionPaymentDateTimeRegressionTests
{
    private const string RealPdfPigFragment =
        "Monto del depósito S/165.00 Fecha y hora de pago 03/07/2026 15:51:19 Periodo Tributario 202605";

    private static readonly RegexDetractionExtractor Extractor = new();

    [Fact]
    public void RealFragment_ExtractsDateAndTime_WithoutAffectingNeighbours()
    {
        var d = Extractor.Extract(RealPdfPigFragment).Data;

        Assert.Equal(new DateOnly(2026, 7, 3), d.PaymentDate);
        Assert.Equal(new DateTime(2026, 7, 3, 15, 51, 19), d.PaymentDateTime);
        Assert.Equal(new TimeOnly(15, 51, 19), TimeOnly.FromDateTime(d.PaymentDateTime!.Value));
        Assert.Equal("2026-07-03 15:51:19", d.PaymentDateTime!.Value.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("03/07/2026 15:51:19", d.ToFields().Single(f => f.Key == "paymentDate").Value);
        // campos vecinos del mismo fragmento
        Assert.Equal(165.00m, d.Amount);
        Assert.Equal("PEN", d.Currency);
        Assert.Equal("202605", d.TaxPeriod);
    }

    [Fact]
    public void FragmentInsideLongContinuousText_StillWorks()
    {
        var d = Extractor.Extract("CONSTANCIA DE DEPÓSITO Número de constancia 308976839 " + RealPdfPigFragment +
                                  " Número de operación 7813551742").Data;
        Assert.Equal(new DateTime(2026, 7, 3, 15, 51, 19), d.PaymentDateTime);
        Assert.Equal("308976839", d.ReceiptNumber);
        Assert.Equal("7813551742", d.OperationNumber);
    }

    [Fact]
    public void LabelWithoutValue_DoesNotCaptureDateOfALaterLabel()
    {
        var d = Extractor.Extract("Fecha y hora de pago Fecha de emisión 01/01/2026 Periodo Tributario 202605").Data;
        Assert.Null(d.PaymentDate);
        Assert.Null(d.PaymentDateTime);
    }

    [Fact]
    public void DateWithoutTime_FollowedByAnotherLabelsTime_DoesNotBorrowIt()
    {
        var d = Extractor.Extract("Fecha y hora de pago 03/07/2026 Periodo Tributario 202605 Hora 15:51:19").Data;
        Assert.Equal(new DateOnly(2026, 7, 3), d.PaymentDate);
        Assert.Null(d.PaymentDateTime);
    }

    [Theory]
    [InlineData("Fecha y hora de pago 03/07/2026 15:51:19")]
    [InlineData("Fecha y hora de pago: 03/07/2026 15:51:19")]
    [InlineData("Fecha de pago 03/07/2026 15:51:19")]
    [InlineData("Fecha/Hora de pago 03/07/2026 15:51:19")]
    [InlineData("Fecha y hora de depósito 03/07/2026 15:51:19")]
    [InlineData("Fecha y hora de pago\n03/07/2026 15:51:19")]
    public void LabelVariants_AreRecognised(string text) =>
        Assert.Equal(new DateTime(2026, 7, 3, 15, 51, 19), Extractor.Extract(text).Data.PaymentDateTime);

    [Fact]
    public void InvalidDate_IsNotIdentified() =>
        Assert.Null(Extractor.Extract("Fecha y hora de pago 31/02/2026 15:51:19").Data.PaymentDate);
}

public class TypographicLigatureRegressionTests
{
    private static readonly RegexBankPaymentExtractor Banks = new();

    // Texto literal devuelto por PdfPig; "Beneﬁciario" lleva la ligadura U+FB01.
    private const string RealBcpText =
        "BCP Telecredito\nPago a proveedores\nPagos recibidos\n1-2 de 2 pagos(s)\nDatos de la operación\n" +
        "Beneﬁciario XENTIC SAC\nFecha 19/06/2026\nMonto abonado $ 581.91\nOrdenante BUILDING SYSTEMS PERU SAC\n" +
        "Datos de la cuenta de abono\nCuenta 192-1790430-1-60\nTipo de cuenta Corriente\nMoneda Dolares\n" +
        "TIPO DE PAGO N° DE FACTURA MONTO ABONADO\nFactura del proveedor FFF1-0000002791 $ 431.28\nFactura del proveedor FFF1-0000002874 $ 150.63";

    [Theory]
    [InlineData("ﬁ")]   // ligadura ﬁ
    [InlineData("fi")]       // sin ligadura
    public void Beneficiary_IsIdentified_WithAndWithoutLigature(string fi)
    {
        var text = RealBcpText.Replace("ﬁ", fi);
        Assert.Equal(fi == "ﬁ", text.Contains('ﬁ'));
        var d = Banks.Extract(text).Data;
        Assert.Equal("XENTIC SAC", d.Beneficiary);
        Assert.Equal("BUILDING SYSTEMS PERU SAC", d.Payer);
        Assert.Equal(new DateOnly(2026, 6, 19), d.OperationDate);
        Assert.Equal(581.91m, d.TotalAmount);
        Assert.Equal("USD", d.Currency);
        Assert.Equal(new[] { "FFF1-2791", "FFF1-2874" }, d.Applications.Select(a => a.NormalizedReference));
        Assert.Equal(new[] { 431.28m, 150.63m }, d.Applications.Select(a => a.Amount!.Value));
        Assert.Null(d.OperationId);
    }

    [Fact]
    public void Fold_ConvertsLigatures_ButKeepsOrdinalIndicatorAndEnye()
    {
        Assert.Equal("BENEFICIARIO", TextParsing.Fold("Beneﬁciario"));
        Assert.Equal("N°", TextParsing.Fold("Nº"));
        Assert.Equal("AÑO", TextParsing.Fold("Año"));
    }
}
