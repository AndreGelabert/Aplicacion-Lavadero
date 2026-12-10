using Firebase.Models;
using Firebase.Services;

namespace Firebase.Tests.Services;

public class InformesServiceTests
{
    [Fact]
    public void DemandaComparteCohorteFinalizadaYCuentaFaltantes()
    {
        var inicio = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        Lavado L(string id, string estado, DateTime? fecha) => new() { Id = id, ClienteId = "c", VehiculoId = "v", Estado = estado, TiempoFinalizacion = fecha, Servicios = [new ServicioEnLavado { ServicioId = "s", ServicioNombre = "Lavado", Estado = "Realizado", PaqueteId = "p", PaqueteNombre = "Paquete" }, new ServicioEnLavado { ServicioId = "", Estado = "Realizado" }] };
        var lavados = new[] { L("a", "Realizado", inicio), L("b", "RealizadoParcialmente", inicio.AddTicks(1)), L("c", "Realizado", inicio.AddDays(1)), L("d", "Realizado", inicio.AddTicks(-1)), L("e", "Cancelado", inicio), L("f", "Realizado", null) };
        var demanda = EstadisticasCalculo.Demanda(lavados, inicio, inicio.AddDays(1));
        var finalizados = InformesService.Finalizados(lavados, inicio, inicio.AddDays(1));
        Assert.Equal(2, finalizados.Lavados.Length);
        Assert.Equal(2, Assert.Single(demanda.Paquetes).Cantidad);
        Assert.Equal(2, Assert.Single(demanda.Servicios).Cantidad);
        Assert.Equal(2, demanda.ServiciosSinId);
        Assert.Equal(1, demanda.FinalizadosSinFecha);
    }

    [Fact]
    public void AgendaUsaInicioYEstadosExplicitos()
    {
        var inicio = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var datos = InformesService.Agenda([new() { Id = "a", InicioUtc = inicio, Estado = "Ausente" }, new() { Id = "b", InicioUtc = inicio.AddHours(1), Estado = "Pendiente" }, new() { Id = "c", InicioUtc = inicio.AddHours(2), Estado = "otro" }, new() { Id = "d", InicioUtc = inicio.AddDays(1), Estado = "Completado" }, new() { Id = "e", InicioUtc = default }, new() { Id = "f", InicioUtc = DateTime.SpecifyKind(inicio, DateTimeKind.Unspecified) }, new() { Id = "g", InicioUtc = inicio.AddTicks(-1) }], inicio, inicio.AddDays(1));
        Assert.Equal(new[] { "a", "b", "c" }, datos.Turnos.Select(t => t.Id));
        Assert.Equal(new[] { "Ausente", "Pendiente", "Desconocido" }, datos.Turnos.Select(t => t.Estado));
        Assert.Equal(2, datos.SinFecha);
        Assert.Equal(1, datos.Desconocidos);
    }

    [Fact]
    public void PagosUsanFechaIndividualYConservanValoresDesconocidos()
    {
        var inicio = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var lavado = new Lavado { Id = "orden", Estado = "Realizado", ClienteId = "c", VehiculoId = "v", Pago = new PagoLavado { Pagos = [new DetallePago { Id = "p", Fecha = inicio, Monto = -2, MedioPago = "" }, new DetallePago { Id = "fuera", Fecha = inicio.AddDays(1), Monto = 5 }, new DetallePago { Fecha = default }] } };
        var resultado = InformesService.Pagos([lavado], inicio, inicio.AddDays(1));
        var fila = Assert.Single(resultado.Pagos);
        Assert.Equal("orden", fila.Orden); Assert.Equal("p", fila.Id); Assert.Equal(-2, fila.Monto); Assert.Equal("Desconocido", fila.Medio); Assert.Equal(inicio, fila.Fecha);
        Assert.Equal(1, resultado.SinFecha);
    }

