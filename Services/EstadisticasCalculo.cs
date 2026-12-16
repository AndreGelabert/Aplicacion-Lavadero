using Firebase.Models;
using Firebase.Utils;

namespace Firebase.Services;

public record EstadisticasOperativas(int Realizados, int Parciales, int FinalizadosSinFechaValida, int LavadosEstadoDesconocido,
    int Pendientes, int EnProceso, int Turnos, int TurnosPendientes, int TurnosEnProceso, int TurnosCompletados,
    int TurnosCancelados, int TurnosAusentes, int TurnosEstadoDesconocido, int TurnosSinFechaValida, int ProximosTurnos);

public record DemandaItem(string Id, string Nombre, int Cantidad);
public record DemandaDetalle(string LavadoId, string Categoria, string ItemId, int Cantidad, string? ItemNombre = null, string? ClienteNombre = null, string? VehiculoDescripcion = null);
public record DemandaPanel(DemandaItem[] Paquetes, DemandaItem[] Servicios, int ServiciosSinId, int EstadosDesconocidos, int FinalizadosSinFecha, int LavadosSinServicios, int PaquetesAmbiguos)
{
    public DemandaDetalle[] Detalle { get; init; } = Array.Empty<DemandaDetalle>();
}
public record FinalizadosDia(DateTime Fecha, int Realizados, int Parciales);
public record CobrosDia(DateTime Fecha, int Cantidad, decimal? Monto);
public record CobrosMedio(string Medio, int Cantidad, decimal? Monto);
public record GraficosCobros(CobrosDia[] PorDia, CobrosMedio[] PorMedio, int FechasInvalidas, int Anomalias, decimal? PromedioFinalizados, DateTime CorteUtc);

public static class EstadisticasCalculo
{
    private static bool FechaUtc(DateTime fecha) => fecha != default && fecha.Kind == DateTimeKind.Utc;
    private static DateTime DiaArgentina(DateTime fecha) => TimeZoneInfo.ConvertTimeFromUtc(fecha, TimeZoneHelper.ArgentinaZone).Date;
    private static bool Finalizado(Lavado lavado) => lavado.Estado is "Realizado" or "RealizadoParcialmente";
    private static bool EnPeriodo(DateTime fecha, DateTime desde, DateTime hasta) => FechaUtc(fecha) && fecha >= desde && fecha < hasta;

    public static string NormalizarMedioPago(string? medio)
    {
        if (string.IsNullOrWhiteSpace(medio))
            return "Desconocido";

        return medio.Trim().ToLowerInvariant() switch
        {
            "efectivo" => "Efectivo",
            "tarjeta de débito" or "tarjeta de debito" or "tarjetadebito" or "débito" or "debito" => "Tarjeta de Débito",
            "tarjeta de crédito" or "tarjeta de credito" or "tarjetacredito" or "crédito" or "credito" => "Tarjeta de Crédito",
            "transferencia bancaria" or "transferencia" => "Transferencia Bancaria",
            "mercadopago" or "mercado pago" or "qr" => "MercadoPago",
            "otro" => "Otro",
            _ => "Desconocido"
        };
    }

    public static DemandaPanel Demanda(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta)
        => Demanda(lavados, desde, hasta, null, null);

    public static DemandaPanel Demanda(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta, IReadOnlyDictionary<string, Vehiculo>? vehiculos)
        => Demanda(lavados, desde, hasta, vehiculos, null);

