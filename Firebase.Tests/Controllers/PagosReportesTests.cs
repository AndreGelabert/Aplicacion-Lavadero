using Firebase.Security;
using Firebase.Tests.Integration;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Firebase.Services;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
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

namespace Firebase.Tests.Controllers;

public class PagosReportesTests
{
    public sealed class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Request.Headers.ContainsKey("X-User")
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.Name, "test-user"), new Claim(ClaimTypes.Role, Request.Headers["X-User"].ToString() == "Administrador" ? "Administrador" : "Personalizado") }.Concat(
                        (Request.Headers["X-User"].ToString() switch {
                            "Empleado" => RolCatalogo.RolesBase.Single(r => r.Nombre == "Empleado").Permisos,
                            "Administrador" => RolCatalogo.RolesBase.Single(r => r.Nombre == "Administrador").Permisos,
                            "sin-permisos" => Array.Empty<string>(),
                            "solo-panel" => new[] { "Reportes.Consultar" },
                            "solo-pagos" => new[] { "PagosReportes.Consultar" },
                            _ => new[] { "Reportes.Consultar", "PagosReportes.Consultar" }
                        }).Select(p => new Claim(PermisoClaim.Tipo, p))), Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }

    [Fact]
    public async Task HttpExigeAutenticacionYValidaFiltrosAntesDeConsultar()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(PagosReportesController).Assembly);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.AddSingleton(new HistorialPagosService(null!));
        builder.Services.AddSingleton(new EstadisticasPanel(null!));
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization();
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/PagosReportes")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/Reportes")).StatusCode);
        client.DefaultRequestHeaders.Add("X-User", "sin-permisos");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/Reportes?desde=2025-02-01&hasta=2025-01-01")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/PagosReportes?Desde=2025-02-01&Hasta=2025-01-01")).StatusCode);
        foreach (var rol in new[] { "Empleado", "Administrador" })
        {
            client.DefaultRequestHeaders.Remove("X-User");
            client.DefaultRequestHeaders.Add("X-User", rol);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/Reportes?desde=2025-02-01&hasta=2025-01-01")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/PagosReportes?Desde=2025-02-01&Hasta=2025-01-01")).StatusCode);
        }
        client.DefaultRequestHeaders.Remove("X-User");
        client.DefaultRequestHeaders.Add("X-User", "1");
        foreach (var url in new[] { "/PagosReportes?Desde=2025-02-01&Hasta=2025-01-01", "/PagosReportes?MontoMinimo=20&MontoMaximo=10", "/PagosReportes?Hasta=9999-12-31", "/PagosReportes?Desde=invalid", "/Reportes?desde=2025-02-01&hasta=2025-01-01", "/Reportes?hasta=9999-12-31" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(url)).StatusCode);
    }

    [LocalFirestoreFact]
    public async Task HttpConFirestoreMuestraIndicadoresPagosFiltrosYEstadosVacios()
    {
        Assert.Equal("127.0.0.1:8190", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder { ProjectId = "demo-reportes-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var inicio = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        await db.Collection("lavados").Document("l1").SetAsync(new Dictionary<string, object> {
            ["Id"] = "l1", ["Estado"] = "Realizado", ["ClienteId"] = "c", ["VehiculoId"] = "v", ["ClienteNombre"] = "Cliente Uno", ["FechaCreacion"] = inicio,
            ["Pago"] = new Dictionary<string, object> { ["Pagos"] = new object[] {
                new Dictionary<string, object> { ["Id"] = "p1", ["Fecha"] = inicio, ["Monto"] = 10.0, ["MedioPago"] = "Efectivo" },
                new Dictionary<string, object> { ["Id"] = "p2", ["Fecha"] = inicio.AddDays(1), ["Monto"] = 30.0, ["MedioPago"] = "Transferencia" }
            } }
        });
        await db.Collection("insumos").Document("i1").SetAsync(new Dictionary<string, object> { ["Id"] = "i1", ["Nombre"] = "Jabon prueba", ["Estado"] = "Activo", ["StockActual"] = 2.0, ["StockMinimo"] = 2.0, ["UnidadMedida"] = "litros" });
        await db.Collection("movimientosStock").Document("m1").SetAsync(new Dictionary<string, object> { ["Id"] = "m1", ["InsumoId"] = "i1", ["Tipo"] = "ConsumoEtapa", ["Cantidad"] = -3.0, ["Fecha"] = inicio });
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(PagosReportesController).Assembly);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.Configure<Microsoft.AspNetCore.Builder.RequestLocalizationOptions>(o => o.SetDefaultCulture("es-AR").AddSupportedCultures("es-AR").AddSupportedUICultures("es-AR"));
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<HistorialPagosService>();
        builder.Services.AddSingleton<EstadisticasPanel>();
        builder.Services.AddMemoryCache();
        builder.Services.AddScoped<InsumoService>();
        builder.Services.AddScoped<ConfiguracionService>();
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization(); app.UseRequestLocalization();
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/Reportes")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/PagosReportes")).StatusCode);
        client.DefaultRequestHeaders.Add("X-User", "solo-panel");
        var soloPanel = await client.GetAsync("/Reportes");
        Assert.Equal(HttpStatusCode.OK, soloPanel.StatusCode);
        var htmlPanel = WebUtility.HtmlDecode(await soloPanel.Content.ReadAsStringAsync());
        Assert.Contains("href=\"/Reportes\"", htmlPanel);
        Assert.DoesNotContain("href=\"/PagosReportes\"", htmlPanel);
        Assert.DoesNotContain("href=\"/Informes\"", htmlPanel);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/PagosReportes")).StatusCode);
        client.DefaultRequestHeaders.Remove("X-User");
        client.DefaultRequestHeaders.Add("X-User", "solo-pagos");
        var soloPagos = await client.GetAsync("/PagosReportes");
        Assert.Equal(HttpStatusCode.OK, soloPagos.StatusCode);
        var htmlPagos = WebUtility.HtmlDecode(await soloPagos.Content.ReadAsStringAsync());
        Assert.Contains("href=\"/PagosReportes\"", htmlPagos);
        Assert.DoesNotContain("href=\"/Reportes\"", htmlPagos);
        Assert.DoesNotContain("href=\"/Informes\"", htmlPagos);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/Reportes")).StatusCode);
        client.DefaultRequestHeaders.Remove("X-User");
        client.DefaultRequestHeaders.Add("X-User", "Administrador");
        var admin = await client.GetAsync("/Reportes");
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
        Assert.Contains("href=\"/Informes\"", await admin.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Remove("X-User");
        client.DefaultRequestHeaders.Add("X-User", "1");
        async Task<string> Page(string url) {
            var reloj = System.Diagnostics.Stopwatch.StartNew();
            using var response = await client.GetAsync(url);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            reloj.Stop();
            Assert.True(response.StatusCode == HttpStatusCode.OK, html);
            Console.WriteLine($"GET {url}: {reloj.ElapsedMilliseconds} ms; 1 lavado, 2 pagos, 1 insumo, 1 movimiento; emulador local, solicitudes iniciales y posteriores mezclan arranque en frío y cachés calientes; escala no representativa de producción.");
            return html;
        }
        var dashboard = await Page("/Reportes?desde=2025-01-01&hasta=2025-01-01");
        Assert.Contains("<section class=\"p-4 bg-white dark:bg-gray-800 dark:text-white rounded-lg\">", dashboard);
        Assert.Contains("<label for=\"desde\">Desde</label>", dashboard);
        Assert.Contains("<label for=\"hasta\">Hasta</label>", dashboard);
        Assert.Contains("Lavados: 1", dashboard);
        Assert.Contains("Facturación:", dashboard);
        Assert.Contains("10,00", dashboard);
        Assert.Contains("Jabon prueba: 2 litros", dashboard);
        Assert.Contains("Jabon prueba: 3 litros", dashboard);
        foreach (var (url, etiqueta) in new[] { ("/Reportes", "Estadísticas y reportes"), ("/PagosReportes", "Historial de pagos") })
        {
            Assert.Matches($"<a\\s+[^>]*href=\"{url}\"[^>]*>{etiqueta}</a>", dashboard);
            var pagina = await Page(url);
            Assert.Matches($"<a\\s+[^>]*href=\"{url}\"[^>]*aria-current=\"page\"[^>]*>{etiqueta}</a>", pagina);
        }
        var otroPeriodo = await Page("/Reportes?desde=2025-01-02&hasta=2025-01-02");
        Assert.Contains("Lavados: 0", otroPeriodo);
        Assert.Contains("30,00", otroPeriodo);
        Assert.Contains("No hay consumos en el período.", otroPeriodo);
        var pagos = await Page("/PagosReportes?Desde=2025-01-01&Hasta=2025-01-01&MedioPago=Efectivo&MontoMinimo=10&MontoMaximo=10");
        Assert.Contains("<section class=\"p-4 bg-white dark:bg-gray-800 dark:text-white rounded-lg\">", pagos);
        Assert.Contains("<label>Medio de pago <input", pagos);
        Assert.Contains("<div class=\"overflow-x-auto\" tabindex=\"0\" role=\"region\" aria-label=\"Tabla de pagos\">", pagos);
        Assert.Contains("<caption>Historial de pagos</caption>", pagos);
        foreach (var columna in new[] { "Fecha", "Cliente", "Vehículo", "Medio", "Monto" })
            Assert.Contains($"<th scope=\"col\">{columna}</th>", pagos);
        Assert.Contains("Cliente Uno", pagos);
        Assert.Contains("Efectivo", pagos);
        Assert.DoesNotContain("Transferencia</td>", pagos);
        Assert.Contains("10,00", pagos);
        var vacio = await Page("/PagosReportes?MedioPago=Inexistente");
        Assert.Contains("No hay pagos para los criterios seleccionados.", vacio);
        Assert.Contains("0,00", vacio);

        await db.Collection("lavados").Document("paginado").SetAsync(new Dictionary<string, object> {
            ["Id"] = "paginado", ["Estado"] = "Realizado", ["ClienteId"] = "c", ["VehiculoId"] = "v", ["ClienteNombre"] = "Cliente Paginado", ["FechaCreacion"] = inicio,
            ["Pago"] = new Dictionary<string, object> { ["Pagos"] = Enumerable.Range(1, 27).Select(i => new Dictionary<string, object> {
                ["Id"] = i.ToString("D2"), ["Fecha"] = inicio, ["Monto"] = 10.5, ["MedioPago"] = "Efectivo"
            }).ToArray() }
        });
        var primera = await Page("/PagosReportes?Desde=2025-01-01&Hasta=2025-01-01&MedioPago=Efectivo&MontoMinimo=10.25&MontoMaximo=10.75&Orden=montoAsc");
        Assert.Contains("Página 1 de 2", primera);
        Assert.Equal(25, System.Text.RegularExpressions.Regex.Matches(primera, "Cliente Paginado").Count);
        Assert.Contains("283,50", primera);
        Assert.Contains("name=\"MontoMinimo\" value=\"10.25\"", primera);
        Assert.Contains("name=\"MontoMaximo\" value=\"10.75\"", primera);
        string Enlace(string html, string texto) => WebUtility.HtmlDecode(Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, $"<a[^>]*href=\"([^\"]+)\"[^>]*>{texto}</a>").Cast<System.Text.RegularExpressions.Match>()).Groups[1].Value);
        var siguiente = Enlace(primera, "Siguiente");
        var segunda = await Page(siguiente);
        Assert.Contains("Página 2 de 2", segunda);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(segunda, "Cliente Paginado").Count);
        Assert.Contains("283,50", segunda);
        var anterior = Enlace(segunda, "Anterior");
        var vuelta = await Page(anterior);
        Assert.Contains("Página 1 de 2", vuelta);
        Assert.Equal(25, System.Text.RegularExpressions.Regex.Matches(vuelta, "Cliente Paginado").Count);
        Assert.Contains("283,50", vuelta);
        foreach (var enlace in new[] { siguiente, anterior }) {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(client.BaseAddress!, enlace).Query);
            Assert.Equal("2025-01-01", query["Desde"].ToString());
            Assert.Equal("2025-01-01", query["Hasta"].ToString());
            Assert.Equal("Efectivo", query["MedioPago"].ToString());
            Assert.Equal("10.25", query["MontoMinimo"].ToString());
            Assert.Equal("10.75", query["MontoMaximo"].ToString());
            Assert.Equal("montoAsc", query["Orden"].ToString());
        }
    }

    [Fact]
    public void HistorialEsUnaPaginaAutenticadaYAccesible()
    {
        var controller = typeof(NavegacionSistema).Assembly.GetType("PagosReportesController");
        Assert.NotNull(controller);
        Assert.True(Attribute.IsDefined(controller, typeof(AuthorizeAttribute)));
        Assert.True(typeof(Controller).IsAssignableFrom(controller));
        Assert.NotNull(controller.GetMethod("Index"));
        Assert.Contains(NavegacionSistema.PaginasAutenticadas(new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(PermisoClaim.Tipo, "PagosReportes.Consultar") }, "test"))),
            m => m.Controlador == "PagosReportes");
    }
}
