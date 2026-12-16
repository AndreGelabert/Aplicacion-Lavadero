using Firebase.Models;
using Firebase.Utils;
using Google.Cloud.Firestore;

namespace Firebase.Services;

public sealed class InformesService
{
    private readonly FirestoreDb db;
    public InformesService(FirestoreDb db) => this.db = db;

    public async Task<DateTime?> ObtenerFechaMinimaDisponibleAsync()
    {
        if (db == null) return null;
        var lavadosMin = db.Collection("lavados").OrderBy("FechaCreacion").Limit(1).GetSnapshotAsync();
        var turnosMin = db.Collection("turnos").OrderBy("InicioUtc").Limit(1).GetSnapshotAsync();
        var movimientosMin = db.Collection("movimientosStock").OrderBy("Fecha").Limit(1).GetSnapshotAsync();
        await Task.WhenAll(lavadosMin, turnosMin, movimientosMin);

        var fechas = new List<DateTime>(3);
        void Agregar(DateTime f)
        {
            if (f != default && f.Kind == DateTimeKind.Utc) fechas.Add(f);
        }

        foreach (var doc in (await lavadosMin).Documents)
            Agregar(doc.ConvertTo<Lavado>().FechaCreacion);
        foreach (var doc in (await turnosMin).Documents)
            Agregar(doc.ConvertTo<Turno>().InicioUtc);
        foreach (var doc in (await movimientosMin).Documents)
            Agregar(doc.ConvertTo<MovimientoStock>().Fecha);

        if (fechas.Count == 0) return null;
        return TimeZoneHelper.ConvertirUtcAZonaApp(fechas.Min()).Date;
    }

    private async Task<IReadOnlyDictionary<string, Vehiculo>> CargarVehiculosAsync()
    {
        var snap = await db.Collection("vehiculos").GetSnapshotAsync();
        return snap.Documents.ToDictionary(d => d.Id, d => d.ConvertTo<Vehiculo>(), StringComparer.Ordinal);
    }

    private async Task<IReadOnlyDictionary<string, string>> CargarNombresPaquetesAsync()
    {
        var snap = await db.Collection("paquetes_servicios").GetSnapshotAsync();
        return snap.Documents
            .Where(d => d.TryGetValue<string>("Nombre", out var n) && !string.IsNullOrWhiteSpace(n))
            .ToDictionary(d => d.Id, d => d.GetValue<string>("Nombre"), StringComparer.Ordinal);
    }

    private static DateTime? FechaMinimaEnLavados(IEnumerable<Lavado> lavados)
    {
        var fechas = new List<DateTime>();
        void Agregar(DateTime f) { if (f != default && f.Kind == DateTimeKind.Utc) fechas.Add(f); }
        foreach (var l in lavados)
        {
            Agregar(l.FechaCreacion);
            if (l.TiempoFinalizacion.HasValue) Agregar(l.TiempoFinalizacion.Value);
            if (l.Pago?.Pagos != null)
                foreach (var p in l.Pago.Pagos) Agregar(p.Fecha);
        }
        return fechas.Count == 0 ? null : TimeZoneHelper.ConvertirUtcAZonaApp(fechas.Min()).Date;
    }

