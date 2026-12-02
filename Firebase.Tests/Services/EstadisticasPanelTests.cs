using Firebase.Models;
using Firebase.Services;

namespace Firebase.Tests.Services;

public class EstadisticasPanelTests
{
    [Fact]
    public void RotacionEstimaPromedioPonderadoYSoloAceptaCadenaConsistente()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var insumo = new Insumo { Id = "a", StockActual = 6 };
        var movimientos = new[] {
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddDays(-1), Cantidad = 10, SaldoResultante = 10 },
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(12), Cantidad = -4, SaldoResultante = 6, Tipo = "ConsumoEtapa" },
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(18), Cantidad = 0, SaldoResultante = 10 }
        };
        decimal? Rotacion(MovimientoStock[] datos, Insumo producto) {
            var panel = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), new[] { producto }, datos, desde, desde.AddDays(1));
            var propiedad = panel.GetType().GetProperty("Rotaciones");
            Assert.NotNull(propiedad);
            var lista = Assert.IsAssignableFrom<System.Collections.IEnumerable>(propiedad.GetValue(panel));
            var item = Assert.Single(lista.Cast<object>());
            return (decimal?)item.GetType().GetProperty("Valor")!.GetValue(item);
        }
        Assert.Equal(0.5m, Rotacion(movimientos, insumo));
        Assert.Null(Rotacion(movimientos, new Insumo { Id = "a", StockActual = 7 }));
        Assert.Equal(0.5m, Rotacion(new[] { movimientos[1] }, insumo));
        Assert.Null(Rotacion(new[] { movimientos[0], movimientos[1], new MovimientoStock { InsumoId = "a", Fecha = movimientos[1].Fecha, Cantidad = 1, SaldoResultante = 7 } }, new Insumo { Id = "a", StockActual = 7 }));
        Assert.Null(Rotacion(new[] { new MovimientoStock { InsumoId = "a", Fecha = desde.AddDays(-1), Cantidad = 1, SaldoResultante = 0 } }, new Insumo { Id = "a", StockActual = 0 }));
    }

    [Fact]
    public void RotacionRespetaLimitesOrdenYConsumoNetoRegistrado()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var movimientos = new[] {
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddDays(1), Cantidad = -1, SaldoResultante = 7, Tipo = "ConsumoEtapa" },
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(12), Cantidad = 2, SaldoResultante = 8, Tipo = "ConsumoEtapa" },
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddDays(-1), Cantidad = 10, SaldoResultante = 10 },
            new MovimientoStock { InsumoId = "a", Fecha = desde, Cantidad = -4, SaldoResultante = 6, Tipo = "ConsumoEtapa" },
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(4), Cantidad = 0, SaldoResultante = 999, Tipo = "MermaCancelacion" }
        };
        var panel = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), new[] { new Insumo { Id = "a", StockActual = 7 } }, movimientos, desde, desde.AddDays(1));
        Assert.Equal(2m, Assert.Single(panel.Consumos).Cantidad);
        Assert.Equal(2m / 7m, Assert.Single(panel.Rotaciones).Valor);
    }

    [Fact]
    public void ConsumoNetoNegativoNoSePresentaComoCantidadDisponible()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var panel = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), new[] { new Insumo { Id = "a", Nombre = "Jabón", StockActual = 13 } },
            new[] {
                new MovimientoStock { InsumoId = "a", Fecha = desde.AddDays(-1), Cantidad = 10, SaldoResultante = 10 },
                new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(1), Cantidad = -1, SaldoResultante = 9, Tipo = "ConsumoEtapa" },
                new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(2), Cantidad = 4, SaldoResultante = 13, Tipo = "ConsumoEtapa" }
            }, desde, desde.AddDays(1));
        var consumo = Assert.Single(panel.Consumos);
        Assert.Equal("Jabón", consumo.Nombre);
        Assert.Null((object?)consumo.Cantidad);
    }

    [Fact]
    public void RotacionConConsumoNetoNegativoNoEstaDisponible()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var panel = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), new[] { new Insumo { Id = "a", StockActual = 13 } },
            new[] {
                new MovimientoStock { InsumoId = "a", Fecha = desde.AddDays(-1), Cantidad = 10, SaldoResultante = 10 },
                new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(1), Cantidad = -1, SaldoResultante = 9, Tipo = "ConsumoEtapa" },
                new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(2), Cantidad = 4, SaldoResultante = 13, Tipo = "ConsumoEtapa" }
            }, desde, desde.AddDays(1));
        Assert.Null(Assert.Single(panel.Rotaciones).Valor);
    }

    [Fact]
    public void RotacionRequiereSaldoInicialYCadenaSinEmpatesNiPromedioCero()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        decimal? Calcular(decimal stock, params MovimientoStock[] ms) => Assert.Single(EstadisticasPanel.Calcular(
            Array.Empty<Lavado>(), new[] { new Insumo { Id = "a", StockActual = stock } }, ms, desde, desde.AddDays(1)).Rotaciones).Valor;
        MovimientoStock M(DateTime fecha, decimal cantidad, decimal saldo) => new() { InsumoId = "a", Fecha = fecha, Cantidad = cantidad, SaldoResultante = saldo };
        Assert.Null(Calcular(0));
        Assert.Equal(0m, Calcular(2, M(desde, 2, 2)));
        Assert.Equal(0m, Calcular(2, M(desde.AddDays(-1), 2, 2)));
        Assert.Null(Calcular(0, M(desde.AddDays(-2), 2, 2), M(desde.AddDays(-1), -2, 0)));
        Assert.Null(Calcular(3, M(desde.AddDays(-1), 2, 2), M(desde.AddHours(1), 1, 3), M(desde.AddHours(1), -1, 2), M(desde.AddHours(2), 1, 3)));
        Assert.Null(Calcular(3, M(desde.AddDays(-1), 2, 2), M(desde.AddHours(1), 1, 4)));
    }

    [Firebase.Tests.Integration.LocalFirestoreFact]
    public async Task EstadisticasFirestoreLeeTiposNumericosYFechasRegistradas()
    {
        Assert.Equal("127.0.0.1:8190", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder { ProjectId = "demo-estadisticas-" + Guid.NewGuid().ToString("N")[..12], EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.Collection("insumos").Document("a").SetAsync(new Dictionary<string, object> { ["Id"] = "a", ["Nombre"] = "Jabón", ["StockActual"] = 6L });
        await db.Collection("movimientosStock").Document("z").SetAsync(new Dictionary<string, object> { ["InsumoId"] = "a", ["Fecha"] = desde.AddDays(-1), ["Cantidad"] = 10L, ["SaldoResultante"] = 10L, ["Tipo"] = "IngresoManual" });
        await db.Collection("movimientosStock").Document("a").SetAsync(new Dictionary<string, object> { ["InsumoId"] = "a", ["Fecha"] = desde.AddHours(12), ["Cantidad"] = -4.0, ["SaldoResultante"] = 6.0, ["Tipo"] = "ConsumoEtapa" });
        var panel = await new EstadisticasPanel(db).Obtener(desde, desde.AddDays(1));
        Assert.Equal(4m, Assert.Single(panel.Consumos).Cantidad);
        Assert.Equal(0.5m, Assert.Single(panel.Rotaciones).Valor);
    }

    [Fact]
    public void ConsolidaDatosDelPeriodoYConservaStockActual()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var hasta = desde.AddDays(2);
        var lavados = new[] {
            new Lavado { Id="1", Estado="Realizado", ClienteId="c", VehiculoId="v", FechaCreacion=desde, Pago=new PagoLavado { Pagos=new() { new DetallePago { Fecha=desde, Monto=50 }, new DetallePago { Fecha=hasta, Monto=99 } } } },
            new Lavado { Id="2", Estado="Pendiente", ClienteId="c", VehiculoId="v", FechaCreacion=hasta, Pago=new PagoLavado { Pagos=new() { new DetallePago { Fecha=desde.AddDays(1), Monto=25 } } } }
        };
        var insumos = new[] { new Insumo { Id="a", Nombre="Jabón", StockActual=2, StockMinimo=2 } };
        var movimientos = new[] { new MovimientoStock { InsumoId="a", Tipo="ConsumoEtapa", Cantidad=-3, Fecha=desde } };
        var panel = EstadisticasPanel.Calcular(lavados, insumos, movimientos, desde, hasta);
        Assert.Equal(1, panel.Lavados);
        Assert.Equal(75, panel.Facturacion);
        Assert.Single(panel.Alertas);
        Assert.Equal(3, Assert.Single(panel.Consumos).Cantidad);
    }

    [Fact]
    public void ConsumosConservanOrdenPrimerDuplicadoEIdsDesconocidos()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var insumos = new[] {
            new Insumo { Id = "a", Nombre = "Primero", UnidadMedida = "litros", Estado = "Inactivo" },
            new Insumo { Id = "a", Nombre = "Segundo", UnidadMedida = "kilos" }
        };
        var movimientos = new[] {
            new MovimientoStock { InsumoId = "z", Tipo = "ConsumoEtapa", Cantidad = -2, Fecha = desde },
            new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = -2, Fecha = desde },
            new MovimientoStock { InsumoId = "x", Tipo = "ConsumoEtapa", Cantidad = 1, Fecha = desde }
        };
        var consumos = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), insumos, movimientos, desde, desde.AddDays(1)).Consumos;
        Assert.Collection(consumos,
            c => { Assert.Equal("Primero", c.Nombre); Assert.Equal("litros", c.Unidad); Assert.Equal(2m, c.Cantidad); },
            c => { Assert.Equal("z", c.Nombre); Assert.Equal("", c.Unidad); Assert.Equal(2m, c.Cantidad); },
            c => { Assert.Equal("x", c.Nombre); Assert.Equal("", c.Unidad); Assert.Null(c.Cantidad); });
    }

    [Fact]
    public void ConsumoHistoricoConservaNombreYUnidadDeInsumoInactivo()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var panel = EstadisticasPanel.Calcular(Array.Empty<Lavado>(),
            new[] { new Insumo { Id = "a", Nombre = "Jabón", UnidadMedida = "litros", Estado = "Inactivo" } },
            new[] { new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = -2, Fecha = desde } },
            desde, desde.AddDays(1));
        var consumo = Assert.Single(panel.Consumos);
        Assert.Equal("Jabón", consumo.Nombre);
        Assert.Equal("litros", consumo.Unidad);
        Assert.Equal(0, panel.InsumosActivos);
        Assert.Empty(panel.Alertas);
    }

    [Fact]
    public void PeriodoCuentaRegistrosIncluidosCanceladosYParcialesYCobrosPorFechaEfectiva()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var hasta = desde.AddDays(1);
        var lavados = new[] {
            new Lavado { Id="1", Estado="Cancelado", ClienteId="c", VehiculoId="v", FechaCreacion=desde, Pago=new PagoLavado { Pagos=new() { new DetallePago { Fecha=desde, Monto=10 }, new DetallePago { Fecha=hasta, Monto=100 } } } },
            new Lavado { Id="2", Estado="RealizadoParcialmente", ClienteId="c", VehiculoId="v", FechaCreacion=hasta.AddTicks(-1), Pago=new PagoLavado { Pagos=new() { new DetallePago { Fecha=desde.AddTicks(-1), Monto=200 } } } },
            new Lavado { Id="3", Estado="Pendiente", ClienteId="c", VehiculoId="v", FechaCreacion=hasta, Pago=new PagoLavado { Pagos=new() { new DetallePago { Fecha=hasta.AddTicks(-1), Monto=20 } } } }
        };
        var panel = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), desde, hasta);
        Assert.Equal(2, panel.Lavados);
        Assert.Equal(30, panel.Facturacion);
        Assert.Equal(0, panel.InsumosActivos);
        Assert.Empty(panel.Alertas);
        Assert.Empty(panel.Consumos);
    }

    [Fact]
    public void SinDatosMuestraCeros()
    {
        var fecha = DateTime.UtcNow;
        var panel = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), fecha, fecha.AddDays(1));
        Assert.Equal(0, panel.Lavados);
        Assert.Equal(0, panel.Facturacion);
        Assert.Equal(0, panel.InsumosActivos);
        Assert.Empty(panel.Alertas);
        Assert.Empty(panel.Consumos);
    }

    [Fact]
    public void RotacionCalculaCuandoPrimerMovimientoOcurreDentroDelPeriodo()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var hasta = desde.AddDays(30);
        var insumo = new Insumo { Id = "shampoo", Nombre = "Shampoo neutro pH balanceado", StockActual = 13.78m };
        var movimientos = new[]
        {
            new MovimientoStock { InsumoId = "shampoo", Fecha = desde.AddDays(5), Tipo = "IngresoManual", Cantidad = 20m, SaldoResultante = 20m },
            new MovimientoStock { InsumoId = "shampoo", Fecha = desde.AddDays(15), Tipo = "ConsumoEtapa", Cantidad = -6.22m, SaldoResultante = 13.78m }
        };

        var panel = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), new[] { insumo }, movimientos, desde, hasta);

        Assert.Equal(6.22m, Assert.Single(panel.Consumos).Cantidad);
        var rotacion = Assert.Single(panel.Rotaciones).Valor;
        Assert.NotNull(rotacion);
        Assert.True(rotacion > 0m);
    }

    [Fact]
    public void RotacionSinMovimientosRetornaCeroConStockPositivoONullSinStock()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var hasta = desde.AddDays(1);

        Assert.Equal(0m, EstadisticasCalculo.Rotacion(new Insumo { Id = "a", StockActual = 5m }, Array.Empty<MovimientoStock>(), desde, hasta));
        Assert.Null(EstadisticasCalculo.Rotacion(new Insumo { Id = "a", StockActual = 0m }, Array.Empty<MovimientoStock>(), desde, hasta));
        Assert.Null(EstadisticasCalculo.Rotacion(new Insumo { Id = "a", StockActual = 5m }, new[] { new MovimientoStock { InsumoId = "a", Fecha = hasta.AddHours(1), Tipo = "IngresoManual", Cantidad = 5m, SaldoResultante = 5m } }, desde, hasta));
    }

    [Fact]
    public void RotacionToleraDerivaDecimalDeFirestoreYRechazaDiscrepanciaReal()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var hasta = desde.AddDays(1);
        var movimientos = new[]
        {
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(1), Tipo = "IngresoManual", Cantidad = 10m, SaldoResultante = 10m },
            new MovimientoStock { InsumoId = "a", Fecha = desde.AddHours(12), Tipo = "ConsumoEtapa", Cantidad = -6.22m, SaldoResultante = 3.78000001m }
        };

        var ok = EstadisticasCalculo.Rotacion(new Insumo { Id = "a", StockActual = 3.78m }, movimientos, desde, hasta);
        var discrepancia = EstadisticasCalculo.Rotacion(new Insumo { Id = "a", StockActual = 3.90m }, movimientos, desde, hasta);

        Assert.NotNull(ok);
        Assert.Null(discrepancia);
    }
}
