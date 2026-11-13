namespace Spagoszohobook.Models;

public static class DemoData
{
    public static IReadOnlyList<DocumentoViewModel> Documentos { get; } =
    [
        new(1, "Factura_Proveedor_1042.pdf", "PDF", new(2026, 11, 9, 9, 42, 0), "SharePoint (demo)", "Pendiente", "Factura de proveedor pendiente de validación."),
        new(2, "Comprobante_Pago_883.xml", "XML", new(2026, 11, 9, 9, 18, 0), "SharePoint (demo)", "Procesado", "Comprobante XML procesado en el flujo de demostración."),
        new(3, "Lote_Documentos_08.zip", "ZIP", new(2026, 11, 8, 16, 35, 0), "SharePoint (demo)", "Error", "Archivo ZIP con una incidencia simulada de formato."),
        new(4, "Nota_Credito_221.pdf", "PDF", new(2026, 11, 8, 14, 10, 0), "Carga local (demo)", "En procesamiento", "Nota de crédito en procesamiento simulado."),
        new(5, "Factura_Proveedor_1041.pdf", "PDF", new(2026, 11, 7, 11, 25, 0), "SharePoint (demo)", "Detectado", "Documento recién detectado por el flujo de ejemplo."),
        new(6, "Retencion_Septiembre.xml", "XML", new(2026, 11, 6, 8, 5, 0), "Carga local (demo)", "Procesado", "Archivo de retención procesado con fines ilustrativos.")
    ];
}
