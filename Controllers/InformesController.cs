using Firebase.Models;
using Firebase.Services;
using Firebase.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;

[Authorize(Roles = "Administrador")]
public class InformesController : Controller
{
    private readonly InformesService informes;
    private readonly IDataProtectionProvider? proteccion;
    private readonly ExportacionInformesService? exportacion;
    private readonly ILogger<InformesController>? logger;
    public InformesController(InformesService informes, IDataProtectionProvider? proteccion = null, ExportacionInformesService? exportacion = null, ILogger<InformesController>? logger = null)
    {
        this.informes = informes;
        this.proteccion = proteccion;
        this.exportacion = exportacion;
        this.logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? tipo, DateTime? desde, DateTime? hasta)
    {
        tipo ??= "consumo";
        if (tipo != "consumo" && tipo != "inventario" && tipo != "desvios" && tipo != "lavados" && tipo != "visitas" && tipo != "pagos" && tipo != "agenda" && tipo != "demanda") return BadRequest("Tipo de informe no válido.");
        if (!ModelState.IsValid) return BadRequest("Rango de fechas no válido.");
        var hoy = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneHelper.ArgentinaZone).Date;
        var inicio = (desde ?? hoy.AddDays(-29)).Date;
        var fin = (hasta ?? hoy).Date;
        if (inicio > fin || fin == DateTime.MaxValue.Date) return BadRequest("Rango de fechas no válido.");
        var resultado = await informes.Obtener(tipo,
            TimeZoneInfo.ConvertTimeToUtc(inicio, TimeZoneHelper.ArgentinaZone),
            TimeZoneInfo.ConvertTimeToUtc(fin.AddDays(1), TimeZoneHelper.ArgentinaZone));
        resultado.Desde = inicio;
        resultado.Hasta = fin;
        if (proteccion != null)
        {
            var identidad = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrWhiteSpace(identidad))
                resultado.ExportacionToken = proteccion.CreateProtector("Informes.Exportacion", identidad).ToTimeLimitedDataProtector().Protect(JsonSerializer.Serialize(resultado), TimeSpan.FromMinutes(20));
        }
        return View(resultado);
    }

    [HttpPost]
    [RequestFormLimits(ValueLengthLimit = 16 * 1024 * 1024)]
    [ValidateAntiForgeryToken]
    public IActionResult Exportar(string? token, string? formato)
    {
        var identidad = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(identidad)) return Forbid();
        if (formato != "pdf" && formato != "excel") return BadRequest("Formato no válido.");
        if (string.IsNullOrEmpty(token)) return BadRequest("Genere una vista previa antes de exportar.");
        try
        {
            var json = proteccion!.CreateProtector("Informes.Exportacion", identidad).ToTimeLimitedDataProtector().Unprotect(token);
            var informe = JsonSerializer.Deserialize<InformeVista>(json) ?? throw new InvalidOperationException();
            var bytes = exportacion!.Generar(informe, formato);
            return File(bytes, formato == "pdf" ? "application/pdf" : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"informe-{(informe.Tipo == "desvios" ? "justificaciones-de-consumo" : informe.Tipo)}.{(formato == "pdf" ? "pdf" : "xlsx")}");
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return BadRequest("La vista previa venció o no es válida. Genérela nuevamente.");
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Error al exportar informe");
            return StatusCode(500, "No se pudo generar el archivo. Intente nuevamente.");
        }
    }
}
