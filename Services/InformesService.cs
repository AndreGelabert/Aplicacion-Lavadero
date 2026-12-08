using Firebase.Models;
using Google.Cloud.Firestore;

namespace Firebase.Services;

public sealed class InformesService
{
    private readonly FirestoreDb db;
    public InformesService(FirestoreDb db) => this.db = db;

    public async Task<InformeVista> Obtener(string tipo, DateTime desde, DateTime hasta)
    {
        if (tipo == "agenda")
        {
            var documentos = await db.Collection("turnos").GetSnapshotAsync();
            var datos = Agenda(documentos.Documents.Select(d => d.ConvertTo<Turno>()), desde, hasta);
            return new InformeVista { Tipo = tipo, Turnos = datos.Turnos, TurnosSinFecha = datos.SinFecha, TurnosEstadoDesconocido = datos.Desconocidos };
        }
        if (tipo == "demanda")
        {
            var documentos = await db.Collection("lavados").GetSnapshotAsync();
            return new InformeVista { Tipo = tipo, Demanda = EstadisticasCalculo.Demanda(documentos.Documents.Select(d => d.ConvertTo<Lavado>()), desde, hasta) };
        }
        if (tipo == "pagos")
        {
            var documentos = await db.Collection("lavados").GetSnapshotAsync();
            var datos = Pagos(documentos.Documents.Select(d => d.ConvertTo<Lavado>()), desde, hasta);
            return new InformeVista { Tipo = tipo, Pagos = datos.Pagos, PagosSinFecha = datos.SinFecha };
        }
        if (tipo is "lavados" or "visitas")
        {
            var documentos = await db.Collection("lavados").GetSnapshotAsync();
            var datos = Finalizados(documentos.Documents.Select(d => d.ConvertTo<Lavado>()), desde, hasta);
            return new InformeVista { Tipo = tipo, Lavados = datos.Lavados, Visitas = datos.Visitas, SinFecha = datos.SinFecha, SinCliente = datos.SinCliente };
        }
        var movimientosTask = db.Collection("movimientosStock").WhereGreaterThanOrEqualTo("Fecha", desde).WhereLessThan("Fecha", hasta).GetSnapshotAsync();
        var insumosTask = db.Collection("insumos").GetSnapshotAsync();
        var lavadosTask = tipo == "consumo" ? db.Collection("lavados").GetSnapshotAsync() : null;
        var desviosTask = tipo == "desvios" ? db.Collection("desviosConsumo").WhereGreaterThanOrEqualTo("Fecha", desde).WhereLessThan("Fecha", hasta).GetSnapshotAsync() : null;
        await Task.WhenAll(lavadosTask == null ? new Task[] { movimientosTask, insumosTask } : new Task[] { movimientosTask, insumosTask, lavadosTask });
        if (desviosTask != null) await desviosTask;
        var movimientos = (await movimientosTask).Documents.Select(d => d.ConvertTo<MovimientoStock>()).ToArray();
        var insumos = (await insumosTask).Documents.Select(d => d.ConvertTo<Insumo>()).ToArray();
        return new InformeVista {
            Tipo = tipo,
            Consumos = lavadosTask == null ? Array.Empty<ConsumoInforme>() : Consumo(movimientos, (await lavadosTask).Documents.Select(d => d.ConvertTo<Lavado>()), insumos, desde, hasta),
            HayMovimientosInventario = tipo == "inventario" && movimientos.Length > 0,
            Balances = tipo == "inventario" ? Inventario(movimientos, insumos, desde, hasta) : Array.Empty<BalanceInforme>(),
            Justificaciones = tipo == "desvios" ? Justificaciones(movimientos, insumos, desde, hasta) : Array.Empty<JustificacionInforme>(),
            Desvios = desviosTask == null ? Array.Empty<DesvioInforme>() : Desvios((await desviosTask).Documents.Select(d => d.ConvertTo<DesvioConsumo>()), insumos, desde, hasta)
        };
    }

    public static (TurnoInforme[] Turnos, int SinFecha, int Desconocidos) Agenda(IEnumerable<Turno> turnos, DateTime desde, DateTime hasta)
    {
        var todos = turnos.ToArray();
        var validos = todos.Where(t => t.InicioUtc != default && t.InicioUtc.Kind == DateTimeKind.Utc).ToArray();
        var periodo = validos.Where(t => t.InicioUtc >= desde && t.InicioUtc < hasta).OrderBy(t => t.InicioUtc).ThenBy(t => t.Id).ToArray();
        bool Conocido(string estado) => estado is "Pendiente" or "EnProceso" or "Completado" or "Cancelado" or "Ausente";
        return (periodo.Select(t => new TurnoInforme(string.IsNullOrWhiteSpace(t.Id) ? "Desconocido" : t.Id, t.InicioUtc, Conocido(t.Estado) ? t.Estado : "Desconocido")).ToArray(), todos.Length - validos.Length, periodo.Count(t => !Conocido(t.Estado)));
    }

