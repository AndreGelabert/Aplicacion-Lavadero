using Firebase.Models;
using Firebase.Services;
using Firebase.Utils;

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

    [Fact]
    public void RotacionYConsumosIncluyenMovimientoNocturnoArgentinaYExcluyenDiaSiguiente()
    {
        var desdeUtc = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2025, 3, 10, 0, 0, 0, DateTimeKind.Unspecified), TimeZoneHelper.ArgentinaZone);
        var hastaUtc = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2025, 3, 11, 0, 0, 0, DateTimeKind.Unspecified), TimeZoneHelper.ArgentinaZone);
        var movimientoNocturnoArt = new DateTime(2025, 3, 11, 2, 30, 0, DateTimeKind.Utc); // 23:30 ART del 10/03
        var movimientoDiaSiguienteArt = new DateTime(2025, 3, 11, 3, 0, 0, DateTimeKind.Utc); // 00:00 ART del 11/03

        var insumo = new Insumo { Id = "shampoo", Nombre = "Shampoo", StockActual = 5m };
        var movimientos = new[]
        {
            new MovimientoStock { InsumoId = "shampoo", Fecha = desdeUtc.AddHours(-2), Tipo = nameof(TipoMovimientoStock.IngresoManual), Cantidad = 10m, SaldoResultante = 10m },
            new MovimientoStock { InsumoId = "shampoo", Fecha = movimientoNocturnoArt, Tipo = nameof(TipoMovimientoStock.ConsumoEtapa), Cantidad = -4m, SaldoResultante = 6m },
            new MovimientoStock { InsumoId = "shampoo", Fecha = movimientoDiaSiguienteArt, Tipo = nameof(TipoMovimientoStock.ConsumoEtapa), Cantidad = -1m, SaldoResultante = 5m }
        };

        var panelDia10 = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), new[] { insumo }, movimientos, desdeUtc, hastaUtc);
        Assert.Equal(4m, Assert.Single(panelDia10.Consumos).Cantidad);
        var rotacionDia10 = Assert.Single(panelDia10.Rotaciones).Valor;
        Assert.NotNull(rotacionDia10);
        Assert.Equal(EstadisticasCalculo.Rotacion(insumo, movimientos, desdeUtc, hastaUtc), rotacionDia10);
        Assert.True(rotacionDia10 > 0.4m);

        var hastaDia11Utc = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2025, 3, 12, 0, 0, 0, DateTimeKind.Unspecified), TimeZoneHelper.ArgentinaZone);
        var panelDia11 = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), new[] { insumo }, movimientos, hastaUtc, hastaDia11Utc);
        Assert.Equal(1m, Assert.Single(panelDia11.Consumos).Cantidad);
        Assert.Equal(1m / 5m, Assert.Single(panelDia11.Rotaciones).Valor);
    }

    [Fact]
    public void RotacionInfiereSaldoInicialSinMovimientoPrevio()
    {
        var desde = new DateTime(2025, 3, 1, 3, 0, 0, DateTimeKind.Utc);
        var hasta = desde.AddDays(1);
        var insumo = new Insumo { Id = "cera", StockActual = 6m };
        var movimientos = new[]
        {
            new MovimientoStock { InsumoId = "cera", Fecha = desde.AddHours(12), Tipo = nameof(TipoMovimientoStock.ConsumoEtapa), Cantidad = -4m, SaldoResultante = 6m }
        };

        Assert.Equal(0.5m, EstadisticasCalculo.Rotacion(insumo, movimientos, desde, hasta));
    }
}
