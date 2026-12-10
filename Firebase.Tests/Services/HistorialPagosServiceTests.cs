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

    private static Google.Cloud.Firestore.FirestoreDb Db() =>
        (Google.Cloud.Firestore.FirestoreDb)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Google.Cloud.Firestore.FirestoreDb));

    [Fact]
    public async Task LecturasConcurrentesCompartenSoloLaBaseYAplicanFiltrosIndependientes()
    {
        var db = Db();
        var otraDb = Db();
        var gate = new TaskCompletionSource<IEnumerable<Lavado>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var otraGate = new TaskCompletionSource<IEnumerable<Lavado>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var otras = 0;
        Task<IEnumerable<Lavado>> Leer(Google.Cloud.Firestore.FirestoreDb current) {
            if (ReferenceEquals(current, db)) { Interlocked.Increment(ref reads); return gate.Task; }
            Interlocked.Increment(ref otras); return otraGate.Task;
        }
        var a = new HistorialPagosService(db, Leer).Obtener(new() { MedioPago = "Efectivo" });
        var b = new HistorialPagosService(db, Leer).Obtener(new() { MedioPago = "Transferencia" });
        var c = new HistorialPagosService(otraDb, Leer).Obtener(new());
        Assert.Equal(1, reads);
        Assert.Equal(1, otras);
        gate.SetResult(Datos());
        otraGate.SetResult(Array.Empty<Lavado>());
        var efectivo = await a;
        var transferencia = await b;
        Assert.Equal(30, efectivo.Total);
        Assert.Equal(new[] { "2", "1" }, efectivo.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(30, transferencia.Total);
        Assert.Equal(new[] { "3" }, transferencia.Pagos.Select(p => p.Pago.Id));
        Assert.Equal(0, (await c).Total);
    }

    [Fact]
    public async Task InicioSincronoLentoNoBloqueaOtraBase()
    {
        var db = Db();
        var otraDb = Db();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pending = new TaskCompletionSource<IEnumerable<Lavado>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IEnumerable<Lavado>> Leer(Google.Cloud.Firestore.FirestoreDb current)
        {
            if (ReferenceEquals(current, db)) { entered.Set(); release.Wait(); return pending.Task; }
            return Task.FromResult<IEnumerable<Lavado>>(Datos());
        }
        var lenta = Task.Run(() => new HistorialPagosService(db, Leer).Obtener(new()));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var otra = Task.Run(() => new HistorialPagosService(otraDb, Leer).Obtener(new()));
            Assert.Same(otra, await Task.WhenAny(otra, Task.Delay(TimeSpan.FromSeconds(2))));
            Assert.Equal(60, (await otra).Total);
        }
        finally { release.Set(); pending.TrySetResult(Array.Empty<Lavado>()); }
        Assert.Equal(0, (await lenta).Total);
    }

    [Fact]
    public async Task CancelacionCompartidaPermiteLecturaFresca()
    {
        var db = Db();
        var gate = new TaskCompletionSource<IEnumerable<Lavado>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        Task<IEnumerable<Lavado>> Leer(Google.Cloud.Firestore.FirestoreDb _) =>
            Interlocked.Increment(ref reads) == 1 ? gate.Task : Task.FromResult<IEnumerable<Lavado>>(Datos());
        var servicio = new HistorialPagosService(db, Leer);
        var a = servicio.Obtener(new());
        var b = servicio.Obtener(new());
        Assert.Equal(1, reads);
        gate.SetCanceled();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        Assert.Equal(60, (await servicio.Obtener(new())).Total);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task FalloCompartidoPermiteReintentoYLecturaFrescaInclusoSincrona()
    {
        var db = Db();
        var gate = new TaskCompletionSource<IEnumerable<Lavado>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        Task<IEnumerable<Lavado>> Leer(Google.Cloud.Firestore.FirestoreDb _) => ++reads switch {
            1 => gate.Task,
            2 => throw new InvalidOperationException("sincrono"),
            3 => Task.FromResult<IEnumerable<Lavado>>(Datos()),
            _ => Task.FromResult<IEnumerable<Lavado>>(Array.Empty<Lavado>())
        };
        var servicio = new HistorialPagosService(db, Leer);
        var a = servicio.Obtener(new());
        var b = servicio.Obtener(new());
        gate.SetException(new InvalidOperationException("fallo"));
        Assert.Equal("fallo", (await Assert.ThrowsAsync<InvalidOperationException>(() => a)).Message);
        Assert.Equal("fallo", (await Assert.ThrowsAsync<InvalidOperationException>(() => b)).Message);
        Assert.Equal("sincrono", (await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.Obtener(new()))).Message);
        Assert.Equal(60, (await servicio.Obtener(new())).Total);
        Assert.Equal(0, (await servicio.Obtener(new())).Total);
        Assert.Equal(4, reads);
    }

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