    public static (PagoInforme[] Pagos, int SinFecha) Pagos(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta)
    {
        var pagos = lavados.SelectMany(l => (l.Pago?.Pagos ?? new()).Select(p => (l.Id, Pago: p))).ToArray();
        var validos = pagos.Where(x => x.Pago.Fecha != default && x.Pago.Fecha.Kind == DateTimeKind.Utc).ToArray();
        return (validos.Where(x => x.Pago.Fecha >= desde && x.Pago.Fecha < hasta).OrderBy(x => x.Pago.Fecha).ThenBy(x => x.Id).ThenBy(x => x.Pago.Id)
            .Select(x => new PagoInforme(string.IsNullOrWhiteSpace(x.Id) ? "Desconocido" : x.Id, string.IsNullOrWhiteSpace(x.Pago.Id) ? "Desconocido" : x.Pago.Id, x.Pago.Fecha, string.IsNullOrWhiteSpace(x.Pago.MedioPago) ? "Desconocido" : x.Pago.MedioPago, x.Pago.Monto)).ToArray(), pagos.Length - validos.Length);
    }

    public static (LavadoFinalizadoInforme[] Lavados, VisitaInforme[] Visitas, int SinFecha, int SinCliente) Finalizados(IEnumerable<Lavado> lavados, DateTime desde, DateTime hasta)
    {
        var finalizados = lavados.Where(l => l.Estado is "Realizado" or "RealizadoParcialmente").ToArray();
        var cohorte = finalizados.Where(l => l.TiempoFinalizacion is DateTime f && f != default && f.Kind == DateTimeKind.Utc && f >= desde && f < hasta).ToArray();
        var detalle = cohorte.OrderBy(l => l.TiempoFinalizacion).ThenBy(l => l.Id).Select(l => new LavadoFinalizadoInforme(l.Id, l.Estado, l.ClienteId ?? "", l.TiempoFinalizacion!.Value)).ToArray();
        var visitas = cohorte.Where(l => !string.IsNullOrWhiteSpace(l.ClienteId)).GroupBy(l => l.ClienteId).OrderBy(g => g.Key).Select(g => new VisitaInforme(g.Key, g.Count())).ToArray();
        return (detalle, visitas, finalizados.Count(l => l.TiempoFinalizacion is not DateTime f || f == default || f.Kind != DateTimeKind.Utc), cohorte.Count(l => string.IsNullOrWhiteSpace(l.ClienteId)));
    }

    public static ConsumoInforme[] Consumo(IEnumerable<MovimientoStock> movimientos, IEnumerable<Lavado> lavados, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta)
    {
        var referencias = lavados.SelectMany(l => l.Servicios.SelectMany(s => s.Etapas.Select(e => (Clave: $"{l.Id}_{s.ServicioId}_{e.EtapaId}", Orden: l.Id, Servicio: s.ServicioNombre ?? s.ServicioId))
            .Append((Clave: $"{l.Id}_{s.ServicioId}_servicio", Orden: l.Id, Servicio: s.ServicioNombre ?? s.ServicioId))))
            .GroupBy(x => x.Clave, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var catalogo = insumos.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        return movimientos.Where(m => m.Fecha >= desde && m.Fecha < hasta && m.Tipo == nameof(TipoMovimientoStock.ConsumoEtapa))
            .Select(m => { var encontrado = referencias.TryGetValue(m.ReferenciaId, out var referencia); return (Movimiento: m, Orden: encontrado ? referencia.Orden : m.ReferenciaId, Servicio: encontrado ? referencia.Servicio : "No identificado"); })
            .GroupBy(x => (x.Orden, x.Servicio, x.Movimiento.InsumoId))
            .Select(g => { catalogo.TryGetValue(g.Key.InsumoId, out var insumo); return new ConsumoInforme(g.Key.Orden, g.Key.Servicio, insumo?.Nombre ?? g.Key.InsumoId, insumo?.UnidadMedida ?? "", -g.Sum(x => x.Movimiento.Cantidad)); })
            .OrderBy(x => x.Orden).ThenBy(x => x.Servicio).ThenBy(x => x.Insumo).ToArray();
    }

    public static DesvioInforme[] Desvios(IEnumerable<DesvioConsumo> desvios, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta)
    {
        var catalogo = insumos.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        return desvios.Where(d => d.Fecha >= desde && d.Fecha < hasta).Select(d => {
            catalogo.TryGetValue(d.InsumoId, out var insumo);
            return new DesvioInforme(d.Fecha, d.ReferenciaId, insumo?.Nombre ?? d.InsumoId, insumo?.UnidadMedida ?? "", d.Esperado, d.Real, d.Justificacion);
        }).OrderBy(d => d.Fecha).ThenBy(d => d.Referencia).ToArray();
    }

    public static JustificacionInforme[] Justificaciones(IEnumerable<MovimientoStock> movimientos, IEnumerable<Insumo> insumos, DateTime desde, DateTime hasta)
    {
        var catalogo = insumos.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        return movimientos.Where(m => m.Fecha >= desde && m.Fecha < hasta && m.Tipo == nameof(TipoMovimientoStock.ConsumoEtapa) && !string.IsNullOrWhiteSpace(m.Justificacion))
            .Select(m => { catalogo.TryGetValue(m.InsumoId, out var insumo); return new JustificacionInforme(m.Fecha, m.ReferenciaId, insumo?.Nombre ?? m.InsumoId, insumo?.UnidadMedida ?? "", -m.Cantidad, m.Justificacion); })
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
