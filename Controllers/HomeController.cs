using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Spagoszohobook.Models;

namespace Spagoszohobook.Controllers;

public class HomeController : Controller
{
    public IActionResult Index()
    {
        var documentos = DemoData.Documentos;
        return View(new DashboardViewModel
        {
            Recibidos = documentos.Count,
            Pendientes = documentos.Count(x => x.Estado is "Pendiente" or "Detectado" or "En procesamiento"),
            Procesados = documentos.Count(x => x.Estado == "Procesado"),
            Errores = documentos.Count(x => x.Estado == "Error"),
            UltimosDocumentos = documentos.OrderByDescending(x => x.FechaRecepcion).Take(5).ToList()
        });
    }

    public IActionResult Privacy()
    {
        return View();
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
