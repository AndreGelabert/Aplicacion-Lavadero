using System.Security.Claims;
using System.Text.Json;
using Firebase.BackgroundServices;
using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Firebase.Tests.Integration;

public class ActualizacionPrecioIntegrationTests
{
    private sealed class TempProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class AuditRecorder : IAuditWriter
    {
        public List<(string UserId, string Action, string TargetId, string TargetType)> Events { get; } = new();

        public Task LogEvent(string userId, string userEmail, string action, string targetId, string targetType)
        {
            Events.Add((userId, action, targetId, targetType));
            return Task.CompletedTask;
        }

        public Task LogEvent(string userId, string userEmail, string action, string targetId, string targetType,
            Dictionary<string, string> antes, Dictionary<string, string> despues, string nombreHistorico = null!)
        {
            Events.Add((userId, action, targetId, targetType));
            return Task.CompletedTask;
        }

        public Task LogSessionEvent(string userId, string userEmail, string action, string targetId, string targetType)
        {
            Events.Add((userId, action, targetId, targetType));
            return Task.CompletedTask;
        }
    }

    private static FirestoreDb Db() => new FirestoreDbBuilder
    {
        ProjectId = "demo-precios-" + Guid.NewGuid().ToString("N")[..14],
        EmulatorDetection = EmulatorDetection.EmulatorOnly
    }.Build();

