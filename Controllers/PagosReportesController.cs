using Firebase.Security;
using Firebase.Models;
using Firebase.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Permiso("PagosReportes.Consultar")]
public class PagosReportesController : Controller
{
    private readonly HistorialPagosService service;
    public PagosReportesController(HistorialPagosService service) => this.service = service;

    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] FiltrosHistorialPagos filtros)
    {
        if (!ModelState.IsValid || filtros.Desde?.Date > filtros.Hasta?.Date || filtros.Hasta?.Date == DateTime.MaxValue.Date ||
            filtros.MontoMinimo < 0 || filtros.MontoMaximo < 0 || filtros.MontoMinimo > filtros.MontoMaximo)
            return BadRequest("Filtros no válidos.");
        return View(await service.Obtener(filtros));
    }
}
