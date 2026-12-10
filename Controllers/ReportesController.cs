using Firebase.Security;
using Firebase.Services;
using Firebase.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Permiso("Reportes.Consultar")]
public class ReportesController : Controller
{
    private readonly Func<DateTime, DateTime, bool, Task<PanelEstadisticas>> obtener;
    public ReportesController(EstadisticasPanel panel) => obtener = panel == null ? null! : panel.Obtener;
    private ReportesController(Func<DateTime, DateTime, bool, Task<PanelEstadisticas>> obtener) => this.obtener = obtener;
    public static ReportesController CrearParaPruebas(Func<DateTime, DateTime, bool, Task<PanelEstadisticas>> obtener) => new(obtener);

    [HttpGet]
    public async Task<IActionResult> Index(DateTime? desde, DateTime? hasta)
    {
        if (!ModelState.IsValid) return BadRequest("Fechas no válidas.");
        var hoy = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneHelper.ArgentinaZone).Date;
        var inicio = (desde ?? new DateTime(hoy.Year, hoy.Month, 1)).Date;
        var fin = (hasta ?? hoy).Date;
        if (inicio > fin || fin == DateTime.MaxValue.Date)
            return BadRequest("La fecha Desde no puede ser posterior a la fecha Hasta.");
        var resultado = await obtener(
            TimeZoneInfo.ConvertTimeToUtc(inicio, TimeZoneHelper.ArgentinaZone),
            TimeZoneInfo.ConvertTimeToUtc(fin.AddDays(1), TimeZoneHelper.ArgentinaZone),
            User.IsInRole("Administrador"));
        if (desde.HasValue && resultado.FechaMinimaDisponible.HasValue && inicio < resultado.FechaMinimaDisponible.Value)
            return BadRequest($"No existen registros anteriores al {resultado.FechaMinimaDisponible.Value:dd/MM/yyyy}.");
        if (!desde.HasValue && resultado.FechaMinimaDisponible.HasValue && inicio < resultado.FechaMinimaDisponible.Value && resultado.FechaMinimaDisponible.Value <= fin)
            inicio = resultado.FechaMinimaDisponible.Value;
        resultado.Desde = inicio;
        resultado.Hasta = fin;
        resultado.HoyArgentina = hoy;
        return View(resultado);
    }
}
