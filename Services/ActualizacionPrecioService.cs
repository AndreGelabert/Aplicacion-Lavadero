using System.Globalization;
using Firebase.Models;
using Firebase.Utils;
using Google.Cloud.Firestore;

namespace Firebase.Services;

/// <summary>
/// Gestiona las actualizaciones de precios individuales y masivas (inmediatas y programadas)
/// cubriendo CU-031 (precio futuro), CU-111, CU-112 y CU-113.
/// </summary>
public sealed class ActualizacionPrecioService
{
    private const string COLLECTION_NAME = "actualizacionesProgramadas";
    private const string SERVICIOS_COLLECTION = "servicios";

    private readonly FirestoreDb _firestore;
    private readonly ServicioService _servicioService;
    private readonly IAuditWriter _auditWriter;

    public ActualizacionPrecioService(
        FirestoreDb firestore,
        ServicioService servicioService,
        IAuditWriter auditWriter)
    {
        _firestore = firestore ?? throw new ArgumentNullException(nameof(firestore));
        _servicioService = servicioService ?? throw new ArgumentNullException(nameof(servicioService));
        _auditWriter = auditWriter ?? throw new ArgumentNullException(nameof(auditWriter));
    }

    /// <summary>
    /// Convierte fecha (yyyy-MM-dd) y hora opcional (HH:mm, por defecto 00:00) en zona horaria Argentina a UTC.
    /// </summary>
    public static bool TryConvertirFechaHoraArgentinaAUtc(
        string? fechaStr,
        string? horaStr,
        out DateTime fechaUtc,
        out string error)
    {
        fechaUtc = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(fechaStr))
        {
            error = "Debe indicar la fecha de vigencia.";
            return false;
        }

        if (!DateOnly.TryParseExact(fechaStr.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fecha))
        {
            error = "La fecha de vigencia no tiene un formato válido.";
            return false;
        }

        var horaNormalizada = string.IsNullOrWhiteSpace(horaStr) ? "00:00" : horaStr.Trim();
        if (!TimeOnly.TryParseExact(horaNormalizada, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var hora) &&
            !TimeOnly.TryParseExact(horaNormalizada, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out hora))
        {
            error = "La hora de vigencia no tiene un formato válido (HH:mm).";
            return false;
        }

        var localUnspecified = fecha.ToDateTime(hora, DateTimeKind.Unspecified);
        if (TimeZoneHelper.ArgentinaZone.IsInvalidTime(localUnspecified))
        {
            error = "La fecha y hora ingresadas no son válidas en la zona horaria del sistema.";
            return false;
        }