    [Fact]
    public void FinalizadosUsanFechaRealYCompartenCohorteConVisitas()
    {
        var inicio = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        Lavado L(string id, string estado, string cliente, DateTime? fecha) => new() { Id = id, Estado = estado, ClienteId = cliente, VehiculoId = "v", TiempoFinalizacion = fecha };
        var lavados = new[] { L("a", "Realizado", "c", inicio), L("b", "RealizadoParcialmente", "c", inicio.AddHours(1)), L("c", "Realizado", "", inicio.AddHours(2)), L("d", "Cancelado", "c", inicio), L("e", "Realizado", "c", inicio.AddDays(1)), L("f", "Realizado", "c", null), L("g", "Realizado", "c", inicio.AddTicks(-1)) };
        var resultado = InformesService.Finalizados(lavados, inicio, inicio.AddDays(1));
        Assert.Equal(new[] { "a", "b", "c" }, resultado.Lavados.Select(x => x.Orden));
        Assert.Equal(1, resultado.SinFecha);
        Assert.Equal(1, resultado.SinCliente);
        var visita = Assert.Single(resultado.Visitas);
        Assert.Equal("c", visita.ClienteId);
        Assert.Equal(2, visita.Cantidad);
    }

    [Firebase.Tests.Integration.LocalFirestoreFact]
    public async Task InventarioCuentaSoloMovimientosDelPeriodoInclusoCantidadCeroSinCatalogo()
    {
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder { ProjectId = "demo-informes-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var inicio = new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        async Task Registrar(string id, DateTime fecha, double cantidad) => await db.Collection("movimientosStock").Document(id).SetAsync(new Dictionary<string, object> { ["Id"] = id, ["InsumoId"] = "sin-catalogo", ["Fecha"] = fecha, ["Tipo"] = "MermaCancelacion", ["Cantidad"] = cantidad, ["SaldoResultante"] = 7.0 });
        await Registrar("antes", inicio.AddTicks(-10), 1);
        await Registrar("hasta", inicio.AddDays(1), 1);
        var servicio = new InformesService(db);
        var sinMovimientos = await servicio.Obtener("inventario", inicio, inicio.AddDays(1));
        Assert.False(sinMovimientos.HayMovimientosInventario);
        Assert.Empty(sinMovimientos.Balances);
        await Registrar("cero", inicio, 0);
        var conMovimiento = await servicio.Obtener("inventario", inicio, inicio.AddDays(1));
        Assert.True(conMovimiento.HayMovimientosInventario);
        var fila = Assert.Single(conMovimiento.Balances);
        Assert.Equal("sin-catalogo", fila.Insumo);
        Assert.Equal(0, fila.Entradas);
        Assert.Equal(0, fila.Salidas);
        Assert.Null(fila.Inicial);
        Assert.Null(fila.Final);
    }

    [Fact]
    public void InformeDeDesviosExponeEvidenciaConfirmadaSeparadaDeJustificaciones()
    {
        var propiedad = typeof(InformeVista).GetProperty("Desvios");
        Assert.NotNull(propiedad);
        Assert.NotNull(typeof(InformeVista).GetProperty("Justificaciones"));
    }

    [Fact]
    public void ConsumoAgrupaPorOrdenServicioEInsumoYFiltraFechas()
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var lavado = new Lavado { Id="orden", Estado="Realizado", ClienteId="c", VehiculoId="v", Servicios = new() { new ServicioEnLavado { ServicioId="servicio", ServicioNombre="Lavado", Etapas = new() { new EtapaEnLavado { EtapaId="etapa" } } } } };
        var movimientos = new[] {
            new MovimientoStock { Fecha=inicio, Tipo="ConsumoEtapa", ReferenciaId="orden_servicio_etapa", InsumoId="i", Cantidad=-2 },
            new MovimientoStock { Fecha=inicio.AddHours(1), Tipo="ConsumoEtapa", ReferenciaId="orden_servicio_servicio", InsumoId="i", Cantidad=-3 },
            new MovimientoStock { Fecha=inicio.AddDays(1), Tipo="ConsumoEtapa", ReferenciaId="orden_servicio_etapa", InsumoId="i", Cantidad=-9 },
            new MovimientoStock { Fecha=inicio, Tipo="IngresoManual", InsumoId="i", Cantidad=20 }
        };
        var reporte = InformesService.Consumo(movimientos, new[] { lavado }, new[] { new Insumo { Id="i", Nombre="Jabón", UnidadMedida="ml" } }, inicio, inicio.AddDays(1));
        var fila = Assert.Single(reporte);
        Assert.Equal("orden", fila.Orden); Assert.Equal("Lavado", fila.Servicio); Assert.Equal("Jabón", fila.Insumo); Assert.Equal("ml", fila.Unidad); Assert.Equal(5, fila.Cantidad);
    }