    public async Task<InformeVista> Obtener(string tipo, DateTime desde, DateTime hasta)
    {
        if (tipo == "agenda")
        {
            var docsTask = db.Collection("turnos").GetSnapshotAsync();
            var vehiculosTask = CargarVehiculosAsync();
            var minTask = ObtenerFechaMinimaDisponibleAsync();
            await Task.WhenAll(docsTask, vehiculosTask, minTask);
            var turnos = (await docsTask).Documents.Select(d => d.ConvertTo<Turno>()).ToArray();
            var datos = Agenda(turnos, desde, hasta, await vehiculosTask);
            return new InformeVista { Tipo = tipo, Turnos = datos.Turnos, TurnosSinFecha = datos.SinFecha, TurnosEstadoDesconocido = datos.Desconocidos, FechaMinimaDisponible = await minTask };
        }
        if (tipo == "demanda")
        {
            var docsTask = db.Collection("lavados").GetSnapshotAsync();
            var vehiculosTask = CargarVehiculosAsync();
            var paquetesTask = CargarNombresPaquetesAsync();
            await Task.WhenAll(docsTask, vehiculosTask, paquetesTask);
            var lavados = (await docsTask).Documents.Select(d => d.ConvertTo<Lavado>()).ToArray();
            return new InformeVista { Tipo = tipo, Demanda = EstadisticasCalculo.Demanda(lavados, desde, hasta, await vehiculosTask, await paquetesTask), FechaMinimaDisponible = FechaMinimaEnLavados(lavados) };
        }
        if (tipo == "pagos")
        {
            var docsTask = db.Collection("lavados").GetSnapshotAsync();
            var vehiculosTask = CargarVehiculosAsync();
            await Task.WhenAll(docsTask, vehiculosTask);
            var lavados = (await docsTask).Documents.Select(d => d.ConvertTo<Lavado>()).ToArray();
            var datos = Pagos(lavados, desde, hasta, await vehiculosTask);
            return new InformeVista { Tipo = tipo, Pagos = datos.Pagos, PagosSinFecha = datos.SinFecha, FechaMinimaDisponible = FechaMinimaEnLavados(lavados) };
        }
        if (tipo is "lavados" or "visitas")
        {
            var docsTask = db.Collection("lavados").GetSnapshotAsync();
            var vehiculosTask = CargarVehiculosAsync();
            await Task.WhenAll(docsTask, vehiculosTask);
            var lavados = (await docsTask).Documents.Select(d => d.ConvertTo<Lavado>()).ToArray();
            var datos = Finalizados(lavados, desde, hasta, await vehiculosTask);
            return new InformeVista { Tipo = tipo, Lavados = datos.Lavados, Visitas = datos.Visitas, SinFecha = datos.SinFecha, SinCliente = datos.SinCliente, FechaMinimaDisponible = FechaMinimaEnLavados(lavados) };
        }
        var movimientosTask = db.Collection("movimientosStock").WhereGreaterThanOrEqualTo("Fecha", desde).WhereLessThan("Fecha", hasta).GetSnapshotAsync();
        var insumosTask = db.Collection("insumos").GetSnapshotAsync();
        var lavadosTask = tipo is "consumo" or "desvios" ? db.Collection("lavados").GetSnapshotAsync() : null;
        var vehiculosOptTask = tipo is "consumo" or "desvios" ? CargarVehiculosAsync() : null;
        var desviosTask = tipo == "desvios" ? db.Collection("desviosConsumo").WhereGreaterThanOrEqualTo("Fecha", desde).WhereLessThan("Fecha", hasta).GetSnapshotAsync() : null;
        var minHistTask = ObtenerFechaMinimaDisponibleAsync();
        var tareas = new List<Task> { movimientosTask, insumosTask, minHistTask };
        if (lavadosTask != null) tareas.Add(lavadosTask);
        if (vehiculosOptTask != null) tareas.Add(vehiculosOptTask);
        if (desviosTask != null) tareas.Add(desviosTask);
        await Task.WhenAll(tareas);
        var movimientos = (await movimientosTask).Documents.Select(d => d.ConvertTo<MovimientoStock>()).ToArray();
        var insumos = (await insumosTask).Documents.Select(d => d.ConvertTo<Insumo>()).ToArray();
        var lavadosList = lavadosTask == null ? Array.Empty<Lavado>() : (await lavadosTask).Documents.Select(d => d.ConvertTo<Lavado>()).ToArray();
        var vehiculosMap = vehiculosOptTask == null ? null : await vehiculosOptTask;
        return new InformeVista {
            Tipo = tipo,
            FechaMinimaDisponible = await minHistTask,
            Consumos = tipo != "consumo" ? Array.Empty<ConsumoInforme>() : Consumo(movimientos, lavadosList, insumos, desde, hasta, vehiculosMap),
            HayMovimientosInventario = tipo == "inventario" && movimientos.Length > 0,
            Balances = tipo == "inventario" ? Inventario(movimientos, insumos, desde, hasta) : Array.Empty<BalanceInforme>(),
            Justificaciones = tipo == "desvios" ? Justificaciones(movimientos, insumos, desde, hasta, lavadosList, vehiculosMap) : Array.Empty<JustificacionInforme>(),
            Desvios = desviosTask == null ? Array.Empty<DesvioInforme>() : Desvios((await desviosTask).Documents.Select(d => d.ConvertTo<DesvioConsumo>()), insumos, desde, hasta, lavadosList, vehiculosMap)
        };
    }

    public static (TurnoInforme[] Turnos, int SinFecha, int Desconocidos) Agenda(IEnumerable<Turno> turnos, DateTime desde, DateTime hasta)
        => Agenda(turnos, desde, hasta, null);

