using Firebase.Security;
using Firebase.Services;
using Firebase.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Permiso("Reportes.Consultar")]
public class ReportesController : Controller
{
    private readonly EstadisticasPanel panel;
    public ReportesController(EstadisticasPanel panel) => this.panel = panel;

    [HttpGet]
    public async Task<IActionResult> Index(DateTime? desde, DateTime? hasta)
    {
        if (!ModelState.IsValid) return BadRequest("Fechas no válidas.");
        var hoy = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneHelper.ArgentinaZone).Date;
        var inicio = (desde ?? hoy.AddDays(-29)).Date;
        var fin = (hasta ?? hoy).Date;
        if (inicio > fin || fin == DateTime.MaxValue.Date)
            return BadRequest("La fecha Desde no puede ser posterior a la fecha Hasta.");
        var resultado = await panel.Obtener(
            TimeZoneInfo.ConvertTimeToUtc(inicio, TimeZoneHelper.ArgentinaZone),
            TimeZoneInfo.ConvertTimeToUtc(fin.AddDays(1), TimeZoneHelper.ArgentinaZone));
        resultado.Desde = inicio;
        resultado.Hasta = fin;
        return View(resultado);
    }
}