        fechaUtc = TimeZoneInfo.ConvertTimeToUtc(localUnspecified, TimeZoneHelper.ArgentinaZone);
        return true;
    }

    /// <summary>
    /// Calcula en memoria los nuevos precios proyectados para una actualización masiva (CU-111).
    /// </summary>
    public static ResultadoPrevisualizacionMasiva CalcularProyeccionMasiva(
        IEnumerable<Servicio> servicios,
        ActualizacionMasivaRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var alcance = request.CriterioAlcance?.Trim() ?? string.Empty;
        if (alcance is not ("Todos" or "TipoVehiculo" or "TipoServicio"))
            return new(false, "El criterio de alcance seleccionado no es válido.", Array.Empty<DetallePrecioServicio>());

        if (alcance != "Todos" && string.IsNullOrWhiteSpace(request.ValorCriterio))
            return new(false, "Debe seleccionar un valor para el criterio de alcance elegido.", Array.Empty<DetallePrecioServicio>());

        var tipoValor = request.TipoValor?.Trim() ?? string.Empty;
        if (tipoValor is not ("Porcentaje" or "MontoFijo"))
            return new(false, "El tipo de ajuste debe ser Porcentaje o MontoFijo.", Array.Empty<DetallePrecioServicio>());

        if (request.FactorAjuste == 0)
            return new(false, "El factor de ajuste debe ser distinto de cero.", Array.Empty<DetallePrecioServicio>());

        var filtrados = (servicios ?? Enumerable.Empty<Servicio>())
            .Where(s => s != null && string.Equals(s.Estado, "Activo", StringComparison.OrdinalIgnoreCase))
            .Where(s => alcance switch
            {
                "Todos" => true,
                "TipoVehiculo" => string.Equals(s.TipoVehiculo?.Trim(), request.ValorCriterio!.Trim(), StringComparison.OrdinalIgnoreCase),
                "TipoServicio" => string.Equals(s.Tipo?.Trim(), request.ValorCriterio!.Trim(), StringComparison.OrdinalIgnoreCase),
                _ => false
            })
            .OrderBy(s => s.Nombre, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.TipoVehiculo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (filtrados.Count == 0)
            return new(false, "No existen servicios activos que coincidan con el criterio de alcance seleccionado.", Array.Empty<DetallePrecioServicio>());

        var detalles = new List<DetallePrecioServicio>(filtrados.Count);
        var negativos = new List<string>();

        foreach (var s in filtrados)
        {
            var nuevoPrecio = tipoValor == "Porcentaje"
                ? Math.Round(s.Precio * (1m + request.FactorAjuste / 100m), 2, MidpointRounding.AwayFromZero)
                : Math.Round(s.Precio + request.FactorAjuste, 2, MidpointRounding.AwayFromZero);

            if (nuevoPrecio < 0)
            {
                negativos.Add($"{s.Nombre} ({s.TipoVehiculo})");
                continue;
            }

            detalles.Add(new DetallePrecioServicio
            {
                ServicioId = s.Id,
                ServicioNombre = s.Nombre,
                TipoServicio = s.Tipo,
                TipoVehiculo = s.TipoVehiculo,
                PrecioAnterior = s.Precio,
                PrecioNuevo = nuevoPrecio
            });
        }

        if (negativos.Count > 0)
        {
            return new(false,
                $"El ajuste dejaría precios negativos en: {string.Join(", ", negativos.Take(5))}{(negativos.Count > 5 ? "..." : "")}.",
                Array.Empty<DetallePrecioServicio>());
        }

        if (detalles.All(d => d.PrecioAnterior == d.PrecioNuevo))
            return new(false, "El ajuste no produce cambios de precio en los servicios seleccionados.", Array.Empty<DetallePrecioServicio>());

        return new(true, null, detalles);
    }

    /// <summary>
    /// Crea una actualización programada individual para el precio de un servicio (CU-031).
    /// </summary>
    public async Task<ActualizacionPrecio> ProgramarIndividualAsync(
        Servicio servicioActual,
        string nombreServicioActualizado,
        decimal nuevoPrecio,
        DateTime fechaVigenciaUtc,
        string userId,
        string userEmail,
        DateTime? ahoraUtc = null)
    {
        ArgumentNullException.ThrowIfNull(servicioActual);

        var now = ahoraUtc ?? DateTime.UtcNow;
        if (nuevoPrecio < 0)
            throw new ArgumentException("El precio debe ser igual o mayor a 0.", nameof(nuevoPrecio));
        if (nuevoPrecio == servicioActual.Precio)
            throw new ArgumentException("El nuevo precio programado debe ser diferente al precio actual del servicio.", nameof(nuevoPrecio));
        if (fechaVigenciaUtc <= now)
            throw new ArgumentException("La fecha de vigencia debe ser futura.", nameof(fechaVigenciaUtc));

        var docRef = _firestore.Collection(COLLECTION_NAME).Document();
        var detalle = new DetallePrecioServicio
        {
            ServicioId = servicioActual.Id,
            ServicioNombre = string.IsNullOrWhiteSpace(nombreServicioActualizado) ? servicioActual.Nombre : nombreServicioActualizado,
            TipoServicio = servicioActual.Tipo,
            TipoVehiculo = servicioActual.TipoVehiculo,
            PrecioAnterior = servicioActual.Precio,
            PrecioNuevo = nuevoPrecio
        };

        var actualizacion = new ActualizacionPrecio
        {
            Id = docRef.Id,
            TipoAjuste = "Individual",
            CriterioAlcance = "Individual",
            ValorCriterio = servicioActual.Id,
            TipoValor = "Fijo",
            FactorAjuste = nuevoPrecio,
            FechaVigencia = fechaVigenciaUtc,
            Estado = "Pendiente",
            ServiciosAfectadosIds = new List<string> { servicioActual.Id },
            ServiciosDetalle = new List<DetallePrecioServicio> { detalle },
            FechaCreacion = now,
            CreadoPor = userId ?? string.Empty,
            CreadoPorEmail = userEmail ?? string.Empty
        };

        await docRef.SetAsync(actualizacion);

        await _auditWriter.LogEvent(
            userId ?? string.Empty,
            userEmail ?? string.Empty,
            "Programacion Precio Servicio",
            actualizacion.Id,
            "ActualizacionPrecio",
            new Dictionary<string, string>(),
            AuditCampos.CapturarActualizacionPrecio(actualizacion),
            $"{detalle.ServicioNombre} ({detalle.TipoVehiculo})");

        return actualizacion;
    }

    /// <summary>
    /// Calcula la vista previa de una actualización masiva sin persistir cambios (CU-111).
    /// </summary>
    public async Task<ResultadoPrevisualizacionMasiva> PrevisualizarMasivaAsync(ActualizacionMasivaRequest request)
    {
        var activos = await ObtenerServiciosActivosAsync();
        return CalcularProyeccionMasiva(activos, request);
    }

    /// <summary>
    /// Ejecuta una actualización masiva de precios de forma inmediata o programada (CU-111).
    /// </summary>
    public async Task<ResultadoActualizacionMasiva> EjecutarActualizacionMasivaAsync(
        ActualizacionMasivaRequest request,
        string userId,
        string userEmail,
        DateTime? ahoraUtc = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = ahoraUtc ?? DateTime.UtcNow;

        var activos = await ObtenerServiciosActivosAsync();
        var proyeccion = CalcularProyeccionMasiva(activos, request);
        if (!proyeccion.EsExitoso)
            return new(false, proyeccion.Error ?? "No se pudo calcular el ajuste masivo.", false, null, 0);

        var detalles = proyeccion.Detalles.ToList();

        if (request.Programar)
        {
            if (!TryConvertirFechaHoraArgentinaAUtc(request.FechaVigencia, request.HoraVigencia, out var fechaVigenciaUtc, out var errorFecha))
                return new(false, errorFecha, false, null, 0);

            if (fechaVigenciaUtc <= now)
                return new(false, "La fecha y hora de vigencia deben ser futuras.", false, null, 0);

            var docRef = _firestore.Collection(COLLECTION_NAME).Document();
            var actualizacion = new ActualizacionPrecio
            {
                Id = docRef.Id,
                TipoAjuste = "Masivo",
                CriterioAlcance = request.CriterioAlcance.Trim(),
                ValorCriterio = string.IsNullOrWhiteSpace(request.ValorCriterio) ? null : request.ValorCriterio.Trim(),
                TipoValor = request.TipoValor.Trim(),
                FactorAjuste = request.FactorAjuste,
                FechaVigencia = fechaVigenciaUtc,
                Estado = "Pendiente",
                ServiciosAfectadosIds = detalles.Select(d => d.ServicioId).ToList(),
                ServiciosDetalle = detalles,
                FechaCreacion = now,
                CreadoPor = userId ?? string.Empty,
                CreadoPorEmail = userEmail ?? string.Empty
            };

            await docRef.SetAsync(actualizacion);

            await _auditWriter.LogEvent(
                userId ?? string.Empty,
                userEmail ?? string.Empty,
                "Programacion Ajuste Precios",
                actualizacion.Id,
                "ActualizacionPrecio",
                new Dictionary<string, string>(),
                AuditCampos.CapturarActualizacionPrecio(actualizacion),
                $"Ajuste masivo ({detalles.Count} servicios)");

            return new(true,
                $"Actualización masiva programada para el {TimeZoneHelper.FormatearFechaHoraApp(fechaVigenciaUtc)} ({detalles.Count} servicios).",
                true,
                actualizacion.Id,
                detalles.Count);
        }

        // Aplicación inmediata en transacción.
        // shortcut: Firestore transaction limit is 500 writes, upgrade to chunked batches if catalog exceeds 450 services.
        var antesDict = new Dictionary<string, string>();
        var despuesDict = new Dictionary<string, string>();

        await _firestore.RunTransactionAsync(async tx =>
        {
            var refs = detalles.Select(d => _firestore.Collection(SERVICIOS_COLLECTION).Document(d.ServicioId)).ToList();
            var lecturas = new Dictionary<string, DocumentSnapshot>(StringComparer.Ordinal);
            foreach (var r in refs)
            {
                lecturas[r.Id] = await tx.GetSnapshotAsync(r);
            }

            foreach (var d in detalles)
            {
                if (!lecturas.TryGetValue(d.ServicioId, out var snap) || !snap.Exists)
                    continue;

                var estado = snap.TryGetValue<string>("Estado", out var est) ? est : "Inactivo";
                if (!string.Equals(estado, "Activo", StringComparison.OrdinalIgnoreCase))
                    continue;

                var precioActual = snap.TryGetValue<double>("Precio", out var p) ? Convert.ToDecimal(p) : d.PrecioAnterior;
                antesDict[$"{d.ServicioNombre} ({d.TipoVehiculo})"] = precioActual.ToString(CultureInfo.InvariantCulture);
                despuesDict[$"{d.ServicioNombre} ({d.TipoVehiculo})"] = d.PrecioNuevo.ToString(CultureInfo.InvariantCulture);

                tx.Update(snap.Reference, new Dictionary<string, object>
                {
                    ["Precio"] = (double)d.PrecioNuevo
                });
            }
        });

        await _auditWriter.LogEvent(
            userId ?? string.Empty,
            userEmail ?? string.Empty,
            "Ajuste Masivo Precios Inmediato",
            "masivo",
            "Servicio",
            antesDict,
            despuesDict,
            $"Ajuste masivo inmediato ({despuesDict.Count} servicios)");

        return new(true,
            $"Se actualizaron los precios de {despuesDict.Count} servicio(s) correctamente.",
            false,
            null,
            despuesDict.Count);
    }

    /// <summary>
    /// Aplica todas las programaciones pendientes cuya fecha de vigencia ya venció (CU-112).
    /// </summary>
    public async Task<ResultadoAplicacionProgramada> AplicarActualizacionesProgramadasAsync(
        DateTime ahoraUtc,
        CancellationToken cancellationToken = default)
    {
        var snapPendientes = await _firestore.Collection(COLLECTION_NAME)
            .WhereEqualTo("Estado", "Pendiente")
            .GetSnapshotAsync(cancellationToken);

        var vencidas = snapPendientes.Documents
            .Select(d => d.ConvertTo<ActualizacionPrecio>())
            .Where(a => a.FechaVigencia.ToUniversalTime() <= ahoraUtc)
            .OrderBy(a => a.FechaVigencia)
            .ThenBy(a => a.FechaCreacion)
            .ToList();

        int programacionesAplicadas = 0;
        int serviciosActualizados = 0;
        int serviciosOmitidos = 0;

        foreach (var prog in vencidas)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var docRef = _firestore.Collection(COLLECTION_NAME).Document(prog.Id);
            ActualizacionPrecio? antes = null;
            ActualizacionPrecio? despues = null;
            int aplicadosEste = 0;
            int omitidosEste = 0;

            var aplicada = await _firestore.RunTransactionAsync(async tx =>
            {
                var actualSnap = await tx.GetSnapshotAsync(docRef);
                if (!actualSnap.Exists) return false;

                var actual = actualSnap.ConvertTo<ActualizacionPrecio>();
                if (!string.Equals(actual.Estado, "Pendiente", StringComparison.Ordinal))
                    return false;

                antes = actualSnap.ConvertTo<ActualizacionPrecio>();
                var detalles = actual.ServiciosDetalle ?? new List<DetallePrecioServicio>();

                var serviciosDocs = new Dictionary<string, DocumentSnapshot>(StringComparer.Ordinal);
                foreach (var d in detalles)
                {
                    if (string.IsNullOrWhiteSpace(d.ServicioId) || serviciosDocs.ContainsKey(d.ServicioId))
                        continue;
                    var sRef = _firestore.Collection(SERVICIOS_COLLECTION).Document(d.ServicioId);
                    serviciosDocs[d.ServicioId] = await tx.GetSnapshotAsync(sRef);
                }

                aplicadosEste = 0;
                omitidosEste = 0;

                foreach (var d in detalles)
                {
                    if (!serviciosDocs.TryGetValue(d.ServicioId, out var sSnap) || !sSnap.Exists)
                    {
                        omitidosEste++;
                        continue;
                    }

                    var estadoServicio = sSnap.TryGetValue<string>("Estado", out var est) ? est : "Inactivo";
                    if (!string.Equals(estadoServicio, "Activo", StringComparison.OrdinalIgnoreCase))
                    {
                        omitidosEste++;
                        continue;
                    }

                    tx.Update(sSnap.Reference, new Dictionary<string, object>
                    {
                        ["Precio"] = (double)d.PrecioNuevo
                    });
                    aplicadosEste++;
                }

                tx.Update(docRef, new Dictionary<string, object>
                {
                    ["Estado"] = "Aplicado",
                    ["FechaAplicacion"] = ahoraUtc,
                    ["ServiciosAplicadosCount"] = aplicadosEste,
                    ["ServiciosOmitidosCount"] = omitidosEste
                });

                despues = new ActualizacionPrecio
                {
                    Id = actual.Id,
                    TipoAjuste = actual.TipoAjuste,
                    CriterioAlcance = actual.CriterioAlcance,
                    ValorCriterio = actual.ValorCriterio,
                    TipoValor = actual.TipoValor,
                    FactorAjuste = actual.FactorAjuste,
                    FechaVigencia = actual.FechaVigencia,
                    Estado = "Aplicado",
                    ServiciosAfectadosIds = actual.ServiciosAfectadosIds,
                    ServiciosDetalle = actual.ServiciosDetalle,
                    FechaCreacion = actual.FechaCreacion,
                    CreadoPor = actual.CreadoPor,
                    CreadoPorEmail = actual.CreadoPorEmail,
                    FechaAplicacion = ahoraUtc,
                    ServiciosAplicadosCount = aplicadosEste,
                    ServiciosOmitidosCount = omitidosEste
                };

                return true;
            });

            if (aplicada && despues != null)
            {
                programacionesAplicadas++;
                serviciosActualizados += aplicadosEste;
                serviciosOmitidos += omitidosEste;

                var nombreHist = despues.TipoAjuste == "Individual" && despues.ServiciosDetalle.Count > 0
                    ? $"{despues.ServiciosDetalle[0].ServicioNombre} ({despues.ServiciosDetalle[0].TipoVehiculo})"
                    : $"Ajuste masivo ({aplicadosEste} aplicados)";

                await _auditWriter.LogEvent(
                    "Sistema",
                    "Sistema",
                    "Aplicacion Automatica Precios Programados",
                    prog.Id,
                    "ActualizacionPrecio",
                    AuditCampos.CapturarActualizacionPrecio(antes),
                    AuditCampos.CapturarActualizacionPrecio(despues),
                    nombreHist);
            }
        }

        return new(programacionesAplicadas, serviciosActualizados, serviciosOmitidos);
    }

    /// <summary>
    /// Obtiene las programaciones de precios pendientes ordenadas por fecha de vigencia (CU-113).
    /// </summary>
    public async Task<List<ActualizacionPrecio>> ObtenerPendientesAsync()
    {
        var snap = await _firestore.Collection(COLLECTION_NAME)
            .WhereEqualTo("Estado", "Pendiente")
            .GetSnapshotAsync();

        return snap.Documents
            .Select(d => d.ConvertTo<ActualizacionPrecio>())
            .OrderBy(a => a.FechaVigencia)
            .ThenBy(a => a.FechaCreacion)
            .ToList();
    }

    /// <summary>
    /// Cancela una programación pendiente antes de su fecha de vigencia (CU-113).
    /// </summary>
    public async Task<ResultadoOperacion> CancelarActualizacionProgramadaAsync(
        string idActualizacion,
        string userId,
        string userEmail,
        DateTime? ahoraUtc = null)
    {
        if (string.IsNullOrWhiteSpace(idActualizacion))
            return ResultadoOperacion.CrearError("Debe indicar la actualización programada a cancelar.");

        var now = ahoraUtc ?? DateTime.UtcNow;
        var docRef = _firestore.Collection(COLLECTION_NAME).Document(idActualizacion);

        ActualizacionPrecio? antes = null;
        ActualizacionPrecio? despues = null;
        string? error = null;

        await _firestore.RunTransactionAsync(async tx =>
        {
            var snap = await tx.GetSnapshotAsync(docRef);
            if (!snap.Exists)
            {
                error = "No se encontró la actualización programada.";
                return;
            }

            var actual = snap.ConvertTo<ActualizacionPrecio>();
            if (string.Equals(actual.Estado, "Aplicado", StringComparison.OrdinalIgnoreCase))
            {
                error = "La actualización ya ha sido aplicada y no puede cancelarse.";
                return;
            }

            if (!string.Equals(actual.Estado, "Pendiente", StringComparison.OrdinalIgnoreCase))
            {
                error = "La actualización programada ya fue cancelada.";
                return;
            }

            antes = snap.ConvertTo<ActualizacionPrecio>();
            tx.Update(docRef, new Dictionary<string, object>
            {
                ["Estado"] = "Cancelado",
                ["FechaCancelacion"] = now,
                ["CanceladoPor"] = userId ?? string.Empty
            });

            despues = new ActualizacionPrecio
            {
                Id = actual.Id,
                TipoAjuste = actual.TipoAjuste,
                CriterioAlcance = actual.CriterioAlcance,
                ValorCriterio = actual.ValorCriterio,
                TipoValor = actual.TipoValor,
                FactorAjuste = actual.FactorAjuste,
                FechaVigencia = actual.FechaVigencia,
                Estado = "Cancelado",
                ServiciosAfectadosIds = actual.ServiciosAfectadosIds,
                ServiciosDetalle = actual.ServiciosDetalle,
                FechaCreacion = actual.FechaCreacion,
                CreadoPor = actual.CreadoPor,
                CreadoPorEmail = actual.CreadoPorEmail,
                FechaCancelacion = now,
                CanceladoPor = userId ?? string.Empty
            };
        });

        if (error != null)
            return ResultadoOperacion.CrearError(error);

        if (despues != null)
        {
            var nombreHist = despues.TipoAjuste == "Individual" && despues.ServiciosDetalle.Count > 0
                ? $"{despues.ServiciosDetalle[0].ServicioNombre} ({despues.ServiciosDetalle[0].TipoVehiculo})"
                : $"Ajuste masivo ({despues.ServiciosDetalle.Count} servicios)";

            await _auditWriter.LogEvent(
                userId ?? string.Empty,
                userEmail ?? string.Empty,
                "Cancelacion Actualizacion Precios",
                idActualizacion,
                "ActualizacionPrecio",
                AuditCampos.CapturarActualizacionPrecio(antes),
                AuditCampos.CapturarActualizacionPrecio(despues),
                nombreHist);
        }

        return ResultadoOperacion.CrearExito("Actualización programada cancelada con éxito.");
    }

    private async Task<List<Servicio>> ObtenerServiciosActivosAsync()
    {
        return await _servicioService.ObtenerServicios(
            estados: new List<string> { "Activo" },
            pageNumber: 1,
            pageSize: int.MaxValue);
    }
}
