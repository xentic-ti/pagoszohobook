using Microsoft.AspNetCore.Mvc;
using Spagoszohobook.Models;

namespace Spagoszohobook.Controllers;

public class HistorialController : Controller
{
    public IActionResult Index() => View(new List<EventoHistorialViewModel>
    {
        new(new(2026, 11, 9, 9, 42, 0), "Documentos", "Detección", "Ejemplo", "Se identificó Factura_Proveedor_1042.pdf en el conjunto de demostración."),
        new(new(2026, 11, 9, 9, 20, 0), "Procesamiento", "Validación", "Ejemplo", "Validación simulada de Comprobante_Pago_883.xml."),
        new(new(2026, 11, 8, 16, 36, 0), "Documentos", "Lectura", "Error simulado", "El archivo ZIP de demostración presenta un formato no reconocido."),
        new(new(2026, 11, 8, 14, 10, 0), "Procesamiento", "Inicio", "Ejemplo", "Inicio de procesamiento local simulado.")
    });
}
