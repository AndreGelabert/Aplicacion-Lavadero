using Firebase.Services;
using Firebase.Models;
using Firebase.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

/// <summary>
/// Controlador para la gestión de configuración del sistema.
/// Solo accesible para administradores.
/// </summary>
[Authorize]
public class ConfiguracionController : Controller
{
    #region Dependencias
    private readonly ConfiguracionService _configuracionService;
    private readonly IAuditWriter _auditService;
    private readonly ComprasService? _comprasService;

    /// <summary>
    /// Crea una nueva instancia del controlador de configuración.
    /// </summary>
    /// <param name="configuracionService">Servicio de configuración.</param>
    /// <param name="auditService">Servicio de auditoría.</param>
    public ConfiguracionController(
        ConfiguracionService configuracionService,
        IAuditWriter auditService,
        ComprasService? comprasService = null)
    {
        _configuracionService = configuracionService;
        _auditService = auditService;
        _comprasService = comprasService;
    }
    #endregion

    #region Vistas Principales

    /// <summary>
    /// Página principal de configuración del sistema.
    /// </summary>
    /// <returns>Vista con la configuración actual.</returns>
    [HttpGet]
    [Permiso("Configuracion.Consultar")]
    public async Task<IActionResult> Index()
    {
        try
        {
            var configuracion = await _configuracionService.ObtenerConfiguracion();
            if (User.TienePermiso("Insumos.Modificar") && _comprasService != null)
            {
                try { ViewBag.DirectivaReabastecimiento = await _comprasService.ObtenerDirectiva(); }
                catch (Exception ex) { TempData["ErrorMessage"] = $"Error al cargar la directiva de reabastecimiento: {ex.Message}"; }
            }
            return View(configuracion);
        }
        catch (Exception ex)
        {
            TempData["ErrorMessage"] = $"Error al cargar la configuración: {ex.Message}";
            return View(new Configuracion());
        }
    }

    #endregion

    #region Operaciones de Actualización

    /// <summary>
    /// Actualiza la configuración del sistema.
    /// </summary>
    /// <param name="configuracion">Modelo de configuración a actualizar.</param>
    /// <param name="HorariosOperacion">Horarios de operación opcionales.</param>
    /// <returns>Redirección a Index tras actualizar.</returns>
    private async Task CargarDirectivaSiAplica()
    {
        if (User.TienePermiso("Insumos.Modificar") && _comprasService != null)
        {
            try { ViewBag.DirectivaReabastecimiento = await _comprasService.ObtenerDirectiva(); }
            catch { }
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Permiso("Configuracion.Modificar")]
    public async Task<IActionResult> Actualizar(
        Configuracion configuracion,
        Dictionary<string, string>? HorariosOperacion,
        string? ModoEmision = null,
        string? PlantillaEmail = null,
        string? AsuntoCotizacion = null,
        string? CuerpoCotizacion = null,
        string? AsuntoOrden = null,
        string? CuerpoOrden = null)
    {
        try
        {
            // Si se enviaron horarios personalizados, usarlos
            if (HorariosOperacion != null && HorariosOperacion.Count > 0)
            {
                configuracion.HorariosOperacion = HorariosOperacion;
            }

            // Validar modelo
            if (!ModelState.IsValid)
            {
                await CargarDirectivaSiAplica();
                TempData["ErrorMessage"] = "Por favor, corrija los errores en el formulario.";
                return View("Index", configuracion);
            }

            // Validar que PaquetesDescuentoStep sea >= 5
            if (configuracion.PaquetesDescuentoStep < 5)
            {
                await CargarDirectivaSiAplica();
                ModelState.AddModelError("PaquetesDescuentoStep", "El paso de descuento debe ser al menos 5%");
                TempData["ErrorMessage"] = "El paso de descuento debe ser al menos 5%";
                return View("Index", configuracion);
            }

            if (User.TienePermiso("Insumos.Modificar") && _comprasService != null && Request.Form.ContainsKey("ModoEmision"))
            {
                var existenteDirectiva = await _comprasService.ObtenerDirectiva();
                var directiva = new DirectivaReabastecimiento
                {
                    Id = existenteDirectiva.Id,
                    ModoEmision = string.IsNullOrWhiteSpace(ModoEmision) ? existenteDirectiva.ModoEmision : ModoEmision,
                    PlantillaEmail = Request.Form.ContainsKey("PlantillaEmail") ? (PlantillaEmail ?? string.Empty) : existenteDirectiva.PlantillaEmail,
                    AsuntoCotizacion = Request.Form.ContainsKey("AsuntoCotizacion") ? (AsuntoCotizacion ?? string.Empty) : existenteDirectiva.AsuntoCotizacion,
                    CuerpoCotizacion = Request.Form.ContainsKey("CuerpoCotizacion") ? (CuerpoCotizacion ?? string.Empty) : existenteDirectiva.CuerpoCotizacion,
                    AsuntoOrden = Request.Form.ContainsKey("AsuntoOrden") ? (AsuntoOrden ?? string.Empty) : existenteDirectiva.AsuntoOrden,
                    CuerpoOrden = Request.Form.ContainsKey("CuerpoOrden") ? (CuerpoOrden ?? string.Empty) : existenteDirectiva.CuerpoOrden
                };
                var resDirectiva = await _comprasService.GuardarDirectiva(directiva);
                if (!resDirectiva.EsExitoso)
                {
                    ViewBag.DirectivaReabastecimiento = directiva;
                    TempData["ErrorMessage"] = resDirectiva.MensajeError;
                    return View("Index", configuracion);
                }
            }

            var existente = await _configuracionService.ObtenerConfiguracion();
            // Estos parámetros no forman parte del formulario de configuración.
            configuracion.TiempoNotificacionMinutos = existente.TiempoNotificacionMinutos;
            configuracion.TiempoToleranciaMinutos = existente.TiempoToleranciaMinutos;
            configuracion.IntervaloPreguntas = existente.IntervaloPreguntas;
            var userEmail = User.FindFirstValue(ClaimTypes.Email) ?? "Desconocido";
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            await _configuracionService.ActualizarConfiguracion(configuracion, userEmail, userId,
                !ModelState.ContainsKey(nameof(Configuracion.ConsiderarEmpleadosActivos)),
                !ModelState.ContainsKey(nameof(Configuracion.EmpleadosMaximosPorLavado)),
                !ModelState.ContainsKey(nameof(Configuracion.IntervaloInicioTurnosMinutos)),
                !ModelState.ContainsKey(nameof(Configuracion.RespuestaOfertaAdelantoMinutos)),
                !ModelState.ContainsKey(nameof(Configuracion.ToleranciaLlegadaTurnosMinutos)),
                !ModelState.ContainsKey(nameof(Configuracion.MargenTiempoInicioTurnoMinutos)),
                !ModelState.ContainsKey(nameof(Configuracion.DiasMaximosAnticipacionTurno)),
                !ModelState.ContainsKey(nameof(Configuracion.MargenDuracionMaximaLavadoMinutos)));

            TempData["SuccessMessage"] = "Configuración actualizada correctamente.";
            return RedirectToAction("Index");
        }
        catch (ArgumentException ex)
        {
            await CargarDirectivaSiAplica();
            // Errores de validación específicos
            TempData["ErrorMessage"] = $"Error de validación: {ex.Message}";
            return View("Index", configuracion);
        }
        catch (Exception ex)
        {
            await CargarDirectivaSiAplica();
            TempData["ErrorMessage"] = $"Error al actualizar la configuración: {ex.Message}";
            return View("Index", configuracion);
        }
    }

    #endregion
}