    public static DemandaPanel Demanda(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta, IReadOnlyDictionary<string, Vehiculo>? vehiculos, IReadOnlyDictionary<string, string>? nombresPaquetes)
    {
        var finalizados = lavados.Where(Finalizado).ToArray();
        var cohorte = finalizados.Where(l => l.TiempoFinalizacion.HasValue && EnPeriodo(l.TiempoFinalizacion.Value, desde, hasta)).ToArray();
        var entradas = cohorte.SelectMany(l => l.Servicios ?? new()).ToArray();
        var realizados = entradas.Where(s => s.Estado is "Realizado" or "RealizadoParcialmente").ToArray();
        string ResolverNombrePaquete(string id, IEnumerable<string?> nombresEnLavados)
        {
            var nombre = nombresEnLavados.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            if (!string.IsNullOrWhiteSpace(nombre)) return nombre;
            if (nombresPaquetes != null && nombresPaquetes.TryGetValue(id, out var catalogo) && !string.IsNullOrWhiteSpace(catalogo))
                return catalogo;
            return id;
        }
        var servicios = realizados.Where(s => !string.IsNullOrWhiteSpace(s.ServicioId)).GroupBy(s => s.ServicioId, StringComparer.Ordinal)
            .Select(g => new DemandaItem(g.Key, g.Select(s => s.ServicioNombre).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.Key, g.Count())).OrderByDescending(x => x.Cantidad).ThenBy(x => x.Nombre, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var paquetes = cohorte.SelectMany(l => (l.Servicios ?? new()).Where(s => !string.IsNullOrWhiteSpace(s.PaqueteId)).GroupBy(s => s.PaqueteId!, StringComparer.Ordinal).Select(g => new { Id = g.Key, Nombre = g.Select(s => s.PaqueteNombre).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) }))
            .GroupBy(p => p.Id, StringComparer.Ordinal).Select(g => new DemandaItem(g.Key, ResolverNombrePaquete(g.Key, g.Select(x => x.Nombre)), g.Count())).OrderByDescending(x => x.Cantidad).ThenBy(x => x.Nombre, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var nombresPorPaqueteId = paquetes.ToDictionary(p => p.Id, p => p.Nombre, StringComparer.Ordinal);
        var detalle = cohorte.SelectMany(l =>
        {
            Vehiculo? vehiculo = null;
            if (vehiculos != null && !string.IsNullOrWhiteSpace(l.VehiculoId))
                vehiculos.TryGetValue(l.VehiculoId, out vehiculo);
            var vehiculoDesc = ReporteFormatoHelper.FormatearVehiculo(vehiculo, l.VehiculoPatente, l.TipoVehiculo);
            var clienteNombre = string.IsNullOrWhiteSpace(l.ClienteNombre) ? "Cliente desconocido" : l.ClienteNombre;
            var listaServicios = l.Servicios ?? new();
            var paquetesLavado = listaServicios.Where(s => !string.IsNullOrWhiteSpace(s.PaqueteId))
                .GroupBy(s => s.PaqueteId!, StringComparer.Ordinal)
                .Select(g => new DemandaDetalle(l.Id, "Paquete", g.Key, 1, nombresPorPaqueteId.GetValueOrDefault(g.Key) ?? ResolverNombrePaquete(g.Key, g.Select(x => x.PaqueteNombre)), clienteNombre, vehiculoDesc));
            var serviciosLavado = listaServicios.Where(s => s.Estado is "Realizado" or "RealizadoParcialmente")
                .Where(s => !string.IsNullOrWhiteSpace(s.ServicioId))
                .Select(s => new DemandaDetalle(l.Id, "Servicio", s.ServicioId, 1, string.IsNullOrWhiteSpace(s.ServicioNombre) ? s.ServicioId : s.ServicioNombre, clienteNombre, vehiculoDesc));
            return paquetesLavado.Concat(serviciosLavado);
        }).ToArray();
        return new(paquetes, servicios, realizados.Count(s => string.IsNullOrWhiteSpace(s.ServicioId)), entradas.Count(s => s.Estado is not ("Realizado" or "RealizadoParcialmente" or "Cancelado")), finalizados.Count(l => !l.TiempoFinalizacion.HasValue || !FechaUtc(l.TiempoFinalizacion.Value)), cohorte.Count(l => l.Servicios == null || l.Servicios.Count == 0), entradas.Count(s => string.IsNullOrWhiteSpace(s.PaqueteId) && !string.IsNullOrWhiteSpace(s.PaqueteNombre))) { Detalle = detalle };
    }

    public static FinalizadosDia[] FinalizadosPorDia(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta) =>
        lavados.Where(l => Finalizado(l) && l.TiempoFinalizacion.HasValue && EnPeriodo(l.TiempoFinalizacion.Value, desde, hasta))
            .GroupBy(l => DiaArgentina(l.TiempoFinalizacion!.Value)).OrderBy(g => g.Key)
            .Select(g => new FinalizadosDia(g.Key, g.Count(l => l.Estado == "Realizado"), g.Count(l => l.Estado == "RealizadoParcialmente"))).ToArray();

    public static GraficosCobros CobrosGraficos(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta, DateTime ahora)
    {
        var lista = lavados.ToArray();
        var pagos = lista.SelectMany(l => l.Pago?.Pagos ?? new()).ToArray();
        var duplicados = pagos.Where(p => !string.IsNullOrWhiteSpace(p.Id)).GroupBy(p => p.Id, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        bool Anomalo(DetallePago p) => string.IsNullOrWhiteSpace(p.Id) || duplicados.Contains(p.Id) || p.Monto <= 0;
        string Medio(DetallePago p) => NormalizarMedioPago(p.MedioPago);
        var periodo = pagos.Where(p => EnPeriodo(p.Fecha, desde, hasta)).ToArray();
        var porDia = periodo.GroupBy(p => DiaArgentina(p.Fecha)).OrderBy(g => g.Key)
            .Select(g => new CobrosDia(g.Key, g.Count(), g.Any(Anomalo) ? null : g.Sum(p => p.Monto))).ToArray();
        var porMedio = periodo.GroupBy(Medio).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new CobrosMedio(g.Key, g.Count(), g.Any(Anomalo) ? null : g.Sum(p => p.Monto))).ToArray();
        var cohorte = lista.Where(l => Finalizado(l) && l.TiempoFinalizacion.HasValue && EnPeriodo(l.TiempoFinalizacion.Value, desde, hasta)).ToArray();
        var pagosCohorte = cohorte.SelectMany(l => l.Pago?.Pagos ?? new()).ToArray();
        decimal? promedio = cohorte.Length == 0 ||
            pagosCohorte.Any(p => !FechaUtc(p.Fecha) || (p.Fecha <= ahora && Anomalo(p))) ? null :
            pagosCohorte.Where(p => p.Fecha <= ahora).Sum(p => p.Monto) / cohorte.Length;
        return new(porDia, porMedio, pagos.Count(p => !FechaUtc(p.Fecha)), periodo.Count(Anomalo), promedio, ahora);
    }

    // Los límites y el reloj son UTC; los faltantes se cuentan sobre todos los registros recibidos.
    public static EstadisticasOperativas Operativo(IEnumerable<Lavado> lavados, IEnumerable<Turno> turnos, DateTime desde, DateTime hasta, DateTime ahora)
    {
        if (desde.Kind != DateTimeKind.Utc || hasta.Kind != DateTimeKind.Utc || ahora.Kind != DateTimeKind.Utc || hasta <= desde)
            throw new ArgumentException("El rango y el reloj deben ser UTC y el rango no debe estar vacío.");
        static bool FechaValida(DateTime? fecha) => fecha.HasValue && fecha.Value != default && fecha.Value.Kind == DateTimeKind.Utc;
        var ls = lavados.ToArray();
        var ts = turnos.ToArray();
        var finalizados = ls.Where(l => l.Estado is "Realizado" or "RealizadoParcialmente").ToArray();
        var periodo = finalizados.Where(l => FechaValida(l.TiempoFinalizacion) && l.TiempoFinalizacion >= desde && l.TiempoFinalizacion < hasta).ToArray();
        var agenda = ts.Where(t => FechaValida(t.InicioUtc) && t.InicioUtc >= desde && t.InicioUtc < hasta).ToArray();
        return new(
            periodo.Count(l => l.Estado == "Realizado"), periodo.Count(l => l.Estado == "RealizadoParcialmente"),
            finalizados.Count(l => !FechaValida(l.TiempoFinalizacion)),
            ls.Count(l => l.Estado is not ("Pendiente" or "EnProceso" or "Realizado" or "RealizadoParcialmente" or "Cancelado")),
            ls.Count(l => l.Estado == "Pendiente"), ls.Count(l => l.Estado == "EnProceso"), agenda.Length,
            agenda.Count(t => t.Estado == "Pendiente"), agenda.Count(t => t.Estado == "EnProceso"),
            agenda.Count(t => t.Estado == "Completado"), agenda.Count(t => t.Estado == "Cancelado"),
            agenda.Count(t => t.Estado == "Ausente"),
            agenda.Count(t => t.Estado is not ("Pendiente" or "EnProceso" or "Completado" or "Cancelado" or "Ausente")),
            ts.Count(t => !FechaValida(t.InicioUtc)),
            ts.Count(t => t.Estado == "Pendiente" && FechaValida(t.InicioUtc) && t.InicioUtc > ahora));
    }

    public static decimal? Rotacion(Insumo insumo, IEnumerable<MovimientoStock> movimientos, DateTime desde, DateTime hasta)
    {
        if (hasta <= desde) return null;
        const decimal tolerancia = 0.0001m;
        var cadena = movimientos.Where(m => m.Cantidad != 0).OrderBy(m => m.Fecha).ToArray();
        if (cadena.Length == 0) return insumo.StockActual > 0 ? 0m : null;
        if (Math.Abs(cadena[^1].SaldoResultante - insumo.StockActual) > tolerancia) return null;
        for (var i = 0; i < cadena.Length; i++)
        {
            var m = cadena[i];
            if (m.SaldoResultante < -tolerancia || m.SaldoResultante - m.Cantidad < -tolerancia ||
                (i > 0 && (cadena[i - 1].Fecha == m.Fecha || Math.Abs((cadena[i - 1].SaldoResultante + m.Cantidad) - m.SaldoResultante) > tolerancia))) return null;
        }
        var previo = cadena.LastOrDefault(m => m.Fecha < desde);
        var saldo = previo != null ? previo.SaldoResultante : Math.Max(0m, cadena[0].SaldoResultante - cadena[0].Cantidad);
        var momento = desde;
        decimal promedio = 0, consumo = 0;
        foreach (var m in cadena.Where(m => m.Fecha >= desde && m.Fecha < hasta))
        {
            promedio += saldo * ((decimal)(m.Fecha - momento).Ticks / (hasta - desde).Ticks);
            saldo = m.SaldoResultante;
            momento = m.Fecha;
            if (m.Tipo == nameof(TipoMovimientoStock.ConsumoEtapa)) consumo -= m.Cantidad;
        }
        promedio += saldo * ((decimal)(hasta - momento).Ticks / (hasta - desde).Ticks);
        return promedio > 0 && consumo >= 0 ? consumo / promedio : null;
    }

    public static Insumo[] Alertas(IEnumerable<Insumo> insumos) =>
        insumos.Where(i => i.Estado == "Activo" && i.StockActual <= i.StockMinimo).ToArray();

    public static (string InsumoId, decimal Cantidad)[] Consumos(IEnumerable<MovimientoStock> movimientos) =>
        movimientos
            .Where(m => m.Tipo == nameof(TipoMovimientoStock.ConsumoEtapa))
            .GroupBy(m => m.InsumoId)
            .Select(g => (InsumoId: g.Key, Cantidad: -g.Sum(m => m.Cantidad)))
            .OrderByDescending(c => c.Cantidad)
            .ThenBy(c => c.InsumoId, StringComparer.Ordinal)
            .ToArray();
}
