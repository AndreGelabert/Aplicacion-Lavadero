using Firebase.Models;
using Firebase.Services;

namespace Firebase.Tests.Services;

public class EstadisticasCalculoTests
{
    [Fact]
    public void ConsumoAgrupaSoloConsumosPorInsumoYOrdenaPorCantidad()
    {
        var movimientos = new[]
        {
            new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = -2 },
            new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = -3 },
            new MovimientoStock { InsumoId = "b", Tipo = "ConsumoEtapa", Cantidad = -7 },
            new MovimientoStock { InsumoId = "a", Tipo = "IngresoManual", Cantidad = 20 }
        };

        var resultado = EstadisticasCalculo.Consumos(movimientos);

        Assert.Equal(new[] { ("b", 7m), ("a", 5m) }, resultado);
    }

    [Fact]
    public void AlertasIncluyenStockIgualOMenorAlMinimoSoloActivos()
    {
        var insumos = new[] {
            new Insumo { Id = "a", StockActual = 2, StockMinimo = 2 },
            new Insumo { Id = "b", StockActual = 1, StockMinimo = 2 },
            new Insumo { Id = "c", StockActual = 3, StockMinimo = 2 },
            new Insumo { Id = "d", Estado = "Inactivo", StockActual = 0, StockMinimo = 2 }
        };
        Assert.Equal(new[] { "a", "b" }, EstadisticasCalculo.Alertas(insumos).Select(i => i.Id));
    }

    [Fact]
    public void MinimoCeroAlertaSoloCuandoStockEstaEnOCeroDebajo()
    {
        var insumos = new[] {
            new Insumo { Id = "a", StockActual = 0, StockMinimo = 0 },
            new Insumo { Id = "b", StockActual = 1, StockMinimo = 0 },
            new Insumo { Id = "c", Estado = "Inactivo", StockActual = 0, StockMinimo = 0 }
        };
        Assert.Equal(new[] { "a" }, EstadisticasCalculo.Alertas(insumos).Select(i => i.Id));
    }

    [Fact]
    public void SinMovimientosNoHayConsumo()
    {
        Assert.Empty(EstadisticasCalculo.Consumos(Array.Empty<MovimientoStock>()));
    }
}