    [Fact]
    public void InventarioIncluyeCatalogoSinMovimientosYSaldosDesconocidos()
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var filas = InformesService.Inventario(Array.Empty<MovimientoStock>(), new[] { new Insumo { Id="i", Nombre="Jabón", StockActual=42 } }, inicio, inicio.AddDays(1));
        var fila = Assert.Single(filas);
        Assert.Equal("Jabón", fila.Insumo);
        Assert.Null((object?)fila.Inicial); Assert.Null((object?)fila.Final);
        Assert.Equal(0, fila.Entradas); Assert.Equal(0, fila.Salidas);
    }

    [Fact]
    public void InventarioNoInventaOrdenParaMovimientosSimultaneosNiUsaMermaSinEfecto()
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var movimientos = new[] {
            new MovimientoStock { InsumoId="i", Fecha=inicio, Cantidad=5, SaldoResultante=15 },
            new MovimientoStock { InsumoId="i", Fecha=inicio, Cantidad=-3, SaldoResultante=12 },
            new MovimientoStock { InsumoId="j", Fecha=inicio, Tipo="MermaCancelacion", Cantidad=0, SaldoResultante=99 }
        };
        var filas = InformesService.Inventario(movimientos, Array.Empty<Insumo>(), inicio, inicio.AddDays(1));
        Assert.Equal(2, filas.Length);
        Assert.Null((object?)filas[0].Inicial); Assert.Null((object?)filas[0].Final);
        Assert.Equal(5, filas[0].Entradas); Assert.Equal(3, filas[0].Salidas);
        Assert.Null((object?)filas[1].Inicial); Assert.Null((object?)filas[1].Final);
    }

    [Fact]
    public void InventarioRechazaSaldoInicialNegativo()
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fila = Assert.Single(InformesService.Inventario([new MovimientoStock { InsumoId = "i", Fecha = inicio, Cantidad = 5, SaldoResultante = 3 }], [], inicio, inicio.AddDays(1)));
        Assert.Null(fila.Inicial); Assert.Null(fila.Final);
        Assert.Equal(5, fila.Entradas); Assert.Equal(0, fila.Salidas);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void InventarioNoInfiereSaldosDeMovimientosCero(int caso)
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var movimientos = new List<MovimientoStock> { new() { InsumoId = "i", Fecha = inicio, Tipo = "IngresoManual", Cantidad = 0, SaldoResultante = 7 } };
        if (caso != 0) movimientos.Add(new MovimientoStock { InsumoId = "i", Fecha = inicio.AddHours(1), Tipo = caso == 1 ? "EgresoManual" : "MermaCancelacion", Cantidad = 0, SaldoResultante = 7 });
        var fila = Assert.Single(InformesService.Inventario(movimientos, [], inicio, inicio.AddDays(1)));
        Assert.Null(fila.Inicial); Assert.Null(fila.Final);
        Assert.Equal(0, fila.Entradas); Assert.Equal(0, fila.Salidas);
    }

    [Fact]
    public void JustificacionesIncluyenSoloConsumosConTextoEnElPeriodo()
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var movimientos = new[] {
            new MovimientoStock { Fecha=inicio, Tipo="ConsumoEtapa", InsumoId="i", ReferenciaId="orden_servicio_etapa", Cantidad=-2, Justificacion="Uso extra" },
            new MovimientoStock { Fecha=inicio, Tipo="ConsumoEtapa", InsumoId="i", Justificacion="  " },
            new MovimientoStock { Fecha=inicio, Tipo="IngresoManual", Justificacion="otro" },
            new MovimientoStock { Fecha=inicio.AddDays(1), Tipo="ConsumoEtapa", Justificacion="fuera" }
        };
        var fila = Assert.Single(InformesService.Justificaciones(movimientos, new[] { new Insumo { Id="i", Nombre="Jabón", UnidadMedida="ml" } }, inicio, inicio.AddDays(1)));
        Assert.Equal("orden_servicio_etapa", fila.Referencia); Assert.Equal("Jabón", fila.Insumo); Assert.Equal(2, fila.Cantidad); Assert.Equal("Uso extra", fila.Justificacion);
    }

    [Fact]
    public void InventarioNoAfirmaSaldosCuandoLaSecuenciaRegistradaEsInconsistente()
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var movimientos = new[] {
            new MovimientoStock { InsumoId="i", Fecha=inicio, Cantidad=5, SaldoResultante=15 },
            new MovimientoStock { InsumoId="i", Fecha=inicio.AddHours(1), Cantidad=-3, SaldoResultante=9 }
        };
        var fila = Assert.Single(InformesService.Inventario(movimientos, Array.Empty<Insumo>(), inicio, inicio.AddDays(1)));
        Assert.Null(fila.Inicial); Assert.Null(fila.Final);
        Assert.Equal(5, fila.Entradas); Assert.Equal(3, fila.Salidas);
    }

    [Fact]
    public void InventarioNoAfirmaSaldoFinalSiHayMovimientosPosterioresSimultaneos()
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var movimientos = new[] {
            new MovimientoStock { InsumoId="i", Fecha=inicio, Cantidad=5, SaldoResultante=15 },
            new MovimientoStock { InsumoId="i", Fecha=inicio.AddHours(1), Cantidad=-3, SaldoResultante=12 },
            new MovimientoStock { InsumoId="i", Fecha=inicio.AddHours(1), Cantidad=2, SaldoResultante=14 }
        };
        var fila = Assert.Single(InformesService.Inventario(movimientos, Array.Empty<Insumo>(), inicio, inicio.AddDays(1)));
        Assert.Null(fila.Inicial); Assert.Null(fila.Final);
    }

    [Fact]
    public void InventarioResumeEntradasSalidasYSaldoDelPeriodo()
    {
        var inicio = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var movimientos = new[] {
            new MovimientoStock { InsumoId="i", Fecha=inicio, Cantidad=5, SaldoResultante=15 },
            new MovimientoStock { InsumoId="i", Fecha=inicio.AddHours(1), Cantidad=-3, SaldoResultante=12 },
            new MovimientoStock { InsumoId="i", Fecha=inicio.AddDays(1), Cantidad=4, SaldoResultante=16 }
        };
        var fila = Assert.Single(InformesService.Inventario(movimientos, new[] { new Insumo { Id="i", Nombre="Jabón", UnidadMedida="ml" } }, inicio, inicio.AddDays(1)));
        Assert.Equal(10, fila.Inicial); Assert.Equal(5, fila.Entradas); Assert.Equal(3, fila.Salidas); Assert.Equal(12, fila.Final);
        Assert.Empty(InformesService.Inventario(movimientos, Array.Empty<Insumo>(), inicio.AddDays(2), inicio.AddDays(3)));
    }

    [Fact]
    public void PagosYFinalizadosNormalizanMediosYEnriquecenVehiculoYCliente()
    {
        var inicio = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var vehiculos = new Dictionary<string, Vehiculo>
        {
            ["v1"] = new() { Id = "v1", TipoVehiculo = "Auto", Marca = "Renault", Modelo = "Kwid", Color = "Rojo", Patente = "AD582IF" }
        };
        var lavados = new[]
        {
            new Lavado
            {
                Id = "orden-1",
                Estado = "Realizado",
                ClienteId = "c1",
                ClienteNombre = "Ruben Viera",
                VehiculoId = "v1",
                VehiculoPatente = "AD582IF",
                Precio = 25000m,
                TiempoFinalizacion = inicio,
                Pago = new PagoLavado
                {
                    Pagos =
                    [
                        new DetallePago { Id = "p1", Fecha = inicio, Monto = 15000m, MedioPago = "TarjetaDebito" },
                        new DetallePago { Id = "p2", Fecha = inicio.AddMinutes(5), Monto = 10000m, MedioPago = "Transferencia Bancaria" }
                    ]
                }
            }
        };

        var pagos = InformesService.Pagos(lavados, inicio, inicio.AddDays(1), vehiculos).Pagos;
        Assert.Collection(pagos,
            p => { Assert.Equal("Tarjeta de Débito", p.Medio); Assert.Equal("Ruben Viera", p.ClienteNombre); Assert.Equal("Renault Kwid Rojo - AD582IF", p.VehiculoDescripcion); },
            p => { Assert.Equal("Transferencia Bancaria", p.Medio); Assert.Equal("Ruben Viera", p.ClienteNombre); Assert.Equal("Renault Kwid Rojo - AD582IF", p.VehiculoDescripcion); });

        var finalizados = InformesService.Finalizados(lavados, inicio, inicio.AddDays(1), vehiculos).Lavados;
        var fin = Assert.Single(finalizados);
        Assert.Equal("Ruben Viera", fin.ClienteNombre);
        Assert.Equal("Renault Kwid Rojo - AD582IF", fin.VehiculoDescripcion);
        Assert.Equal(25000m, fin.Precio);
    }
}
