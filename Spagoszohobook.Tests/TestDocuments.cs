using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Spagoszohobook.Tests;

/// <summary>
/// PDF de prueba generados localmente. Reproducen los datos de referencia de la Fase 4, pero el motor NO los conoce:
/// solo existen aquí, como entrada de pruebas.
/// </summary>
public static class TestDocuments
{
    public static byte[] Pdf(params string[] lines)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 842);
        var y = 800d;
        foreach (var line in lines)
        {
            if (line.Length > 0) page.AddText(line, 10, new PdfPoint(30, y), font);
            y -= 16;
        }
        return builder.Build();
    }

    public static byte[] EmptyPagePdf()
    {
        var builder = new PdfDocumentBuilder();
        builder.AddPage(595, 842);
        return builder.Build();
    }

    public static readonly string[] InvoiceLines =
    [
        "XENTIC S.A.C.", "RUC: 20521435357", "FACTURA ELECTRONICA", "FFF1-002791",
        "Fecha de Emision: 18/05/2026", "Fecha de Vencimiento: 02/06/2026",
        "Senor(es): BUILDING SYSTEMS PERU S.A.C.", "RUC: 20609793806",
        "Moneda: DOLARES AMERICANOS", "Forma de pago: Credito",
        "Descripcion", "Suscripcion Microsoft Azure abril 2026",
        "Op. Gravada: USD 406.10", "IGV (18%): USD 73.10", "Importe Total: USD 479.20",
        "Operacion sujeta al Sistema de Pago de Obligaciones Tributarias",
        "Detraccion 10% S/ 165.00", "Orden de compra: OC-4521"
    ];

    public static readonly string[] DetractionLines =
    [
        "CONSTANCIA DE DEPOSITO", "SISTEMA DE PAGO DE OBLIGACIONES TRIBUTARIAS",
        "Numero de constancia: 308976839",
        "Proveedor: XENTIC S.A.C. RUC 20521435357",
        "Adquiriente: BUILDING SYSTEMS PERU S.A.C. RUC 20609793806",
        "Tipo de operacion: 01 Venta de bienes o prestacion de servicios",
        "Tipo de bien o servicio: 019", "Comprobante: FFF1-00002791",
        "Periodo tributario: 202605", "Monto deposito: S/ 165.00",
        "Fecha de pago: 03/07/2026", "Numero de operacion: 7813551742"
    ];

    public static readonly string[] BankLines =
    [
        "BCP Telecredito", "Pago a proveedores", "Fecha de operacion: 19/06/2026",
        "Ordenante: BUILDING SYSTEMS PERU SAC", "Beneficiario: XENTIC SAC", "Moneda: USD",
        "FFF1-0000002791 USD 431.28", "FFF1-0000002874 USD 150.63",
        "Monto total abonado: USD 581.91"
    ];

    public static readonly string[] UnknownLines =
    [
        "Menu del dia", "Ensalada mixta", "Postre de la casa", "Gracias por su visita"
    ];
}
