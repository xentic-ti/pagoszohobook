using System.IO.Compression;
using System.Text;
using Spagoszohobook.Services.Cobranzas;
using Spagoszohobook.Models;

namespace Spagoszohobook.Tests;

public sealed class FlujoEfectivoReaderTests
{
    [Fact]
    public void VoucherMatchingRequiresOneFileWithMatchingNumber()
    {
        var row = new CobranzaImportada(2, null, "CBME-141026", "00123", "Cliente A", "FFF1-100", "BCP", "USD", 100m, "");
        SharePointDocumentModel File(string name) => new("item", name, ".pdf", 100, DateTimeOffset.UtcNow,
            "https://example.sharepoint.com/" + name, "drive");
        var matched = SharePointCobranzasImportService.MatchVoucher(row, [File("CBME-141026.pdf")]);
        Assert.True(matched.EsValida);
        Assert.Equal("CBME-141026.pdf", matched.VoucherArchivo);
        var decorated = SharePointCobranzasImportService.MatchVoucher(row, [File("BCP_voucher_CBME141026_cliente.pdf")]);
        Assert.True(decorated.EsValida);
        Assert.Equal("BCP_voucher_CBME141026_cliente.pdf", decorated.VoucherArchivo);
        var suggested = SharePointCobranzasImportService.MatchVoucher(row, [File("operacion-00123.pdf")]);
        Assert.False(suggested.EsValida);
        Assert.Null(suggested.VoucherArchivo); // operación demasiado corta para sugerir
        var longOperation = row with { Operacion = "00012345" };
        suggested = SharePointCobranzasImportService.MatchVoucher(longOperation, [File("operacion-00012345.pdf")]);
        Assert.False(suggested.EsValida);
        Assert.Null(suggested.VoucherArchivo);
        var missing = SharePointCobranzasImportService.MatchVoucher(row, []);
        Assert.False(missing.EsValida);
        Assert.Contains("no identificado", missing.Observacion);
        var ambiguous = SharePointCobranzasImportService.MatchVoucher(row,
            [File("CBME-141026.pdf"), File("CBME-141026-copia.pdf")]);
        Assert.False(ambiguous.EsValida);
        Assert.Contains("Varios", ambiguous.Observacion);
    }

    [Fact]
    public void MatchesAgentPdfByInvoiceClientAndDateAndFlagsDuplicates()
    {
        var row = new CobranzaImportada(6, new DateOnly(2026, 10, 7), "CBME-141026", "02251708",
            "SIFRAH BIJOU S.A.C.", "FFF1-3192-33", "BCP", "USD", 5717.29m, "");
        SharePointDocumentModel File(string name) => new(name, name, ".pdf", 100, DateTimeOffset.UtcNow,
            "https://example.sharepoint.com/" + name, "drive");
        var name = "FFF1-3192-33 SIFRAH BIJOU S.A.C. 071026.pdf";
        var matched = SharePointCobranzasImportService.MatchVoucher(row, [File(name)]);
        Assert.True(matched.EsValida);
        Assert.Equal(name, matched.VoucherArchivo);
        Assert.Contains("Factura", matched.Identificacion);
        var ambiguous = SharePointCobranzasImportService.MatchVoucher(row, [File(name), File(name.Replace(".pdf", " (2).pdf"))]);
        Assert.False(ambiguous.EsValida);
        var unidentified = SharePointCobranzasImportService.MatchVoucher(row with { Documento = "FFF1-3XXX" }, [File(name)]);
        Assert.False(unidentified.EsValida);
        Assert.Null(unidentified.VoucherArchivo);
    }

    [Fact]
    public void ReadsProvidedOctoberWorkbookWhenPresent()
    {
        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var path = Path.Combine(repository, "docs", "Tabla_FlujoEfectivo_XENTIC 2026 -muestra octubre.xlsx");
        if (!File.Exists(path)) return; // La muestra local no es requisito para ejecutar las pruebas en otro equipo.
        using var stream = File.OpenRead(path);
        var rows = new FlujoEfectivoReader().Read(stream);
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.True(row.Fila > 1));
    }

    [Fact]
    public void ImportsOnlyCustomerCollectionsAndFlagsIncompleteRows()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "xl/workbook.xml", """
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Tabla_FlujoEfectivoXENTIC" sheetId="1" r:id="rId1" /></sheets></workbook>
                """);
            Write(zip, "xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" /></Relationships>
                """);
            Write(zip, "xl/worksheets/sheet1.xml", """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
                <row r="1"><c r="A1" t="inlineStr"><is><t>Fecha de operación</t></is></c><c r="G1" t="inlineStr"><is><t>Numero de operación</t></is></c><c r="H1" t="inlineStr"><is><t>Cliente/Proveedor</t></is></c><c r="J1" t="inlineStr"><is><t>Número de documento</t></is></c><c r="Q1" t="inlineStr"><is><t>Número de voucher</t></is></c></row>
                <row r="2"><c r="A2"><v>46297</v></c><c r="E2"><v>100.50</v></c><c r="G2" t="inlineStr"><is><t>00123</t></is></c><c r="H2" t="inlineStr"><is><t>Cliente A</t></is></c><c r="J2" t="inlineStr"><is><t>FFF1-100</t></is></c><c r="L2" t="inlineStr"><is><t>Cobranza</t></is></c><c r="Q2" t="inlineStr"><is><t>CBME-1</t></is></c></row>
                <row r="3"><c r="D3"><v>-50</v></c><c r="L3" t="inlineStr"><is><t>Pago proveedor</t></is></c></row>
                <row r="4"><c r="E4"><v>20</v></c><c r="L4" t="inlineStr"><is><t>Cobranza</t></is></c></row>
                </sheetData></worksheet>
                """);
        }
        stream.Position = 0;
        var rows = new FlujoEfectivoReader().Read(stream);
        Assert.Equal(2, rows.Count);
        Assert.Equal("00123", rows[0].Operacion);
        Assert.Equal("USD", rows[0].Moneda);
        Assert.Equal(100.50m, rows[0].Importe);
        Assert.True(rows[0].EsValida);
        Assert.False(rows[1].EsValida);
        Assert.Contains("Falta cliente", rows[1].Observacion);
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
