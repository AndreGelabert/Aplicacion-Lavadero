using Firebase.Models;
using Google.Cloud.Firestore;

namespace Firebase.Services;

public sealed class EstadisticasPanel
{
    private readonly FirestoreDb db;
    public EstadisticasPanel(FirestoreDb db) => this.db = db;

    public async Task<PanelEstadisticas> Obtener(DateTime desde, DateTime hasta)
    {
        // Los pagos están anidados en lavados y no admiten consulta por fecha en Firestore.
        var lavados = db.Collection("lavados").GetSnapshotAsync();
        var insumos = db.Collection("insumos").GetSnapshotAsync();
        var movimientos = db.Collection("movimientosStock").GetSnapshotAsync();
        await Task.WhenAll(lavados, insumos, movimientos);
        return Calcular((await lavados).Documents.Select(d => d.ConvertTo<Lavado>()),
            (await insumos).Documents.Select(d => { var i = d.ConvertTo<Insumo>(); if (string.IsNullOrWhiteSpace(i.Id)) i.Id = d.Id; return i; }),
            (await movimientos).Documents.Select(d => d.ConvertTo<MovimientoStock>()), desde, hasta);
    }

    public static PanelEstadisticas Calcular(IEnumerable<Lavado> lavados, IEnumerable<Insumo> insumos,
        IEnumerable<MovimientoStock> movimientos, DateTime desde, DateTime hasta)
    {
        var lista = lavados.ToArray();
        var todosInsumos = insumos.ToArray();
        var insumosPorId = todosInsumos.ToLookup(i => i.Id);
        var inventario = todosInsumos.Where(i => i.Estado == "Activo").ToArray();
        var historial = movimientos.ToArray();
        var consumos = EstadisticasCalculo.Consumos(historial.Where(m => m.Fecha >= desde && m.Fecha < hasta));
        return new PanelEstadisticas {
            Lavados = lista.Count(l => l.FechaCreacion >= desde && l.FechaCreacion < hasta),
            Facturacion = lista.SelectMany(l => l.Pago?.Pagos ?? new()).Where(p => p.Fecha >= desde && p.Fecha < hasta).Sum(p => p.Monto),
            InsumosActivos = inventario.Length,
            Rotaciones = todosInsumos.Select(i => new RotacionPanel { Nombre = i.Nombre, Valor = EstadisticasCalculo.Rotacion(i, historial.Where(m => m.InsumoId == i.Id), desde, hasta) }).ToArray(),
            Alertas = EstadisticasCalculo.Alertas(inventario),
            Consumos = consumos.Select(c => {
                var insumo = insumosPorId[c.InsumoId].FirstOrDefault();
                return new ConsumoPanel { Nombre = insumo?.Nombre ?? c.InsumoId, Cantidad = c.Cantidad >= 0 ? c.Cantidad : null, Unidad = insumo?.UnidadMedida ?? "" };
            }).ToArray()
        };
    }
}

public sealed class PanelEstadisticas
{
    public DateTime Desde { get; set; }
    public DateTime Hasta { get; set; }
    public int Lavados { get; set; }
    public decimal Facturacion { get; set; }
    public int InsumosActivos { get; set; }
    public Insumo[] Alertas { get; set; } = Array.Empty<Insumo>();
    public RotacionPanel[] Rotaciones { get; set; } = Array.Empty<RotacionPanel>();
    public ConsumoPanel[] Consumos { get; set; } = Array.Empty<ConsumoPanel>();
}

public sealed class RotacionPanel
{
    public string Nombre { get; set; } = "";
    public decimal? Valor { get; set; }
}

public sealed class ConsumoPanel
{
    public string Nombre { get; set; } = "";
    public string Unidad { get; set; } = "";
    public decimal? Cantidad { get; set; }
}
