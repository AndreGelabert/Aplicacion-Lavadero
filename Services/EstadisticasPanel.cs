using Firebase.Models;
using Firebase.Utils;
using Google.Cloud.Firestore;

namespace Firebase.Services;

public sealed class EstadisticasPanel
{
    private readonly FirestoreDb db;
    public EstadisticasPanel(FirestoreDb db) => this.db = db;

    public async Task<PanelEstadisticas> Obtener(DateTime desde, DateTime hasta, bool economia = false)
    {
        // Los pagos están anidados en lavados y no admiten consulta por fecha en Firestore.
        var lavados = db.Collection("lavados").GetSnapshotAsync();
        var insumos = db.Collection("insumos").GetSnapshotAsync();
        var movimientos = db.Collection("movimientosStock").GetSnapshotAsync();
        var turnos = db.Collection("turnos").GetSnapshotAsync();
        var vehiculos = db.Collection("vehiculos").GetSnapshotAsync();
        var paquetes = db.Collection("paquetes_servicios").GetSnapshotAsync();
        await Task.WhenAll(lavados, insumos, movimientos, turnos, vehiculos, paquetes);
        var vehiculosPorId = (await vehiculos).Documents.ToDictionary(d => d.Id, d => d.ConvertTo<Vehiculo>(), StringComparer.Ordinal);
        var nombresPaquetes = (await paquetes).Documents
            .Where(d => d.TryGetValue<string>("Nombre", out var n) && !string.IsNullOrWhiteSpace(n))
            .ToDictionary(d => d.Id, d => d.GetValue<string>("Nombre"), StringComparer.Ordinal);
        return Calcular((await lavados).Documents.Select(d => d.ConvertTo<Lavado>()),
            (await insumos).Documents.Select(d => { var i = d.ConvertTo<Insumo>(); if (string.IsNullOrWhiteSpace(i.Id)) i.Id = d.Id; return i; }),
            (await movimientos).Documents.Select(d => d.ConvertTo<MovimientoStock>()),
            (await turnos).Documents.Select(d => d.ConvertTo<Turno>()), desde, hasta, DateTime.UtcNow, economia, vehiculosPorId, nombresPaquetes);
    }

    public static PanelEstadisticas Calcular(IEnumerable<Lavado> lavados, IEnumerable<Insumo> insumos,
        IEnumerable<MovimientoStock> movimientos, DateTime desde, DateTime hasta)
        => Calcular(lavados, insumos, movimientos, Array.Empty<Turno>(), desde, hasta, DateTime.UtcNow, true);

    public static PanelEstadisticas Calcular(IEnumerable<Lavado> lavados, IEnumerable<Insumo> insumos,
        IEnumerable<MovimientoStock> movimientos, IEnumerable<Turno> turnos, DateTime desde, DateTime hasta, DateTime ahora, bool economia)
        => Calcular(lavados, insumos, movimientos, turnos, desde, hasta, ahora, economia, null);

    public static PanelEstadisticas Calcular(IEnumerable<Lavado> lavados, IEnumerable<Insumo> insumos,
        IEnumerable<MovimientoStock> movimientos, IEnumerable<Turno> turnos, DateTime desde, DateTime hasta, DateTime ahora, bool economia,
        IReadOnlyDictionary<string, Vehiculo>? vehiculos)
        => Calcular(lavados, insumos, movimientos, turnos, desde, hasta, ahora, economia, vehiculos, null);

