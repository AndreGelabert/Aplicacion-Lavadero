using Firebase.Models;

namespace Firebase.Services;

public static class EstadisticasCalculo
{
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