    public static (TurnoInforme[] Turnos, int SinFecha, int Desconocidos) Agenda(IEnumerable<Turno> turnos, DateTime desde, DateTime hasta, IReadOnlyDictionary<string, Vehiculo>? vehiculos)
    {
        var todos = turnos.ToArray();
        var validos = todos.Where(t => t.InicioUtc != default && t.InicioUtc.Kind == DateTimeKind.Utc).ToArray();
        var periodo = validos.Where(t => t.InicioUtc >= desde && t.InicioUtc < hasta).OrderBy(t => t.InicioUtc).ThenBy(t => t.Id).ToArray();
        bool Conocido(string estado) => estado is "Pendiente" or "EnProceso" or "Completado" or "Cancelado" or "Ausente";
        return (periodo.Select(t =>
        {
            Vehiculo? v = null;
            var vId = t.Vehiculos?.FirstOrDefault()?.VehiculoId;
            if (vehiculos != null && !string.IsNullOrWhiteSpace(vId)) vehiculos.TryGetValue(vId, out v);
            var vehiculoDesc = ReporteFormatoHelper.FormatearVehiculo(v, t.VehiculoPatente, t.TipoVehiculo);
            var cliente = string.IsNullOrWhiteSpace(t.ClienteNombre) ? "Cliente desconocido" : t.ClienteNombre;
            return new TurnoInforme(string.IsNullOrWhiteSpace(t.Id) ? "Desconocido" : t.Id, t.InicioUtc, Conocido(t.Estado) ? t.Estado : "Desconocido", cliente, vehiculoDesc);
        }).ToArray(), todos.Length - validos.Length, periodo.Count(t => !Conocido(t.Estado)));
    }

    public static (PagoInforme[] Pagos, int SinFecha) Pagos(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta)
        => Pagos(lavados, desde, hasta, null);

    public static (PagoInforme[] Pagos, int SinFecha) Pagos(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta, IReadOnlyDictionary<string, Vehiculo>? vehiculos)
    {
        var pagos = lavados.SelectMany(l => (l.Pago?.Pagos ?? new()).Select(p => (Lavado: l, Pago: p))).ToArray();
        var validos = pagos.Where(x => x.Pago.Fecha != default && x.Pago.Fecha.Kind == DateTimeKind.Utc).ToArray();
        return (validos.Where(x => x.Pago.Fecha >= desde && x.Pago.Fecha < hasta).OrderBy(x => x.Pago.Fecha).ThenBy(x => x.Lavado.Id).ThenBy(x => x.Pago.Id)
            .Select(x =>
            {
                Vehiculo? v = null;
                if (vehiculos != null && !string.IsNullOrWhiteSpace(x.Lavado.VehiculoId)) vehiculos.TryGetValue(x.Lavado.VehiculoId, out v);
                var vehiculoDesc = ReporteFormatoHelper.FormatearVehiculo(v, x.Lavado.VehiculoPatente, x.Lavado.TipoVehiculo);
                var cliente = string.IsNullOrWhiteSpace(x.Lavado.ClienteNombre) ? "Cliente desconocido" : x.Lavado.ClienteNombre;
                var medio = EstadisticasCalculo.NormalizarMedioPago(x.Pago.MedioPago);
                return new PagoInforme(string.IsNullOrWhiteSpace(x.Lavado.Id) ? "Desconocido" : x.Lavado.Id, string.IsNullOrWhiteSpace(x.Pago.Id) ? "Desconocido" : x.Pago.Id, x.Pago.Fecha, medio, x.Pago.Monto, cliente, vehiculoDesc);
            }).ToArray(), pagos.Length - validos.Length);
    }

    public static (LavadoFinalizadoInforme[] Lavados, VisitaInforme[] Visitas, int SinFecha, int SinCliente) Finalizados(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta)
        => Finalizados(lavados, desde, hasta, null);