    public static PanelEstadisticas Calcular(IEnumerable<Lavado> lavados, IEnumerable<Insumo> insumos,
        IEnumerable<MovimientoStock> movimientos, IEnumerable<Turno> turnos, DateTime desde, DateTime hasta, DateTime ahora, bool economia,
        IReadOnlyDictionary<string, Vehiculo>? vehiculos, IReadOnlyDictionary<string, string>? nombresPaquetes)
    {
        var lista = lavados.ToArray();
        var agendaActual = turnos.ToArray();
        var finHoy = TimeZoneInfo.ConvertTimeToUtc(TimeZoneInfo.ConvertTimeFromUtc(ahora, TimeZoneHelper.ArgentinaZone).Date.AddDays(1), TimeZoneHelper.ArgentinaZone);
        var todosInsumos = insumos.ToArray();
        var insumosPorId = todosInsumos.ToLookup(i => i.Id);
        var inventario = todosInsumos.Where(i => i.Estado == "Activo").ToArray();
        var historial = movimientos.ToArray();
        var consumos = historial.Where(m => m.Fecha >= desde && m.Fecha < hasta && m.Tipo == nameof(TipoMovimientoStock.ConsumoEtapa)).GroupBy(m => m.InsumoId);
        DateTime? anterior = (hasta - desde).Ticks <= desde.Ticks ? desde - (hasta - desde) : null;
        var operativo = EstadisticasCalculo.Operativo(lista, agendaActual, desde, hasta, ahora);
        var operativoAnterior = anterior.HasValue ? EstadisticasCalculo.Operativo(lista, agendaActual, anterior.Value, desde, ahora) : null;
        var cobros = economia ? EstadisticasCalculo.CobrosGraficos(lista, desde, hasta, ahora) : null;
        var cobrosAnteriores = economia && anterior.HasValue ? EstadisticasCalculo.CobrosGraficos(lista, anterior.Value, desde, ahora) : null;
        decimal? Total(GraficosCobros g) => g.FechasInvalidas > 0 || g.PorDia.Any(d => !d.Monto.HasValue) ? null : g.PorDia.Sum(d => d.Monto!.Value);
        string DescripcionVehiculoLavado(Lavado l)
        {
            Vehiculo? v = null;
            if (vehiculos != null && !string.IsNullOrWhiteSpace(l.VehiculoId))
                vehiculos.TryGetValue(l.VehiculoId, out v);
            return ReporteFormatoHelper.FormatearVehiculo(v, l.VehiculoPatente, l.TipoVehiculo);
        }
        string DescripcionVehiculoTurno(Turno t)
        {
            Vehiculo? v = null;
            var vehiculoId = t.Vehiculos?.FirstOrDefault()?.VehiculoId;
            if (vehiculos != null && !string.IsNullOrWhiteSpace(vehiculoId))
                vehiculos.TryGetValue(vehiculoId, out v);
            return ReporteFormatoHelper.FormatearVehiculo(v, t.VehiculoPatente, t.TipoVehiculo);
        }
        return new PanelEstadisticas {
            ComparacionDesdeUtc = anterior,
            ComparacionHastaUtc = desde,
            ComparacionFinalizados = new(operativo.FinalizadosSinFechaValida > 0 ? null : operativo.Realizados + operativo.Parciales, operativoAnterior == null || operativoAnterior.FinalizadosSinFechaValida > 0 ? null : operativoAnterior.Realizados + operativoAnterior.Parciales),
            ComparacionCobros = economia ? new(Total(cobros!), cobrosAnteriores == null ? null : Total(cobrosAnteriores)) : null,
            Lavados = lista.Count(l => l.FechaCreacion >= desde && l.FechaCreacion < hasta),
            Facturacion = economia ? lista.SelectMany(l => l.Pago?.Pagos ?? new()).Where(p => p.Fecha >= desde && p.Fecha < hasta).Sum(p => p.Monto) : null,
            Operativo = operativo,
            FinalizadosPorDia = EstadisticasCalculo.FinalizadosPorDia(lista, desde, hasta),
            Demanda = EstadisticasCalculo.Demanda(lista, desde, hasta, vehiculos, nombresPaquetes),
            CobrosGraficos = cobros,
            LavadosActuales = lista.Where(l => l.Estado is "Pendiente" or "EnProceso").OrderBy(l => l.FechaCreacion).ThenBy(l => l.Id, StringComparer.Ordinal).Take(10)
                .Select(l => new DetalleLavadoPanel(l.Id, l.Estado, l.ClienteNombre, l.VehiculoPatente, DescripcionVehiculoLavado(l))).ToArray(),
            TurnosHoy = agendaActual.Where(t => t.Estado == "Pendiente" && t.InicioUtc.Kind == DateTimeKind.Utc && t.InicioUtc > ahora && t.InicioUtc < finHoy)
                .OrderBy(t => t.InicioUtc).ThenBy(t => t.Id, StringComparer.Ordinal).Take(10)
                .Select(t => new DetalleTurnoPanel(t.Id, t.InicioUtc, t.ClienteNombre, t.VehiculoPatente, DescripcionVehiculoTurno(t), t.Estado)).ToArray(),
            InsumosActivos = inventario.Length,
            Rotaciones = todosInsumos.Select(i => new RotacionPanel { Nombre = i.Nombre, UnidadMedida = i.UnidadMedida ?? "", Valor = EstadisticasCalculo.Rotacion(i, historial.Where(m => m.InsumoId == i.Id), desde, hasta) }).ToArray(),
            Alertas = EstadisticasCalculo.Alertas(inventario).Select(i => new AlertaPanel(i.Nombre, i.StockActual, i.StockMinimo, i.UnidadMedida)).ToArray(),
            Consumos = consumos.Select(c => {
                var coincidencias = insumosPorId[c.Key].ToArray();
                var insumo = coincidencias.FirstOrDefault();
                var conocida = coincidencias.Length == 1 && TipoInsumo.ObtenerCategoriaDeUnidad(insumo!.UnidadMedida) != null;
                return new ConsumoPanel { Nombre = insumo?.Nombre ?? c.Key, Unidad = conocida ? insumo!.UnidadMedida : "", Cantidad = conocida ? -c.Sum(m => m.Cantidad) : null };
            }).ToArray(),
            FechaMinimaDisponible = CalcularFechaMinimaDisponible(lista, historial, agendaActual)
        };
    }

