using Firebase.Models;
using Firebase.Services;

namespace Firebase.Tests.Services;

public class HistorialPagosServiceTests
{
    private static Lavado[] Datos() => new[] {
        new Lavado { Id="l", Estado="Realizado", ClienteId="c", VehiculoId="v", Pago=new PagoLavado { Pagos=new() {
            new DetallePago { Id="1", Fecha=new DateTime(2025,1,1,3,0,0,DateTimeKind.Utc), Monto=10, MedioPago="Efectivo" },
            new DetallePago { Id="2", Fecha=new DateTime(2025,1,2,2,59,59,DateTimeKind.Utc), Monto=20, MedioPago="Efectivo" },
            new DetallePago { Id="3", Fecha=new DateTime(2025,1,2,3,0,0,DateTimeKind.Utc), Monto=30, MedioPago="Transferencia" }
        } } }
    };

    [Fact]
    public void PaginaResultadosFiltradosSinAlterarElTotal()
    {
        var lavados = new[] { new Lavado { Id = "l", Estado = "Realizado", ClienteId = "c", VehiculoId = "v", Pago = new PagoLavado { Pagos = Enumerable.Range(1, 55)
            .Select(i => new DetallePago { Id = i.ToString("D2"), Fecha = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc), Monto = i, MedioPago = "Efectivo" }).ToList() } } };
        var filtros = new FiltrosHistorialPagos { MedioPago = "Efectivo", MontoMinimo = 3, Orden = "montoAsc", Pagina = 2 };
        var resultado = HistorialPagosService.Calcular(lavados, filtros);
        Assert.Equal(25, resultado.Pagos.Length);
        Assert.Equal(Enumerable.Range(28, 25).Select(i => i.ToString("D2")), resultado.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(53, resultado.CantidadTotal);
        Assert.Equal(Enumerable.Range(3, 53).Sum(), resultado.Total);
        filtros.Pagina = int.MaxValue;
        resultado = HistorialPagosService.Calcular(lavados, filtros);
        Assert.Equal(3, resultado.Filtros.Pagina);
        Assert.Equal(3, resultado.Pagos.Length);
        Assert.Equal(53, resultado.CantidadTotal);
    }

    [Fact]
    public void FiltraPagosIndividualesPorFechaMedioYMontosYTotaliza()
    {
        var resultado = HistorialPagosService.Calcular(Datos(), new FiltrosHistorialPagos { Desde=new DateTime(2025,1,1), Hasta=new DateTime(2025,1,1), MedioPago="Efectivo", MontoMinimo=10, MontoMaximo=20, Orden="montoAsc" });
        Assert.Equal(new[] { "1", "2" }, resultado.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(30, resultado.Total);
    }

    [Fact]
    public void FechasExtremasSeConviertenSinExcepcion()
    {
        var maximo = HistorialPagosService.Calcular(Datos(), new FiltrosHistorialPagos { Desde = DateTime.MaxValue.Date });
        Assert.Empty(maximo.Pagos);
        Assert.Equal(0, maximo.CantidadTotal);
        Assert.Equal(0, maximo.Total);
        var minimo = HistorialPagosService.Calcular(Datos(), new FiltrosHistorialPagos { Desde = DateTime.MinValue });
        Assert.Equal(new[] { "3", "2", "1" }, minimo.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(3, minimo.CantidadTotal);
        Assert.Equal(60, minimo.Total);
        var hasta = HistorialPagosService.Calcular(Datos(), new FiltrosHistorialPagos { Hasta = DateTime.MaxValue.Date.AddDays(-1) });
        Assert.Equal(new[] { "3", "2", "1" }, hasta.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(3, hasta.CantidadTotal);
        Assert.Equal(60, hasta.Total);
    }

    [Fact]
    public void FiltraMedioSinDistinguirMayusculasYOrdena()
    {
        var asc = HistorialPagosService.Calcular(Datos(), new FiltrosHistorialPagos { MedioPago = " eFeCtIvO ", Orden = "fechaAsc" });
        Assert.Equal(new[] { "1", "2" }, asc.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(2, asc.CantidadTotal);
        Assert.Equal(30, asc.Total);
        var desc = HistorialPagosService.Calcular(Datos(), new FiltrosHistorialPagos { Orden = "montoDesc" });
        Assert.Equal(new[] { "3", "2", "1" }, desc.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(3, desc.CantidadTotal);
        Assert.Equal(60, desc.Total);
    }

    [Fact]
    public void PorDefectoOrdenaPorFechaDescendenteYPermiteEstadoVacio()
    {
        var todos = HistorialPagosService.Calcular(Datos(), new FiltrosHistorialPagos());
        Assert.Equal(new[] { "3", "2", "1" }, todos.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(60, todos.Total);
        var vacio = HistorialPagosService.Calcular(Datos(), new FiltrosHistorialPagos { MedioPago="Inexistente" });
        Assert.Empty(vacio.Pagos);
        Assert.Equal(0, vacio.Total);
    }
}
