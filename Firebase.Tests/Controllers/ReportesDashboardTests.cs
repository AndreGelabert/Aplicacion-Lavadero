using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Firebase.Security;
using Firebase.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Firebase.Tests.Controllers;

public class ReportesDashboardTests
{
    [Fact]
    public async Task HttpAplicaPermisoYSeparaEconomiaPorRol()
    {
        var llamadas = new List<bool>();
        var sinTurnos = false;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = typeof(ReportesController).Assembly.FullName, EnvironmentName = "Development" });
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllersWithViews(o => o.Filters.Add<RenderDashboardSinLayout>()).AddApplicationPart(typeof(ReportesController).Assembly).AddControllersAsServices();
        foreach (var descriptor in builder.Services.Where(d => typeof(ControllerBase).IsAssignableFrom(d.ServiceType)).ToArray())
            builder.Services.Remove(descriptor);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.AddTransient(_ => ReportesController.CrearParaPruebas((desde, hasta, economia) => {
            llamadas.Add(economia);
            return Task.FromResult(new PanelEstadisticas { ComparacionDesdeUtc = desde.AddDays(-2), ComparacionHastaUtc = desde, ComparacionFinalizados = new(4, 2), ComparacionCobros = economia ? new(20, 10) : null, Operativo = EstadisticasCalculo.Operativo(Enumerable.Range(0, 7).Select(_ => new Firebase.Models.Lavado { Id = "x", ClienteId = "c", VehiculoId = "v", Estado = "Pendiente" }), sinTurnos ? Array.Empty<Firebase.Models.Turno>() : new[] { new Firebase.Models.Turno { InicioUtc = desde, Estado = "Pendiente" }, new Firebase.Models.Turno { InicioUtc = desde, Estado = "Pendiente" }, new Firebase.Models.Turno { InicioUtc = desde, Estado = "Cancelado" }, new Firebase.Models.Turno { InicioUtc = DateTime.MinValue, Estado = "Pendiente" } }, desde, hasta, desde), Consumos = new[] { new ConsumoPanel { Nombre = "Jabón", Unidad = "litros", Cantidad = 2 }, new ConsumoPanel { Nombre = "Sin unidad", Unidad = "", Cantidad = 3 } }, Facturacion = economia ? 12345m : null, FinalizadosPorDia = sinTurnos ? Array.Empty<FinalizadosDia>() : new[] { new FinalizadosDia(new DateTime(2025, 1, 2), 2, 1) }, CobrosGraficos = economia ? new GraficosCobros(sinTurnos ? Array.Empty<CobrosDia>() : new[] { new CobrosDia(new DateTime(2025, 1, 2), 1, 100m), new CobrosDia(new DateTime(2025, 1, 3), 1, null) }, sinTurnos ? Array.Empty<CobrosMedio>() : new[] { new CobrosMedio("Desconocido", 1, null) }, 1, 1, null, new DateTime(2025, 1, 4, 12, 0, 0, DateTimeKind.Utc)) : null });
        }));
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization();
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        using var anonimo = await client.GetAsync("/Reportes");
        Assert.Equal(HttpStatusCode.Unauthorized, anonimo.StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-Role", "Empleado");
        using var denegado = await client.GetAsync("/Reportes");
        Assert.Equal(HttpStatusCode.Forbidden, denegado.StatusCode);
        Assert.Empty(llamadas);
        client.DefaultRequestHeaders.Add("X-Test-Permission", "Reportes.Consultar");
        using var empleado = await client.GetAsync("/Reportes?desde=2025-01-03&hasta=2025-01-04");
        var htmlEmpleado = WebUtility.HtmlDecode(await empleado.Content.ReadAsStringAsync());
        Assert.True(empleado.StatusCode == HttpStatusCode.OK, htmlEmpleado);
        Assert.Contains("Período anterior: 01/01/2025 al 02/01/2025", htmlEmpleado);
        Assert.Contains("4", htmlEmpleado);
        Assert.Contains("Anterior: 2", htmlEmpleado);
        Assert.Contains("+100%", htmlEmpleado);
        Assert.DoesNotContain(">Cobros registrados<", htmlEmpleado);
        Assert.Contains("Pendientes:", htmlEmpleado);
        Assert.Contains(">7<", htmlEmpleado);
        Assert.DoesNotContain("Total cobrado en período", htmlEmpleado);
        Assert.DoesNotContain("12345", htmlEmpleado);
        Assert.Contains("<svg", htmlEmpleado);
        Assert.Contains("Finalizados por día", htmlEmpleado);
        Assert.Contains("<caption>Finalizados por día · hora Argentina</caption>", htmlEmpleado);
        Assert.Contains("02/01/2025", htmlEmpleado);
        Assert.Contains("Turnos por estado actual", htmlEmpleado);
        Assert.Contains("Distribución de turnos", htmlEmpleado);
        Assert.Contains("aria-label=\"Pendiente: 2 turnos\"", htmlEmpleado);
        Assert.Contains("aria-label=\"Cancelado: 1 turnos\"", htmlEmpleado);
        Assert.Contains("width=\"200\"", htmlEmpleado);
        Assert.DoesNotContain("Ver informe de demanda", htmlEmpleado);
        Assert.Contains("Paquetes registrados", htmlEmpleado);
        Assert.Contains("Servicios realizados", htmlEmpleado);
        Assert.Contains("no sumar entre sí", htmlEmpleado);
        Assert.Contains("Consumo por insumo", htmlEmpleado);
        Assert.Contains("Unidad desconocida", htmlEmpleado);
        Assert.Contains("<table", htmlEmpleado);
        Assert.DoesNotContain("Cobros por día", htmlEmpleado);
        Assert.DoesNotContain("Medios de pago", htmlEmpleado);
        client.DefaultRequestHeaders.Remove("X-Test-Role");
        client.DefaultRequestHeaders.Add("X-Test-Role", "Administrador");
        using var admin = await client.GetAsync("/Reportes?desde=2025-01-03&hasta=2025-01-04");
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
        var htmlAdmin = WebUtility.HtmlDecode(await admin.Content.ReadAsStringAsync());
        Assert.Contains("Período anterior: 01/01/2025 al 02/01/2025", htmlAdmin);
        Assert.Contains("Cobros registrados", htmlAdmin);
        Assert.Contains("Ver informe de demanda</a>", htmlAdmin);
        Assert.Contains("tipo=demanda", htmlAdmin);
        Assert.Contains("desde=2025-01-03", htmlAdmin);
        Assert.Contains("hasta=2025-01-04", htmlAdmin);
        Assert.Contains("Cobros por día", htmlAdmin);
        Assert.Contains("Medios de pago", htmlAdmin);
        Assert.Contains("<caption>Cobros por día · hora Argentina</caption>", htmlAdmin);
        Assert.Contains("02/01/2025", htmlAdmin);
        Assert.Contains("03/01/2025", htmlAdmin);
        Assert.Contains("<caption>Medios de pago · pagos registrados</caption>", htmlAdmin);
        Assert.Contains("Proporción", htmlAdmin);
        Assert.Contains("data-chart-mode-btn=\"torta\"", htmlAdmin);
        Assert.Contains("Desconocido", htmlAdmin);
        Assert.Contains("No disponible", htmlAdmin);
        Assert.True(htmlAdmin.Split("<svg").Length >= 4);
        Assert.Equal(new[] { false, true }, llamadas);
        sinTurnos = true;
        using var vacio = await client.GetAsync("/Reportes");
        Assert.Equal(HttpStatusCode.OK, vacio.StatusCode);
        var htmlVacio = WebUtility.HtmlDecode(await vacio.Content.ReadAsStringAsync());
        Assert.Contains("No hay turnos registrados en el período.", htmlVacio);
        Assert.DoesNotContain("Distribución de turnos", htmlVacio);
        Assert.Contains("No hay lavados finalizados con fecha válida en el período.", htmlVacio);
        Assert.DoesNotContain("<caption>Finalizados por día", htmlVacio);
        Assert.Equal(2, htmlVacio.Split("No hay pagos registrados en el período.").Length - 1);
        Assert.DoesNotContain("<caption>Cobros por día", htmlVacio);
        Assert.DoesNotContain("<caption>Medios de pago", htmlVacio);
    }

    public sealed class RenderDashboardSinLayout : IResultFilter
    {
        public void OnResultExecuting(ResultExecutingContext context)
        {
            if (context.Result is ViewResult view)
                context.Result = new PartialViewResult { ViewName = view.ViewName ?? "Index", ViewData = view.ViewData, TempData = view.TempData };
        }
        public void OnResultExecuted(ResultExecutedContext context) { }
    }

    public sealed class TestAuth : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : base(options, logger, encoder) { }
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Role", out var role)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.Role, role.ToString()) };
            if (Request.Headers.TryGetValue("X-Test-Permission", out var permission)) claims.Add(new Claim(PermisoClaim.Tipo, permission.ToString()));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    [Theory]
    [InlineData("Administrador", true)]
    [InlineData("Empleado", false)]
    public async Task IndexPasaRolYDevuelveModeloCorrespondiente(string rol, bool economiaEsperada)
    {
        bool? solicitado = null;
        var controller = ReportesController.CrearParaPruebas((desde, hasta, economia) => {
            solicitado = economia;
            return Task.FromResult(new Firebase.Services.PanelEstadisticas { Facturacion = economia ? 50 : null });
        });
        controller.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, rol) }, "test")) } };
        var vista = Assert.IsType<ViewResult>(await controller.Index(new DateTime(2025, 1, 1), new DateTime(2025, 1, 1)));
        Assert.Equal(economiaEsperada, solicitado);
        Assert.Equal(economiaEsperada ? 50m : null, Assert.IsType<Firebase.Services.PanelEstadisticas>(vista.Model).Facturacion);
    }

    [Fact]
    public async Task RechazaRangoInvertidoSinConsultarDatos()
    {
        var controller = new ReportesController(null!);
        var result = await controller.Index(new DateTime(2025, 2, 1), new DateTime(2025, 1, 1));
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("La fecha Desde no puede ser posterior a la fecha Hasta.", badRequest.Value);
    }

    [Fact]
    public void NavegacionRespetaPermisosDeRol()
    {
        var usuario = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            new[] { new System.Security.Claims.Claim(PermisoClaim.Tipo, "Reportes.Consultar"), new System.Security.Claims.Claim(PermisoClaim.Tipo, "PagosReportes.Consultar") }, "test"));
        var paginas = NavegacionSistema.PaginasAutenticadas(usuario);
        Assert.Contains(paginas, m => m.Controlador == "Reportes" && m.Ruta == "/Reportes");
        Assert.Contains(paginas, m => m.Controlador == "PagosReportes" && m.Ruta == "/PagosReportes");
        Assert.Equal("/Reportes", NavegacionSistema.RutaLanding(usuario));
        Assert.Empty(NavegacionSistema.PaginasAutenticadas(new System.Security.Claims.ClaimsPrincipal()));
        Assert.Empty(NavegacionSistema.PaginasAutenticadas(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test"))));
    }

    [Fact]
    public void PanelEstaProtegidoYDisponibleDesdeLaNavegacion()
    {
        var controller = typeof(NavegacionSistema).Assembly.GetType("ReportesController");
        Assert.NotNull(controller);
        Assert.True(Attribute.IsDefined(controller, typeof(AuthorizeAttribute)));
        Assert.NotNull(controller.GetMethod("Index"));
        Assert.True(typeof(Controller).IsAssignableFrom(controller));
        Assert.Contains(NavegacionSistema.PaginasAutenticadas(new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(PermisoClaim.Tipo, "Reportes.Consultar") }, "test"))), m => m.Controlador == "Reportes");
    }

    [Fact]
    public async Task SinFechasUsaPrimeroDelMesYRechazaDesdeAnteriorAlPrimerRegistro()
    {
        var hoy = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Firebase.Utils.TimeZoneHelper.ArgentinaZone).Date;
        var primeroMes = new DateTime(hoy.Year, hoy.Month, 1);
        var fechaMinima = new DateTime(2026, 1, 10);
        var controller = ReportesController.CrearParaPruebas((_, _, _) => Task.FromResult(new PanelEstadisticas { FechaMinimaDisponible = fechaMinima }));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "Empleado") }, "test"))
            }
        };

        var vista = Assert.IsType<ViewResult>(await controller.Index(null, null));
        var modelo = Assert.IsType<PanelEstadisticas>(vista.Model);
        Assert.Equal(primeroMes > fechaMinima ? primeroMes : fechaMinima, modelo.Desde);
        Assert.Equal(hoy, modelo.Hasta);

        var rechazado = Assert.IsType<BadRequestObjectResult>(await controller.Index(new DateTime(2026, 1, 9), hoy));
        Assert.Contains("10/01/2026", rechazado.Value?.ToString());
    }
}