    public static DateTime? CalcularFechaMinimaDisponible(IEnumerable<Lavado> lavados, IEnumerable<MovimientoStock> movimientos, IEnumerable<Turno> turnos)
    {
        var fechas = new List<DateTime>();
        static void Agregar(List<DateTime> destino, DateTime f)
        {
            if (f != default && f.Kind == DateTimeKind.Utc) destino.Add(f);
        }
        foreach (var l in lavados)
        {
            Agregar(fechas, l.FechaCreacion);
            if (l.TiempoFinalizacion.HasValue) Agregar(fechas, l.TiempoFinalizacion.Value);
            if (l.Pago?.Pagos != null)
                foreach (var p in l.Pago.Pagos) Agregar(fechas, p.Fecha);
        }
        foreach (var m in movimientos) Agregar(fechas, m.Fecha);
        foreach (var t in turnos) Agregar(fechas, t.InicioUtc);
        if (fechas.Count == 0) return null;
        return TimeZoneHelper.ConvertirUtcAZonaApp(fechas.Min()).Date;
    }
}

public sealed class PanelEstadisticas
{
    public DateTime? ComparacionDesdeUtc { get; set; }
    public DateTime ComparacionHastaUtc { get; set; }
    public ComparacionPanel? ComparacionFinalizados { get; set; }
    public ComparacionPanel? ComparacionCobros { get; set; }
    public DateTime Desde { get; set; }
    public DateTime Hasta { get; set; }
    public DateTime? FechaMinimaDisponible { get; set; }
    public DateTime HoyArgentina { get; set; }
    public int Lavados { get; set; }
    public decimal? Facturacion { get; set; }
    public EstadisticasOperativas? Operativo { get; set; }
    public FinalizadosDia[] FinalizadosPorDia { get; set; } = Array.Empty<FinalizadosDia>();
    public GraficosCobros? CobrosGraficos { get; set; }
    public DemandaPanel Demanda { get; set; } = new(Array.Empty<DemandaItem>(), Array.Empty<DemandaItem>(), 0, 0, 0, 0, 0);
    public DetalleLavadoPanel[] LavadosActuales { get; set; } = Array.Empty<DetalleLavadoPanel>();
    public DetalleTurnoPanel[] TurnosHoy { get; set; } = Array.Empty<DetalleTurnoPanel>();
    public int InsumosActivos { get; set; }
    public AlertaPanel[] Alertas { get; set; } = Array.Empty<AlertaPanel>();
    public RotacionPanel[] Rotaciones { get; set; } = Array.Empty<RotacionPanel>();
    public ConsumoPanel[] Consumos { get; set; } = Array.Empty<ConsumoPanel>();
}

public record ComparacionPanel(decimal? Actual, decimal? Anterior)
{
    public decimal? Diferencia => Actual - Anterior;
    public decimal? Porcentaje => Anterior is null or 0 || Actual is null ? null : (Actual - Anterior) / Anterior * 100;
}

public record AlertaPanel(string Nombre, decimal StockActual, decimal StockMinimo, string UnidadMedida);
public record DetalleLavadoPanel(string Id, string Estado, string? ClienteNombre, string? VehiculoPatente, string? VehiculoDescripcion = null);
public record DetalleTurnoPanel(string Id, DateTime InicioUtc, string? ClienteNombre, string? VehiculoPatente, string? VehiculoDescripcion = null, string? Estado = null);

public sealed class RotacionPanel
{
    public string Nombre { get; set; } = "";
    public string UnidadMedida { get; set; } = "";
    public decimal? Valor { get; set; }
}

public sealed class ConsumoPanel
{
    public string Nombre { get; set; } = "";
    public string Unidad { get; set; } = "";
    public decimal? Cantidad { get; set; }
}
