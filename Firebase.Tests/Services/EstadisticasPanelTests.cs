using Firebase.Models;
using Firebase.Services;

namespace Firebase.Tests.Services;

public class EstadisticasPanelTests
{
    [Fact]
    public void ComparacionSinPeriodoAnteriorRepresentableConservaActual()
    {
        var desde = new DateTime(1, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var lavado = new Lavado { Id = "a", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = desde, Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "p", Fecha = desde, Monto = 10 } } } };
        var panel = EstadisticasPanel.Calcular(new[] { lavado }, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(1), new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), true);
        Assert.Null((object?)panel.ComparacionDesdeUtc);
        Assert.Equal(1m, panel.ComparacionFinalizados!.Actual);
        Assert.Null(panel.ComparacionFinalizados.Anterior);
        Assert.Null(panel.ComparacionFinalizados.Diferencia);
        Assert.Equal(10m, panel.ComparacionCobros!.Actual);
        Assert.Null(panel.ComparacionCobros.Anterior);
        Assert.Null(panel.ComparacionCobros.Porcentaje);
    }

    [Fact]
    public void ComparacionRespetaLimitesYProtegeEconomia()
    {
        var desde = new DateTime(2025, 1, 2, 3, 0, 0, DateTimeKind.Utc);
        var lavados = new[] {
            new Lavado { Id = "a", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = desde.AddDays(-1), Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "p", Fecha = desde.AddDays(-1), Monto = 10 } } } },
            new Lavado { Id = "b", ClienteId = "c", VehiculoId = "v", Estado = "RealizadoParcialmente", TiempoFinalizacion = desde, Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "q", Fecha = desde, Monto = 20 } } } },
            new Lavado { Id = "c", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = desde.AddDays(1), Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "r", Fecha = desde.AddDays(1), Monto = 30 } } } }
        };
        var admin = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(1), desde, true);
        var propiedad = typeof(PanelEstadisticas).GetProperty("ComparacionFinalizados");
        Assert.NotNull(propiedad);
        dynamic comparacion = propiedad!.GetValue(admin)!;
        Assert.Equal(1m, (decimal)comparacion.Anterior);
        Assert.Equal(1m, (decimal)comparacion.Actual);
        Assert.Equal(0m, (decimal?)comparacion.Porcentaje);
        dynamic cobros = typeof(PanelEstadisticas).GetProperty("ComparacionCobros")!.GetValue(admin)!;
        Assert.Equal(100m, (decimal?)cobros.Porcentaje);
        var empleado = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(1), desde, false);
        Assert.Null(typeof(PanelEstadisticas).GetProperty("ComparacionCobros")!.GetValue(empleado));
        Assert.Equal(admin.LavadosActuales.Length, empleado.LavadosActuales.Length);
    }

    [Fact]
    public void ComparacionConCeroYFechaDePagoDesconocidaNoInventaVariaciones()
    {
        var desde = new DateTime(2025, 1, 2, 3, 0, 0, DateTimeKind.Utc);
        var lavado = new Lavado { Id = "a", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = desde,
            Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "p", Fecha = default, Monto = 10 } } } };
        var panel = EstadisticasPanel.Calcular(new[] { lavado }, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(1), desde, true);
        Assert.Equal(desde.AddDays(-1), panel.ComparacionDesdeUtc);
        Assert.Equal(desde, panel.ComparacionHastaUtc);
        Assert.Equal(1m, panel.ComparacionFinalizados!.Diferencia);
        Assert.Null(panel.ComparacionFinalizados.Porcentaje);
        Assert.Null(panel.ComparacionCobros!.Actual);
        Assert.Null(panel.ComparacionCobros.Anterior);
        Assert.Null(panel.ComparacionCobros.Porcentaje);
    }

    [Fact]
    public void ComparacionDistingueVacioPagosFaltantesYFechasFinalizacionInvalidas()
    {
        var desde = new DateTime(2025, 1, 2, 3, 0, 0, DateTimeKind.Utc);
        PanelEstadisticas Calcular(params Lavado[] lavados) => EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(1), desde, true);
        var vacio = Calcular();
        Assert.Equal(0m, vacio.ComparacionFinalizados!.Actual);
        Assert.Equal(0m, vacio.ComparacionCobros!.Actual);
        Assert.Equal(0m, vacio.ComparacionCobros.Anterior);
        Assert.Null(vacio.ComparacionCobros.Porcentaje);
        var faltante = Calcular(new Lavado { Id = "a", ClienteId = "c", VehiculoId = "v", Estado = "Pendiente" });
        Assert.Equal(0m, faltante.ComparacionCobros!.Actual);
        Assert.Equal(0m, faltante.ComparacionCobros.Anterior);
        var conPagosYPendiente = Calcular(
            new Lavado { Id = "a", ClienteId = "c", VehiculoId = "v", Estado = "Pendiente" },
            new Lavado { Id = "b", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = desde, Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "p1", Fecha = desde, Monto = 150m, MedioPago = "Tarjeta de Débito" } } } });
        Assert.Equal(150m, conPagosYPendiente.ComparacionCobros!.Actual);
        var invalida = Calcular(new Lavado { Id = "a", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = null, Pago = new PagoLavado { Pagos = new() { new DetallePago { Id = "p", Fecha = desde, Monto = 10 } } } });
        Assert.Null(invalida.ComparacionFinalizados!.Actual);
        Assert.Null(invalida.ComparacionFinalizados.Anterior);
        Assert.Null(invalida.ComparacionFinalizados.Diferencia);
        Assert.Null(invalida.ComparacionFinalizados.Porcentaje);
        Assert.Equal(10m, invalida.ComparacionCobros!.Actual);
    }

    [Fact]
    public void DemandaSeparaPaquetesYServiciosRealizadosEnCohorte()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        Lavado L(string id, string estado, DateTime? fecha, params ServicioEnLavado[] servicios) => new() { Id = id, ClienteId = "c", VehiculoId = "v", Estado = estado, TiempoFinalizacion = fecha, Servicios = servicios.ToList() };
        ServicioEnLavado S(string id, string estado, string? paquete = null) => new() { ServicioId = id, ServicioNombre = id, Estado = estado, PaqueteId = paquete };
        var lavados = new[] { L("a", "RealizadoParcialmente", desde, S("s", "Realizado", "p"), S("s", "Realizado", "p"), S("x", "Cancelado", "p"), S("", "Realizado"), S("z", "Pendiente")), L("b", "Realizado", desde.AddDays(1), S("fuera", "Realizado", "q")), L("c", "Cancelado", desde, S("fuera", "Realizado")), L("d", "Realizado", null, S("fuera", "Realizado")) };
        var panel = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(1), desde, false);
        var filas = panel.Demanda.Detalle;
        Assert.Equal(3, filas.Length);
        Assert.Equal(2, filas.Count(f => f.LavadoId == "a" && f.Categoria == "Servicio" && f.ItemId == "s" && f.Cantidad == 1));
        Assert.Single(filas, f => f.LavadoId == "a" && f.Categoria == "Paquete" && f.ItemId == "p" && f.Cantidad == 1);
        Assert.Equal(panel.Demanda.Servicios.Single().Cantidad, filas.Where(f => f.Categoria == "Servicio" && f.ItemId == "s").Sum(f => f.Cantidad));
        Assert.Equal(panel.Demanda.Paquetes.Single().Cantidad, filas.Where(f => f.Categoria == "Paquete" && f.ItemId == "p").Sum(f => f.Cantidad));
        Assert.Equal(2, Assert.Single(panel.Demanda.Servicios, s => s.Id == "s").Cantidad);
        Assert.Equal(1, Assert.Single(panel.Demanda.Paquetes, p => p.Id == "p").Cantidad);
        Assert.Equal(1, panel.Demanda.ServiciosSinId);
        Assert.Equal(1, panel.Demanda.EstadosDesconocidos);
        Assert.DoesNotContain(panel.Demanda.Servicios, s => s.Id == "x" || s.Id == "fuera");
        Assert.Equal(1, panel.Demanda.FinalizadosSinFecha);
    }

    [Fact]
    public void SeriesRespetanFechaArgentinaAnomaliasYAcceso()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var lavados = new[] {
            new Lavado { Id = "a", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = desde.AddHours(23), Pago = new PagoLavado { Pagos = new() {
                new DetallePago { Id = "p1", Fecha = desde.AddHours(23), Monto = 10, MedioPago = "Efectivo" },
                new DetallePago { Id = "p2", Fecha = desde.AddDays(1), Monto = 20, MedioPago = "Transferencia" } } } },
            new Lavado { Id = "b", ClienteId = "c", VehiculoId = "v", Estado = "RealizadoParcialmente", TiempoFinalizacion = desde.AddDays(1), Pago = new PagoLavado { Pagos = new() {
                new DetallePago { Id = "p3", Fecha = desde.AddDays(1), Monto = -1, MedioPago = "Efectivo" } } } },
            new Lavado { Id = "c", ClienteId = "c", VehiculoId = "v", Estado = "Cancelado", TiempoFinalizacion = desde },
            new Lavado { Id = "d", ClienteId = "c", VehiculoId = "v", Estado = "Realizado" }
        };
        var panel = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(2), desde.AddDays(3), true);
        Assert.Collection(panel.FinalizadosPorDia,
            d => { Assert.Equal(new DateTime(2025, 1, 1), d.Fecha); Assert.Equal(1, d.Realizados); Assert.Equal(0, d.Parciales); },
            d => { Assert.Equal(new DateTime(2025, 1, 2), d.Fecha); Assert.Equal(0, d.Realizados); Assert.Equal(1, d.Parciales); });
        Assert.Equal(1, panel.Operativo!.FinalizadosSinFechaValida);
        Assert.NotNull(panel.CobrosGraficos);
        Assert.Collection(panel.CobrosGraficos!.PorDia,
            d => { Assert.Equal(new DateTime(2025, 1, 1), d.Fecha); Assert.Equal(10m, d.Monto); },
            d => { Assert.Equal(new DateTime(2025, 1, 2), d.Fecha); Assert.Null(d.Monto); });
        Assert.Collection(panel.CobrosGraficos.PorMedio,
            m => { Assert.Equal("Efectivo", m.Medio); Assert.Null(m.Monto); },
            m => { Assert.Equal("Transferencia Bancaria", m.Medio); Assert.Equal(20m, m.Monto); });
        Assert.Null(panel.CobrosGraficos.PromedioFinalizados);
        var operativo = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(2), desde.AddDays(3), false);
        Assert.Null(operativo.CobrosGraficos);
        Assert.Null(operativo.Facturacion);
        Assert.Equal(panel.FinalizadosPorDia, operativo.FinalizadosPorDia);
    }

    [Fact]
    public void TurnosHoyRespetaMedianocheArgentinaOrdenYLimite()
    {
        var ahora = new DateTime(2025, 1, 2, 2, 0, 0, DateTimeKind.Utc);
        var finHoy = new DateTime(2025, 1, 2, 3, 0, 0, DateTimeKind.Utc);
        var turnos = Enumerable.Range(0, 12).Select(i => new Turno { Id = i.ToString("D2"), Estado = "Pendiente", InicioUtc = ahora.AddMinutes(i + 1) }).Reverse().Concat(new[] {
            new Turno { Id = "ahora", Estado = "Pendiente", InicioUtc = ahora },
            new Turno { Id = "ultimo", Estado = "Pendiente", InicioUtc = finHoy.AddTicks(-1) },
            new Turno { Id = "mañana", Estado = "Pendiente", InicioUtc = finHoy },
            new Turno { Id = "cancelado", Estado = "Cancelado", InicioUtc = ahora.AddSeconds(1) },
            new Turno { Id = "sin-zona", Estado = "Pendiente", InicioUtc = DateTime.SpecifyKind(ahora.AddSeconds(1), DateTimeKind.Unspecified) }
        }).ToArray();
        var panel = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), turnos, ahora.AddDays(-20), ahora.AddDays(-19), ahora, false);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => i.ToString("D2")), panel.TurnosHoy.Select(t => t.Id));
        var limites = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), turnos.Where(t => t.Id is "ahora" or "ultimo" or "mañana" or "cancelado" or "sin-zona"), ahora.AddDays(-20), ahora.AddDays(-19), ahora, false);
        Assert.Equal("ultimo", Assert.Single(limites.TurnosHoy).Id);
    }

    [Fact]
    public void DetalleActualEsLimitadoIndependienteDelPeriodoYSinEconomia()
    {
        var ahora = new DateTime(2025, 1, 1, 15, 0, 0, DateTimeKind.Utc);
        var lavados = Enumerable.Range(0, 12).Select(i => new Lavado { Id = i.ToString("D2"), ClienteId = "c", VehiculoId = "v", Estado = "Pendiente", FechaCreacion = ahora.AddDays(-i), ClienteNombre = "Cliente", Precio = 987 }).ToArray();
        var turnos = new[] { new Turno { Id = "hoy", Estado = "Pendiente", InicioUtc = ahora.AddHours(1), ClienteNombre = "Persona", PrecioAcordado = 999 }, new Turno { Id = "mañana", Estado = "Pendiente", InicioUtc = ahora.AddDays(1) }, new Turno { Id = "pasado", Estado = "Pendiente", InicioUtc = ahora.AddHours(-1) } };
        var panel = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), turnos, ahora.AddDays(-30), ahora.AddDays(-29), ahora, false);
        var lavadosDetalle = Assert.IsAssignableFrom<System.Collections.IEnumerable>(panel.GetType().GetProperty("LavadosActuales")?.GetValue(panel));
        var elementos = lavadosDetalle.Cast<object>().ToArray();
        Assert.Equal(10, elementos.Length);
        Assert.Equal("11", elementos[0].GetType().GetProperty("Id")!.GetValue(elementos[0]));
        Assert.Null(elementos[0].GetType().GetProperty("Precio"));
        var turnosDetalle = Assert.IsAssignableFrom<System.Collections.IEnumerable>(panel.GetType().GetProperty("TurnosHoy")?.GetValue(panel));
        var turno = Assert.Single(turnosDetalle.Cast<object>());
        Assert.Equal("hoy", turno.GetType().GetProperty("Id")!.GetValue(turno));
        Assert.Null(turno.GetType().GetProperty("PrecioAcordado"));
        Assert.Null(panel.Facturacion);
    }

    [Fact]
    public void PanelIntegraTurnosYNoCalculaCobrosSinAutorizacion()
    {
        var metodo = typeof(EstadisticasPanel).GetMethods().SingleOrDefault(m => m.Name == "Calcular" && m.GetParameters().Length == 8);
        Assert.NotNull(metodo);
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var lavados = new[] { new Lavado { Id = "1", ClienteId = "c", VehiculoId = "v", Estado = "Realizado", TiempoFinalizacion = desde, FechaCreacion = desde, Pago = new PagoLavado { Pagos = new() { new DetallePago { Fecha = desde, Monto = 50 } } } } };
        var turnos = new[] { new Turno { Estado = "Ausente", InicioUtc = desde } };
        var panel = (PanelEstadisticas)metodo.Invoke(null, new object[] { lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), turnos, desde, desde.AddDays(1), desde, false })!;
        Assert.Null(typeof(PanelEstadisticas).GetProperty("Facturacion")!.GetValue(panel));
        var operativo = Assert.IsType<EstadisticasOperativas>(typeof(PanelEstadisticas).GetProperty("Operativo")!.GetValue(panel));
        Assert.Equal(1, operativo.Realizados);
        Assert.Equal(1, operativo.TurnosAusentes);
    }

    [Fact]
    public void OperativoUsaFinalizacionYEstadosActualesConFaltantes()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        Lavado L(string estado, DateTime? fin) => new() { Id = "x", ClienteId = "c", VehiculoId = "v", Estado = estado, TiempoFinalizacion = fin, FechaCreacion = desde.AddDays(-10) };
        var lavados = new[] { L("Realizado", desde), L("RealizadoParcialmente", desde.AddDays(1).AddTicks(-1)),
            L("Realizado", desde.AddDays(1)), L("Cancelado", desde), L("Realizado", null), L("Realizado", DateTime.MinValue),
            L("Pendiente", null), L("EnProceso", null), L("extraño", null) };
        var r = EstadisticasCalculo.Operativo(lavados, Array.Empty<Turno>(), desde, desde.AddDays(1), desde);
        Assert.Equal(1, r.Realizados); Assert.Equal(1, r.Parciales);
        Assert.Equal(2, r.FinalizadosSinFechaValida); Assert.Equal(1, r.LavadosEstadoDesconocido);
        Assert.Equal(1, r.Pendientes); Assert.Equal(1, r.EnProceso);
        var otro = EstadisticasCalculo.Operativo(lavados, Array.Empty<Turno>(), desde.AddDays(10), desde.AddDays(11), desde);
        Assert.Equal(0, otro.Realizados); Assert.Equal(1, otro.Pendientes); Assert.Equal(1, otro.EnProceso);
    }

    [Fact]
    public void OperativoCuentaTurnosPorInicioYEstadoSinInferirAusencias()
    {
        var desde = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        Turno T(string estado, DateTime fecha) => new() { Estado = estado, InicioUtc = fecha };
        var turnos = new[] { T("Pendiente", desde), T("EnProceso", desde), T("Completado", desde), T("Cancelado", desde),
            T("Ausente", desde.AddDays(1).AddTicks(-1)), T("otro", desde), T("Pendiente", desde.AddDays(1)),
            T("Pendiente", desde.AddHours(2)), T("Ausente", default), T("Pendiente", DateTime.SpecifyKind(desde, DateTimeKind.Unspecified)) };
        var r = EstadisticasCalculo.Operativo(Array.Empty<Lavado>(), turnos, desde, desde.AddDays(1), desde);
        Assert.Equal(7, r.Turnos); Assert.Equal(2, r.TurnosPendientes); Assert.Equal(1, r.TurnosEnProceso);
        Assert.Equal(1, r.TurnosCompletados); Assert.Equal(1, r.TurnosCancelados); Assert.Equal(1, r.TurnosAusentes);
        Assert.Equal(1, r.TurnosEstadoDesconocido); Assert.Equal(2, r.TurnosSinFechaValida);
        Assert.Equal(2, r.ProximosTurnos);
        var otro = EstadisticasCalculo.Operativo(Array.Empty<Lavado>(), turnos, desde.AddDays(10), desde.AddDays(11), desde);
        Assert.Equal(0, otro.Turnos); Assert.Equal(2, otro.ProximosTurnos);
    }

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
    public void ConsumoNetoNegativoSeConserva()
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
        Assert.Equal(-3m, consumo.Cantidad);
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
        var consumo = Assert.Single(panel.Consumos);
        Assert.Equal("unidad", consumo.Unidad);
        Assert.Equal(4m, consumo.Cantidad);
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
        Assert.Equal(3m, Assert.Single(panel.Consumos).Cantidad);
    }

    [Theory]
    [InlineData("litros", "litros")]
    [InlineData("litros", "kilos")]
    [InlineData("", "")]
    public void ConsumoSinUnidadHistoricaNoInfiereCompatibilidad(string unidadActual, string otraUnidadActual)
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var insumos = new[] { new Insumo { Id = "a", UnidadMedida = unidadActual }, new Insumo { Id = "a", UnidadMedida = otraUnidadActual } };
        var movimientos = new[] { new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = -2, Fecha = desde, ReferenciaId = "r" }, new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = -3, Fecha = desde } };
        var consumo = Assert.Single(EstadisticasPanel.Calcular(Array.Empty<Lavado>(), insumos, movimientos, desde, desde.AddDays(1)).Consumos);
        Assert.Null(consumo.Cantidad);
        Assert.Equal("", consumo.Unidad);
    }

    [Fact]
    public void ConsumosConUnidadReconocidaSonNetosYSeparadosPorInsumo()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var insumos = new[] { new Insumo { Id = "a", UnidadMedida = "litros" }, new Insumo { Id = "b", UnidadMedida = "kg" }, new Insumo { Id = "c", UnidadMedida = "desconocida" } };
        var movimientos = new[] {
            new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = -5, Fecha = desde },
            new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = 2, Fecha = desde },
            new MovimientoStock { InsumoId = "a", Tipo = "ConsumoEtapa", Cantidad = -99, Fecha = desde.AddDays(1) },
            new MovimientoStock { InsumoId = "b", Tipo = "ConsumoEtapa", Cantidad = 4, Fecha = desde },
            new MovimientoStock { InsumoId = "c", Tipo = "ConsumoEtapa", Cantidad = -1, Fecha = desde }
        };
        var consumos = EstadisticasPanel.Calcular(Array.Empty<Lavado>(), insumos, movimientos, desde, desde.AddDays(1)).Consumos;
        Assert.Collection(consumos,
            c => { Assert.Equal("litros", c.Unidad); Assert.Equal(3m, c.Cantidad); },
            c => { Assert.Equal("kg", c.Unidad); Assert.Equal(-4m, c.Cantidad); },
            c => { Assert.Equal("", c.Unidad); Assert.Null(c.Cantidad); });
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
            c => { Assert.Equal("z", c.Nombre); Assert.Equal("", c.Unidad); Assert.Null(c.Cantidad); },
            c => { Assert.Equal("Primero", c.Nombre); Assert.Equal("", c.Unidad); Assert.Null(c.Cantidad); },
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
        Assert.Equal(2m, consumo.Cantidad);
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

    [Fact]
    public void CalculaFechaMinimaDisponibleYEnriqueceVehiculosEnOperacionActual()
    {
        var ahora = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);
        var vehiculos = new Dictionary<string, Vehiculo>
        {
            ["v1"] = new() { Id = "v1", TipoVehiculo = "Auto", Marca = "Renault", Modelo = "Kwid", Color = "Rojo", Patente = "AD582IF" }
        };
        var lavados = new[]
        {
            new Lavado { Id = "l1", Estado = "EnProceso", ClienteId = "c1", ClienteNombre = "Ruben Angel Viera", VehiculoId = "v1", VehiculoPatente = "AD582IF", FechaCreacion = new DateTime(2026, 11, 17, 4, 0, 0, DateTimeKind.Utc) }
        };
        var turnos = new[]
        {
            new Turno { Id = "t1", Estado = "Pendiente", ClienteNombre = "Ana", InicioUtc = ahora.AddHours(2), Vehiculos = [new VehiculoEnTurno { VehiculoId = "v1" }] }
        };
        var movimientos = new[]
        {
            new MovimientoStock { InsumoId = "i1", Fecha = new DateTime(2026, 11, 10, 2, 0, 0, DateTimeKind.Utc), Cantidad = 5, SaldoResultante = 5 } // 09/11 23:00 ART
        };

        var panel = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), movimientos, turnos, ahora.AddDays(-5), ahora.AddDays(1), ahora, false, vehiculos);

        Assert.Equal(new DateTime(2026, 11, 9), panel.FechaMinimaDisponible);
        Assert.Equal("Renault Kwid Rojo - AD582IF", Assert.Single(panel.LavadosActuales).VehiculoDescripcion);
        Assert.Equal("Renault Kwid Rojo - AD582IF", Assert.Single(panel.TurnosHoy).VehiculoDescripcion);
    }

    [Fact]
    public void RotacionConservaUnidadDeMedidaDelInsumo()
    {
        var desde = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var panel = EstadisticasPanel.Calcular(
            Array.Empty<Lavado>(),
            new[] { new Insumo { Id = "a", Nombre = "Shampoo", UnidadMedida = "litros", StockActual = 10m } },
            Array.Empty<MovimientoStock>(),
            desde,
            desde.AddDays(1));
        var rotacion = Assert.Single(panel.Rotaciones);
        Assert.Equal("litros", rotacion.UnidadMedida);
        Assert.Equal(0m, rotacion.Valor);
    }

    [Fact]
    public void PanelResuelveNombresDePaquetesDesdeCatalogo()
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
                Servicios = [new ServicioEnLavado { ServicioId = "s1", ServicioNombre = "Aspirado", Estado = "Realizado", PaqueteId = "ID_PAQ_1", PaqueteNombre = null }]
            }
        };
        var paquetes = new Dictionary<string, string>(StringComparer.Ordinal) { ["ID_PAQ_1"] = "Combo Full" };

        var panel = EstadisticasPanel.Calcular(lavados, Array.Empty<Insumo>(), Array.Empty<MovimientoStock>(), Array.Empty<Turno>(), desde, desde.AddDays(1), desde, false, null, paquetes);

        Assert.Equal("Combo Full", Assert.Single(panel.Demanda.Paquetes).Nombre);
    }
}