    private static ServicioController BuildController(FirestoreDb db, IMemoryCache cache, AuditRecorder audit)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "admin-1"),
                new Claim(ClaimTypes.Email, "admin@test.local")
            }, "test"))
        };
        context.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        var servicioService = new ServicioService(db);
        var actualizacionService = new ActualizacionPrecioService(db, servicioService, audit);
        var controller = new ServicioController(
            servicioService,
            audit,
            new TipoServicioService(db),
            new TipoVehiculoService(db),
            new VehiculoService(db),
            new ServicioQueryService(servicioService),
            new ServicioLifecycleService(servicioService, new PaqueteServicioService(db, servicioService, cache)),
            new ServicioFormService(servicioService),
            new ServicioTypeService(new TipoServicioService(db), new TipoVehiculoService(db)),
            actualizacionPrecioService: actualizacionService)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        controller.TempData = new TempDataDictionary(context, new TempProvider());
        return controller;
    }

    private static Servicio CrearServicioBase(string nombre = "Lavado Basico", decimal precio = 1000m, string tipo = "Lavado", string tipoVehiculo = "Auto") => new()
    {
        Id = "input-" + Guid.NewGuid().ToString("N")[..6],
        Nombre = nombre,
        Tipo = tipo,
        TipoVehiculo = tipoVehiculo,
        Descripcion = "Descripcion inicial",
        Estado = "Activo",
        Precio = precio,
        TiempoEstimado = 30
    };

    [LocalFirestoreFact]
    public async Task CU031_EdicionProgramada_GuardaOtrosCamposMantienePrecioYCreaPendiente()
    {
        var db = Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var audit = new AuditRecorder();
        var servicioService = new ServicioService(db);
        var original = CrearServicioBase();
        await servicioService.CrearServicio(original);
        var controller = BuildController(db, cache, audit);

        var fechaFutura = Firebase.Utils.TimeZoneHelper.ConvertirUtcAZonaApp(DateTime.UtcNow.AddDays(3)).ToString("yyyy-MM-dd");
        var editado = new Servicio
        {
            Id = original.Id,
            Nombre = "Lavado Completo",
            Tipo = original.Tipo,
            TipoVehiculo = original.TipoVehiculo,
            Descripcion = "Nueva descripcion",
            Estado = original.Estado,
            Precio = 1500m,
            TiempoEstimado = 45
        };

        var result = await controller.ActualizarServicioAjax(
            editado,
            EtapasJson: null,
            RecetaJson: null,
            ProgramarPrecio: true,
            FechaVigenciaPrecio: fechaFutura,
            HoraVigenciaPrecio: "10:00");

        Assert.IsType<PartialViewResult>(result);
        Assert.Equal("true", controller.Response.Headers["X-Form-Valid"].ToString());

        var enDb = await servicioService.ObtenerServicio(original.Id);
        Assert.NotNull(enDb);
        Assert.Equal("Lavado Completo", enDb!.Nombre);
        Assert.Equal("Nueva descripcion", enDb.Descripcion);
        Assert.Equal(45, enDb.TiempoEstimado);
        Assert.Equal(1000m, enDb.Precio); // Precio vigente permanece intacto

        var actualizacionService = new ActualizacionPrecioService(db, servicioService, audit);
        var pendientes = await actualizacionService.ObtenerPendientesAsync();
        var prog = Assert.Single(pendientes);
        Assert.Equal("Individual", prog.TipoAjuste);
        Assert.Equal("Pendiente", prog.Estado);
        Assert.Equal(1500m, Assert.Single(prog.ServiciosDetalle).PrecioNuevo);
        Assert.Contains(audit.Events, e => e.Action == "Programacion Precio Servicio" && e.TargetType == "ActualizacionPrecio");
        Assert.Contains(audit.Events, e => e.Action == "Actualizacion de servicio" && e.TargetType == "Servicio");
    }

    [LocalFirestoreFact]
    public async Task CU031_EdicionProgramada_RechazaFechaPasadaOPrecioIgualSinPersistir()
    {
        var db = Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var audit = new AuditRecorder();
        var servicioService = new ServicioService(db);
        var original = CrearServicioBase();
        await servicioService.CrearServicio(original);
        var controller = BuildController(db, cache, audit);

        var fechaPasada = Firebase.Utils.TimeZoneHelper.ConvertirUtcAZonaApp(DateTime.UtcNow.AddDays(-1)).ToString("yyyy-MM-dd");
        var intento = new Servicio
        {
            Id = original.Id,
            Nombre = "Cambio Rechazado",
            Tipo = original.Tipo,
            TipoVehiculo = original.TipoVehiculo,
            Descripcion = original.Descripcion,
            Estado = original.Estado,
            Precio = original.Precio, // igual al actual
            TiempoEstimado = original.TiempoEstimado
        };

        var result = await controller.ActualizarServicioAjax(
            intento,
            EtapasJson: null,
            RecetaJson: null,
            ProgramarPrecio: true,
            FechaVigenciaPrecio: fechaPasada,
            HoraVigenciaPrecio: "10:00");

        Assert.IsType<PartialViewResult>(result);
        Assert.Equal("false", controller.Response.Headers["X-Form-Valid"].ToString());
        Assert.True(controller.ModelState.ContainsKey("Precio"));
        Assert.True(controller.ModelState.ContainsKey("FechaVigenciaPrecio"));

        var enDb = await servicioService.ObtenerServicio(original.Id);
        Assert.Equal("Lavado Basico", enDb!.Nombre);
        Assert.Empty(await new ActualizacionPrecioService(db, servicioService, audit).ObtenerPendientesAsync());
        Assert.Empty(audit.Events);
    }

    [LocalFirestoreFact]
    public async Task CU111_CU112_CU113_FlujoCompletoMasivoWorkerCancelacionYPaquetes()
    {
        var db = Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var audit = new AuditRecorder();
        var servicioService = new ServicioService(db);
        var paqueteService = new PaqueteServicioService(db, servicioService, cache);
        var actualizacionService = new ActualizacionPrecioService(db, servicioService, audit);

        var s1 = CrearServicioBase("Lavado Uno", 1000m, "Lavado", "Auto");
        var s2 = CrearServicioBase("Lavado Dos", 2000m, "Estetica", "Auto");
        await servicioService.CrearServicio(s1);
        await servicioService.CrearServicio(s2);

        await db.Collection("paquetes_servicios").Document("pkg1").SetAsync(new Dictionary<string, object>
        {
            ["Nombre"] = "Combo Auto",
            ["Estado"] = "Activo",
            ["TipoVehiculo"] = "Auto",
            ["PorcentajeDescuento"] = 10.0,
            ["ServiciosIds"] = new[] { s1.Id, s2.Id }
        });

        // CU-111 inmediato (+10%): s1=1100, s2=2200 => suma 3300 - 10% = 2970
        var inmediato = await actualizacionService.EjecutarActualizacionMasivaAsync(new ActualizacionMasivaRequest
        {
            CriterioAlcance = "Todos",
            TipoValor = "Porcentaje",
            FactorAjuste = 10m,
            Programar = false
        }, "admin-1", "admin@test.local");

        Assert.True(inmediato.EsExitoso);
        Assert.Equal(2, inmediato.CantidadServicios);
        Assert.Equal(1100m, (await servicioService.ObtenerServicio(s1.Id))!.Precio);
        Assert.Equal(2200m, (await servicioService.ObtenerServicio(s2.Id))!.Precio);

        var preciosPaquete = await paqueteService.CalcularPreciosAsync(new[]
        {
            new PaqueteServicio { Id = "pkg1", Nombre = "Combo Auto", Estado = "Activo", TipoVehiculo = "Auto", PorcentajeDescuento = 10m, ServiciosIds = [s1.Id, s2.Id] }
        });
        Assert.Equal(2970m, preciosPaquete["pkg1"]);

        // CU-111 programado (+500 fijo sobre TipoServicio = Lavado)
        var t0 = DateTime.UtcNow;
        var fechaFutura = Firebase.Utils.TimeZoneHelper.ConvertirUtcAZonaApp(t0.AddDays(2)).ToString("yyyy-MM-dd");
        var programada = await actualizacionService.EjecutarActualizacionMasivaAsync(new ActualizacionMasivaRequest
        {
            CriterioAlcance = "TipoServicio",
            ValorCriterio = "Lavado",
            TipoValor = "MontoFijo",
            FactorAjuste = 500m,
            Programar = true,
            FechaVigencia = fechaFutura,
            HoraVigencia = "08:00"
        }, "admin-1", "admin@test.local", t0);

        Assert.True(programada.EsExitoso);
        Assert.True(programada.FueProgramada);
        Assert.Equal(1100m, (await servicioService.ObtenerServicio(s1.Id))!.Precio); // no cambia todavía

        // También programamos una segunda para cancelar (CU-113)
        var otra = await actualizacionService.ProgramarIndividualAsync(
            (await servicioService.ObtenerServicio(s2.Id))!,
            s2.Nombre,
            9999m,
            t0.AddDays(1),
            "admin-1",
            "admin@test.local",
            t0);

        // CU-113: cancelar la segunda
        var cancelResult = await actualizacionService.CancelarActualizacionProgramadaAsync(otra.Id, "admin-1", "admin@test.local", t0.AddMinutes(5));
        Assert.True(cancelResult.EsExitoso);

        // CU-112: ejecutar worker simulando t0 + 3 días -> solo aplica la primera (la cancelada se ignora)
        var workerRes = await actualizacionService.AplicarActualizacionesProgramadasAsync(t0.AddDays(3));
        Assert.Equal(1, workerRes.ProgramacionesAplicadas);
        Assert.Equal(1, workerRes.ServiciosActualizados);
        Assert.Equal(1600m, (await servicioService.ObtenerServicio(s1.Id))!.Precio);
        Assert.Equal(2200m, (await servicioService.ObtenerServicio(s2.Id))!.Precio);

        // Segunda corrida del worker es idempotente
        var workerRes2 = await actualizacionService.AplicarActualizacionesProgramadasAsync(t0.AddDays(4));
        Assert.Equal(0, workerRes2.ProgramacionesAplicadas);

        // Intentar cancelar la ya aplicada debe fallar con mensaje específico
        var cancelAplicada = await actualizacionService.CancelarActualizacionProgramadaAsync(programada.ActualizacionId!, "admin-1", "admin@test.local");
        Assert.False(cancelAplicada.EsExitoso);
        Assert.Equal("La actualización ya ha sido aplicada y no puede cancelarse.", cancelAplicada.MensajeError);
    }

    [LocalFirestoreFact]
    public async Task CU112_WorkerOmiteServiciosDadosDeBaja()
    {
        var db = Db();
        var audit = new AuditRecorder();
        var servicioService = new ServicioService(db);
        var actualizacionService = new ActualizacionPrecioService(db, servicioService, audit);

        var s1 = CrearServicioBase("Lavado Baja", 1000m);
        await servicioService.CrearServicio(s1);

        var t0 = DateTime.UtcNow;
        var prog = await actualizacionService.ProgramarIndividualAsync(s1, s1.Nombre, 2500m, t0.AddHours(2), "admin-1", "admin@test.local", t0);

        await db.Collection("servicios").Document(s1.Id).UpdateAsync("Estado", "Inactivo");

        var res = await actualizacionService.AplicarActualizacionesProgramadasAsync(t0.AddHours(3));
        Assert.Equal(1, res.ProgramacionesAplicadas);
        Assert.Equal(0, res.ServiciosActualizados);
        Assert.Equal(1, res.ServiciosOmitidos);
        Assert.Equal(1000m, (await servicioService.ObtenerServicio(s1.Id))!.Precio);
        Assert.Contains(audit.Events, e => e.UserId == "Sistema" && e.Action == "Aplicacion Automatica Precios Programados" && e.TargetId == prog.Id);
    }

    [LocalFirestoreFact]
    public void HostRegistration_RegistraActualizacionPrecioBackgroundService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Db());
        services.AddScoped<ServicioService>();
        services.AddScoped<IAuditWriter, AuditRecorder>();
        services.AddScoped<ActualizacionPrecioService>();
        TurnoHostRegistrations.AddBackgroundServices(services);

        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>();
        Assert.Contains(hosted, h => h is ActualizacionPrecioBackgroundService);
    }
}