    public static (LavadoFinalizadoInforme[] Lavados, VisitaInforme[] Visitas, int SinFecha, int SinCliente) Finalizados(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta, IReadOnlyDictionary<string, Vehiculo>? vehiculos)
    {
        var finalizados = lavados.Where(l => l.Estado is "Realizado" or "RealizadoParcialmente").ToArray();
        var cohorte = finalizados.Where(l => l.TiempoFinalizacion is DateTime f && f != default && f.Kind == DateTimeKind.Utc && f >= desde && f < hasta).ToArray();
        var detalle = cohorte.OrderBy(l => l.TiempoFinalizacion).ThenBy(l => l.Id).Select(l =>
        {
            Vehiculo? v = null;
            if (vehiculos != null && !string.IsNullOrWhiteSpace(l.VehiculoId)) vehiculos.TryGetValue(l.VehiculoId, out v);
            var vehiculoDesc = ReporteFormatoHelper.FormatearVehiculo(v, l.VehiculoPatente, l.TipoVehiculo);
            var cliente = string.IsNullOrWhiteSpace(l.ClienteNombre) ? (string.IsNullOrWhiteSpace(l.ClienteId) ? "Desconocido" : l.ClienteId) : l.ClienteNombre;
            return new LavadoFinalizadoInforme(l.Id, l.Estado, l.ClienteId ?? "", l.TiempoFinalizacion!.Value, cliente, vehiculoDesc, l.Precio);
        }).ToArray();
        var visitas = cohorte.Where(l => !string.IsNullOrWhiteSpace(l.ClienteId)).GroupBy(l => l.ClienteId)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => new VisitaInforme(g.Key, g.Count(), g.Select(x => x.ClienteNombre).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.Key)).ToArray();
        return (detalle, visitas, finalizados.Count(l => l.TiempoFinalizacion is not DateTime f || f == default || f.Kind != DateTimeKind.Utc), cohorte.Count(l => string.IsNullOrWhiteSpace(l.ClienteId)));
    }

    public static ConsumoInforme[] Consumo(IEnumerable<MovimientoStock> movimientos, IEnumerable<Lavado> lavados, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta)
        => Consumo(movimientos, lavados, insumos, desde, hasta, null);

    public static ConsumoInforme[] Consumo(IEnumerable<MovimientoStock> movimientos, IEnumerable<Lavado> lavados, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta, IReadOnlyDictionary<string, Vehiculo>? vehiculos)
    {
        var lavadosArray = lavados.ToArray();
        var vehiculosPorLavado = lavadosArray.GroupBy(l => l.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g =>
        {
            var l = g.First();
            Vehiculo? v = null;
            if (vehiculos != null && !string.IsNullOrWhiteSpace(l.VehiculoId)) vehiculos.TryGetValue(l.VehiculoId, out v);
            return (Cliente: l.ClienteNombre, Vehiculo: ReporteFormatoHelper.FormatearVehiculo(v, l.VehiculoPatente, l.TipoVehiculo));
        }, StringComparer.Ordinal);
        var referencias = lavadosArray.SelectMany(l => l.Servicios.SelectMany(s => s.Etapas.Select(e => (Clave: $"{l.Id}_{s.ServicioId}_{e.EtapaId}", Orden: l.Id, Servicio: s.ServicioNombre ?? s.ServicioId))
            .Append((Clave: $"{l.Id}_{s.ServicioId}_servicio", Orden: l.Id, Servicio: s.ServicioNombre ?? s.ServicioId))))
            .GroupBy(x => x.Clave, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var catalogo = insumos.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        return movimientos.Where(m => m.Fecha >= desde && m.Fecha < hasta && m.Tipo == nameof(TipoMovimientoStock.ConsumoEtapa))
            .Select(m => { var encontrado = referencias.TryGetValue(m.ReferenciaId, out var referencia); return (Movimiento: m, Orden: encontrado ? referencia.Orden : m.ReferenciaId, Servicio: encontrado ? referencia.Servicio : "No identificado"); })
            .GroupBy(x => (x.Orden, x.Servicio, x.Movimiento.InsumoId))
            .Select(g =>
            {
                catalogo.TryGetValue(g.Key.InsumoId, out var insumo);
                vehiculosPorLavado.TryGetValue(g.Key.Orden, out var meta);
                return new ConsumoInforme(g.Key.Orden, g.Key.Servicio, insumo?.Nombre ?? g.Key.InsumoId, insumo?.UnidadMedida ?? "", -g.Sum(x => x.Movimiento.Cantidad), meta.Cliente, meta.Vehiculo);
            })
            .OrderBy(x => x.Orden).ThenBy(x => x.Servicio).ThenBy(x => x.Insumo).ToArray();
    }

    private static Dictionary<string, string> MapearReferenciasLavados(IEnumerable<Lavado>? lavados, IReadOnlyDictionary<string, Vehiculo>? vehiculos)
    {
        var mapa = new Dictionary<string, string>(StringComparer.Ordinal);
        if (lavados == null) return mapa;
        foreach (var l in lavados)
        {
            Vehiculo? v = null;
            if (vehiculos != null && !string.IsNullOrWhiteSpace(l.VehiculoId)) vehiculos.TryGetValue(l.VehiculoId, out v);
            var desc = ReporteFormatoHelper.FormatearVehiculo(v, l.VehiculoPatente, l.TipoVehiculo);
            var etiqueta = !string.IsNullOrWhiteSpace(l.ClienteNombre) ? $"{desc} · {l.ClienteNombre}" : desc;
            foreach (var s in l.Servicios ?? new())
            {
                var serv = string.IsNullOrWhiteSpace(s.ServicioNombre) ? s.ServicioId : s.ServicioNombre;
                mapa.TryAdd($"{l.Id}_{s.ServicioId}_servicio", $"{etiqueta} ({serv})");
                foreach (var e in s.Etapas ?? new())
                    mapa.TryAdd($"{l.Id}_{s.ServicioId}_{e.EtapaId}", $"{etiqueta} ({serv})");
            }
        }
        return mapa;
    }

    public static DesvioInforme[] Desvios(IEnumerable<DesvioConsumo> desvios, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta)
        => Desvios(desvios, insumos, desde, hasta, null, null);

    public static DesvioInforme[] Desvios(IEnumerable<DesvioConsumo> desvios, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta, IEnumerable<Lavado>? lavados, IReadOnlyDictionary<string, Vehiculo>? vehiculos)
    {
        var catalogo = insumos.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        var refs = MapearReferenciasLavados(lavados, vehiculos);
        return desvios.Where(d => d.Fecha >= desde && d.Fecha < hasta).Select(d => {
            catalogo.TryGetValue(d.InsumoId, out var insumo);
            refs.TryGetValue(d.ReferenciaId, out var ordenDesc);
            return new DesvioInforme(d.Fecha, d.ReferenciaId, insumo?.Nombre ?? d.InsumoId, insumo?.UnidadMedida ?? "", d.Esperado, d.Real, d.Justificacion, ordenDesc);
        }).OrderBy(d => d.Fecha).ThenBy(d => d.Referencia).ToArray();
    }

    public static JustificacionInforme[] Justificaciones(IEnumerable<MovimientoStock> movimientos, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta)
        => Justificaciones(movimientos, insumos, desde, hasta, null, null);

    public static JustificacionInforme[] Justificaciones(IEnumerable<MovimientoStock> movimientos, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta, IEnumerable<Lavado>? lavados, IReadOnlyDictionary<string, Vehiculo>? vehiculos)
    {
        var catalogo = insumos.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        var refs = MapearReferenciasLavados(lavados, vehiculos);
        return movimientos.Where(m => m.Fecha >= desde && m.Fecha < hasta && m.Tipo == nameof(TipoMovimientoStock.ConsumoEtapa) && !string.IsNullOrWhiteSpace(m.Justificacion))
            .Select(m => {
                catalogo.TryGetValue(m.InsumoId, out var insumo);
                refs.TryGetValue(m.ReferenciaId, out var ordenDesc);
                return new JustificacionInforme(m.Fecha, m.ReferenciaId, insumo?.Nombre ?? m.InsumoId, insumo?.UnidadMedida ?? "", -m.Cantidad, m.Justificacion, ordenDesc);
            })
            .OrderBy(x => x.Fecha).ThenBy(x => x.Referencia).ToArray();
    }

    public static BalanceInforme[] Inventario(IEnumerable<MovimientoStock> movimientos, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta)
    {
        var catalogo = insumos.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        var grupos = movimientos.Where(m => m.Fecha >= desde && m.Fecha < hasta).GroupBy(m => m.InsumoId).ToDictionary(g => g.Key, g => g.ToArray());
        return catalogo.Keys.Union(grupos.Keys).Select(id => {
            catalogo.TryGetValue(id, out var insumo);
            var lista = grupos.GetValueOrDefault(id) ?? Array.Empty<MovimientoStock>();
            var entradas = lista.Where(m => m.Cantidad > 0).Sum(m => m.Cantidad);
            var salidas = -lista.Where(m => m.Cantidad < 0).Sum(m => m.Cantidad);
            var efectivos = lista.Where(m => m.Cantidad != 0).OrderBy(m => m.Fecha).ToArray();
            var consistente = efectivos.Length > 0 && efectivos[0].SaldoResultante - efectivos[0].Cantidad >= 0 && efectivos.All(m => m.SaldoResultante >= 0) && efectivos.Zip(efectivos.Skip(1), (anterior, actual) =>
                anterior.Fecha != actual.Fecha && anterior.SaldoResultante + actual.Cantidad == actual.SaldoResultante).All(x => x);
            decimal? inicial = consistente ? efectivos[0].SaldoResultante - efectivos[0].Cantidad : null;
            return new BalanceInforme(insumo?.Nombre ?? id, insumo?.UnidadMedida ?? "", inicial, entradas, salidas, inicial + entradas - salidas);
        }).OrderBy(x => x.Insumo).ToArray();
    }
}
