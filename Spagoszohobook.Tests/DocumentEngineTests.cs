using Spagoszohobook.Models.Documents;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Tests;

public class DocumentEngineTests
{
    private static readonly PdfPigTextExtractor Pdf = new();
    private static readonly RuleBasedDocumentClassifier Classifier = new();
    private static readonly RegexInvoiceExtractor Invoices = new();
    private static readonly RegexDetractionExtractor Detractions = new();
    private static readonly RegexBankPaymentExtractor Banks = new();
    private static readonly DocumentMatchingService Matching = new();

    private static string Text(string[] lines)
    {
        var r = Pdf.Extract(TestDocuments.Pdf(lines));
        Assert.Equal(PdfTextStatus.Ok, r.Status);
        return r.Text;
    }

    private static ProcessedDocument Doc(string name, IExtractedDocumentData data, DocumentType type) =>
        new(Guid.NewGuid(), new FileVersion("b!d", name, name, 1, null, null, null), DocumentProcessingStatus.Processed,
            type, null, data, data.ToFields(), [], "", null, null, DateTimeOffset.UtcNow);

    // ------------------------------------------------------------ PDF
    [Fact]
    public void Pdf_WithoutTextLayer_RequiresOcr()
    {
        var r = Pdf.Extract(TestDocuments.EmptyPagePdf());
        Assert.Equal(PdfTextStatus.RequiresOcr, r.Status);
        Assert.Contains("OCR", r.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("esto no es un pdf")]
    public void Pdf_Corrupt_IsReported(string content) =>
        Assert.Equal(PdfTextStatus.Corrupt, Pdf.Extract(System.Text.Encoding.ASCII.GetBytes(content)).Status);

    [Fact]
    public void Pdf_Truncated_IsCorrupt()
    {
        var good = TestDocuments.Pdf(TestDocuments.InvoiceLines);
        Assert.Equal(PdfTextStatus.Corrupt, Pdf.Extract(good[..(good.Length / 3)]).Status);
    }

    [Fact]
    public void Pdf_MultiplePages_AreCombined()
    {
        var b = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
        var font = b.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
        b.AddPage(595, 842).AddText("Primera pagina con contenido suficiente", 10, new UglyToad.PdfPig.Core.PdfPoint(30, 800), font);
        b.AddPage(595, 842).AddText("Segunda pagina con contenido suficiente", 10, new UglyToad.PdfPig.Core.PdfPoint(30, 800), font);
        var r = Pdf.Extract(b.Build());
        Assert.Equal(2, r.PageCount);
        Assert.Contains("Primera", r.Text);
        Assert.Contains("Segunda", r.Text);
    }

    // ------------------------------------------------- Clasificación
    [Fact] public void Classifies_Invoice() => Assert.Equal(DocumentType.Invoice, Classifier.Classify(Text(TestDocuments.InvoiceLines)).Type);
    [Fact] public void Classifies_Detraction() => Assert.Equal(DocumentType.DetractionReceipt, Classifier.Classify(Text(TestDocuments.DetractionLines)).Type);
    [Fact] public void Classifies_Bank() => Assert.Equal(DocumentType.BankPaymentReceipt, Classifier.Classify(Text(TestDocuments.BankLines)).Type);

    [Fact]
    public void Classifies_Unknown_AndRequiresReview()
    {
        var c = Classifier.Classify(Text(TestDocuments.UnknownLines));
        Assert.Equal(DocumentType.Unknown, c.Type);
        Assert.True(c.RequiresReview);
    }

    [Fact]
    public void Classification_IgnoresFileName_AndHandlesAccents()
    {
        // Solo el contenido cuenta: texto con tildes reales.
        var c = Classifier.Classify("FACTURA ELECTRÓNICA\nRUC: 20521435357\nFecha de emisión: 18/05/2026\nIGV 73.10\nTotal 479.20");
        Assert.Equal(DocumentType.Invoice, c.Type);
    }

    [Fact]
    public void Classification_Contradictory_IsUnknown()
    {
        var c = Classifier.Classify("FACTURA ELECTRONICA\nCONSTANCIA DE DEPOSITO\nPago a proveedores");
        Assert.Equal(DocumentType.Unknown, c.Type);
        Assert.True(c.RequiresReview);
    }

    // --------------------------------------------------- Normalizador
    [Theory]
    [InlineData("FFF1-002791")]
    [InlineData("FFF1-00002791")]
    [InlineData("FFF1-0000002791")]
    [InlineData("fff1 - 2791")]
    public void Normalizer_ProducesCanonicalId(string raw) => Assert.Equal("FFF1-2791", InvoiceIdNormalizer.Normalize(raw));

    [Theory]
    [InlineData("")]
    [InlineData("hola")]
    [InlineData("1234-5")]
    public void Normalizer_RejectsInvalid(string raw) => Assert.Null(InvoiceIdNormalizer.Normalize(raw));

    // --------------------------------------------------- Extracción
    [Fact]
    public void Invoice_ExtractsDatesAmountsAndParties()
    {
        var d = Invoices.Extract(Text(TestDocuments.InvoiceLines)).Data;
        Assert.Equal("20521435357", d.IssuerRuc);
        Assert.Equal("20609793806", d.ReceiverRuc);
        Assert.Equal("FFF1-2791", d.NormalizedId);
        Assert.Equal(new DateOnly(2026, 5, 18), d.IssueDate);
        Assert.Equal(new DateOnly(2026, 6, 2), d.DueDate);
        Assert.Equal("USD", d.Currency);
        Assert.Equal(406.10m, d.Subtotal);
        Assert.Equal(73.10m, d.Igv);
        Assert.Equal(479.20m, d.Total);
        Assert.Equal(10m, d.DetractionPercent);
        Assert.Equal(165.00m, d.DetractionAmount);
        Assert.Equal("Crédito", d.PaymentTerms);
        Assert.Contains("XENTIC", d.IssuerName);
        Assert.Contains("BUILDING SYSTEMS PERU", d.ReceiverName);
        Assert.Contains(d.Lines, l => l.Contains("MICROSOFT AZURE"));
        Assert.Contains("OC-4521", d.PurchaseOrders);
    }

    [Fact]
    public void Invoice_MissingFields_AreNullWithWarnings_NeverInvented()
    {
        var o = Invoices.Extract("FACTURA ELECTRONICA\nDocumento sin datos utiles aqui");
        Assert.Null(o.Data.Total);
        Assert.Null(o.Data.IssueDate);
        Assert.Null(o.Data.Currency);
        Assert.NotEmpty(o.Warnings);
        Assert.Contains(o.Data.ToFields(), f => f.Key == "total" && !f.IsIdentified);
    }

    [Fact]
    public void Detraction_ExtractsFields()
    {
        var d = Detractions.Extract(Text(TestDocuments.DetractionLines)).Data;
        Assert.Equal("308976839", d.ReceiptNumber);
        Assert.Equal("20521435357", d.SupplierRuc);
        Assert.Equal("20609793806", d.AcquirerRuc);
        Assert.Equal("FFF1-2791", d.NormalizedInvoiceId);
        Assert.Equal("202605", d.TaxPeriod);
        Assert.Equal("019", d.GoodOrServiceType);
        Assert.Equal(165.00m, d.Amount);
        Assert.Equal("PEN", d.Currency);
        Assert.Equal(new DateOnly(2026, 7, 3), d.PaymentDate);
        Assert.Equal("7813551742", d.OperationNumber);
    }

    [Fact]
    public void Bank_ExtractsMultipleApplications()
    {
        var o = Banks.Extract(Text(TestDocuments.BankLines));
        var d = o.Data;
        Assert.Equal("BCP", d.Bank);
        Assert.Equal(new DateOnly(2026, 6, 19), d.OperationDate);
        Assert.Equal("USD", d.Currency);
        Assert.Equal(581.91m, d.TotalAmount);
        Assert.Equal(2, d.Applications.Count);
        Assert.Equal(("FFF1-2791", 431.28m), (d.Applications[0].NormalizedReference, d.Applications[0].Amount!.Value));
        Assert.Equal(("FFF1-2874", 150.63m), (d.Applications[1].NormalizedReference, d.Applications[1].Amount!.Value));
        Assert.DoesNotContain(o.Warnings, w => w.Contains("suma"));
    }

    // ---------------------------------------------------- Vinculación
    private static (ProcessedDocument inv, ProcessedDocument det, ProcessedDocument bank) Sample()
    {
        var inv = Doc("factura.pdf", Invoices.Extract(Text(TestDocuments.InvoiceLines)).Data, DocumentType.Invoice);
        var det = Doc("detraccion.pdf", Detractions.Extract(Text(TestDocuments.DetractionLines)).Data, DocumentType.DetractionReceipt);
        var bank = Doc("banco.pdf", Banks.Extract(Text(TestDocuments.BankLines)).Data, DocumentType.BankPaymentReceipt);
        return (inv, det, bank);
    }

    [Fact]
    public void Matching_InvoiceWithDetraction_IsMatched()
    {
        var (inv, det, bank) = Sample();
        var m = Matching.Match([inv, det, bank]);
        var link = Assert.Single(m[det.Id].Links);
        Assert.Equal(MatchStatus.Matched, link.Status);
        Assert.Equal(inv.Id, link.TargetId);
        Assert.Contains(m[inv.Id].Links, l => l.Kind == "Detracción" && l.TargetId == det.Id && l.Status == MatchStatus.Matched);
    }

    [Fact]
    public void Matching_BankApplication431_28_LinksToInvoice_NetOfDetraction()
    {
        var (inv, det, bank) = Sample();
        var m = Matching.Match([inv, det, bank]);
        var link = m[bank.Id].Links.Single(l => l.Reference == "FFF1-2791");
        Assert.Equal(MatchStatus.Matched, link.Status);
        Assert.Equal(431.28m, link.Amount);
        Assert.Equal(inv.Id, link.TargetId);
        Assert.Contains("detracción", link.Reason);
        Assert.Contains(m[inv.Id].Links, l => l.Kind == "Pago bancario" && l.Amount == 431.28m);
    }

    [Fact]
    public void Matching_OtherInvoiceFFF1_2874_IsRecognizedButUnmatched_AndBankIsPartial()
    {
        var (inv, det, bank) = Sample();
        var m = Matching.Match([inv, det, bank]);
        var other = m[bank.Id].Links.Single(l => l.Reference == "FFF1-2874");
        Assert.Equal(MatchStatus.Unmatched, other.Status);
        Assert.Equal(150.63m, other.Amount);
        Assert.Equal(MatchStatus.PartialMatch, m[bank.Id].Status);
    }

    [Fact]
    public void Matching_InvoiceAlone_IsNotReconciled_JustUnmatched()
    {
        var (inv, _, _) = Sample();
        Assert.Equal(MatchStatus.Unmatched, Matching.Match([inv])[inv.Id].Status);
    }

    [Fact]
    public void Matching_CurrenciesAreNeverConverted()
    {
        var (inv, _, _) = Sample();
        var bank = Doc("b.pdf", new BankPaymentData("BCP", "BUILDING SYSTEMS PERU SAC", "XENTIC SAC", null, "PEN", 431.28m, null,
            [new PaymentApplication("FFF1-2791", "FFF1-2791", 431.28m, "PEN")]), DocumentType.BankPaymentReceipt);
        var link = Matching.Match([inv, bank])[bank.Id].Links.Single();
        Assert.Equal(MatchStatus.Unmatched, link.Status);
        Assert.Contains("conversion", link.Reason.Replace("ó", "o"));
    }

    [Fact]
    public void Matching_DetractionWithDifferentRuc_IsNotLinked()
    {
        var (inv, det, _) = Sample();
        var other = Doc("d2.pdf", ((DetractionData)det.Data!) with { SupplierRuc = "20111111111" }, DocumentType.DetractionReceipt);
        Assert.Equal(MatchStatus.Unmatched, Matching.Match([inv, other])[other.Id].Links.Single().Status);
    }

    [Fact]
    public void Matching_DuplicateInvoices_AreAmbiguous()
    {
        var (inv, det, _) = Sample();
        var copy = inv with { Id = Guid.NewGuid() };
        Assert.Equal(MatchStatus.Ambiguous, Matching.Match([inv, copy, det])[det.Id].Status);
    }

    [Fact]
    public void Matching_NamesAlone_NeverLink()
    {
        var (inv, _, _) = Sample();
        var bank = Doc("b.pdf", new BankPaymentData("BCP", "BUILDING SYSTEMS PERU SAC", "XENTIC SAC", null, "USD", 479.20m, null, []),
            DocumentType.BankPaymentReceipt);
        Assert.Equal(MatchStatus.Unmatched, Matching.Match([inv, bank])[bank.Id].Status);
    }
}
