using Firebase.Models;
using Firebase.Services;
using Firebase.Utils;

namespace Firebase.Tests.Services;

public class EstadisticasCalculoTests
{
    [Fact]
    public void PromedioUsaCohorteYPagosHastaCorteNoPeriodoDeCobro()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var corte = desde.AddDays(10);
        var lavados = new[] {
            new Lavado { Id = "1", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = desde, Pago = new PagoLavado { Pagos = new() {
                new DetallePago { Id = "a", Monto = 10, Fecha = desde.AddDays(-1) },
                new DetallePago { Id = "b", Monto = 30, Fecha = desde.AddDays(3) },
                new DetallePago { Id = "c", Monto = 100, Fecha = corte.AddTicks(1) } } } },
            new Lavado { Id = "2", ClienteId = "c", VehiculoId = "v", Estado = "RealizadoParcialmente", TiempoFinalizacion = desde.AddHours(1), Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "e", Monto = 10, Fecha = desde.AddDays(2) } } } },
            new Lavado { Id = "3", ClienteId = "c", VehiculoId = "v", Estado = "Cancelado", TiempoFinalizacion = desde, Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "d", Monto = 900, Fecha = desde } } } }
        };
        var resultado = EstadisticasCalculo.CobrosGraficos(lavados, desde, desde.AddDays(1), corte);
        Assert.Equal(25m, resultado.PromedioFinalizados);
        Assert.Equal(corte, resultado.CorteUtc);
        Assert.Equal(900m, Assert.Single(resultado.PorDia).Monto);
        lavados[1].Pago = null!;
        Assert.Equal(20m, EstadisticasCalculo.CobrosGraficos(lavados, desde, desde.AddDays(1), corte).PromedioFinalizados);
        Assert.Null(EstadisticasCalculo.CobrosGraficos(Array.Empty<Lavado>(), desde, desde.AddDays(1), corte).PromedioFinalizados);
    }

    [Fact]
    public void CobrosDesconocidosDuplicadosYFechasInvalidasNoInventanTotales()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var pagos = new[] {
            new DetallePago { Id = "repetido", Monto = 1, Fecha = desde, MedioPago = "MedioDesconocido" },
            new DetallePago { Id = "repetido", Monto = 2, Fecha = desde.AddDays(2), MedioPago = "MedioDesconocido" },
            new DetallePago { Id = "", Monto = 3, Fecha = desde, MedioPago = "Efectivo" },
            new DetallePago { Id = "fecha", Monto = 4, Fecha = default }
        };
        var r = EstadisticasCalculo.CobrosGraficos(new[] { new Lavado { Id = "1", ClienteId = "c", VehiculoId = "v", Estado = "Pendiente", Pago = new PagoLavado { Pagos = pagos.ToList() } } }, desde, desde.AddDays(1), desde.AddDays(3));
        Assert.Null(Assert.Single(r.PorDia).Monto);
        Assert.Equal(2, r.Anomalias);
        Assert.Equal(1, r.FechasInvalidas);
        Assert.Contains(r.PorMedio, m => m.Medio == "Desconocido" && m.Monto == null);
    }

    [Theory]
    [InlineData("Efectivo", "Efectivo")]
    [InlineData("Tarjeta de Débito", "Tarjeta de Débito")]
    [InlineData("TarjetaDebito", "Tarjeta de Débito")]
    [InlineData("Tarjeta de Crédito", "Tarjeta de Crédito")]
    [InlineData("TarjetaCredito", "Tarjeta de Crédito")]
    [InlineData("Transferencia Bancaria", "Transferencia Bancaria")]
    [InlineData("Transferencia", "Transferencia Bancaria")]
    [InlineData("MercadoPago", "MercadoPago")]
    [InlineData("QR", "MercadoPago")]
    [InlineData("Otro", "Otro")]
    [InlineData("", "Desconocido")]
    [InlineData("CriptoInexistente", "Desconocido")]
    public void NormalizarMedioPagoReconoceCanonicosYAlias(string entrada, string esperado)
    {
        Assert.Equal(esperado, EstadisticasCalculo.NormalizarMedioPago(entrada));
    }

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
        var consumoDia11 = Assert.Single(panelDia11.Consumos);
        Assert.Equal(1m, consumoDia11.Cantidad);
        Assert.Equal("unidad", consumoDia11.Unidad);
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

    [Fact]
    public void DemandaResuelveNombreDePaqueteDesdeCatalogoYDesdeOtrosLavadosCuandoFalta()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var lavados = new[]
        {
            new Lavado
            {
                Id = "l1",
                ClienteId = "c1",
                VehiculoId = "v1",
                Estado = "Realizado",
                TiempoFinalizacion = desde,
                Servicios = [new ServicioEnLavado { ServicioId = "s1", ServicioNombre = "Lavado", Estado = "Realizado", PaqueteId = "paq-sin-nombre", PaqueteNombre = null }]
            },
            new Lavado
            {
                Id = "l2",
                ClienteId = "c2",
                VehiculoId = "v2",
                Estado = "Realizado",
                TiempoFinalizacion = desde.AddHours(1),
                Servicios = [new ServicioEnLavado { ServicioId = "s1", ServicioNombre = "Lavado", Estado = "Realizado", PaqueteId = "paq-mixto", PaqueteNombre = null }]
            },
            new Lavado
            {
                Id = "l3",
                ClienteId = "c3",
                VehiculoId = "v3",
                Estado = "Realizado",
                TiempoFinalizacion = desde.AddHours(2),
                Servicios = [new ServicioEnLavado { ServicioId = "s1", ServicioNombre = "Lavado", Estado = "Realizado", PaqueteId = "paq-mixto", PaqueteNombre = "Combo Premium" }]
            }
        };
        var catalogo = new Dictionary<string, string>(StringComparer.Ordinal) { ["paq-sin-nombre"] = "Lavado Completo" };

        var demanda = EstadisticasCalculo.Demanda(lavados, desde, desde.AddDays(1), null, catalogo);

        Assert.Equal("Lavado Completo", Assert.Single(demanda.Paquetes, p => p.Id == "paq-sin-nombre").Nombre);
        Assert.Equal("Combo Premium", Assert.Single(demanda.Paquetes, p => p.Id == "paq-mixto").Nombre);
        Assert.Equal("Lavado Completo", Assert.Single(demanda.Detalle, d => d.LavadoId == "l1" && d.Categoria == "Paquete").ItemNombre);
        Assert.Equal("Combo Premium", Assert.Single(demanda.Detalle, d => d.LavadoId == "l2" && d.Categoria == "Paquete").ItemNombre);
    }
}
