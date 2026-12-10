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

public sealed class PagosBenchmarkFactAttribute : FactAttribute
{
    public PagosBenchmarkFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("PAGOS_BENCHMARK") != "1")
            Skip = "Requires explicit standalone PAGOS_BENCHMARK=1.";
    }
}

public class PagosReportesTests
{
    private sealed class TimingFilter : Microsoft.AspNetCore.Mvc.Filters.IAsyncActionFilter, Microsoft.AspNetCore.Mvc.Filters.IAsyncResultFilter
    {
        public async Task OnActionExecutionAsync(Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext context, Microsoft.AspNetCore.Mvc.Filters.ActionExecutionDelegate next)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try { await next(); }
            finally { Console.WriteLine($"Stage {context.HttpContext.Request.Headers["X-Timing-Id"]}: MVC action (includes Firestore and calculation): {watch.Elapsed.TotalMilliseconds:F2} ms"); }
        }
        public async Task OnResultExecutionAsync(Microsoft.AspNetCore.Mvc.Filters.ResultExecutingContext context, Microsoft.AspNetCore.Mvc.Filters.ResultExecutionDelegate next)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try { await next(); }
            finally { Console.WriteLine($"Stage {context.HttpContext.Request.Headers["X-Timing-Id"]}: MVC result (includes view rendering and response writes): {watch.Elapsed.TotalMilliseconds:F2} ms"); }
        }
    }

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
            Assert.Matches($"<a\\s+[^>]*href=\"{url}\"[^>]*>[\\s\\S]*?{etiqueta}[\\s\\S]*?</a>", dashboard);
            var pagina = await Page(url);
            Assert.Matches($"<a\\s+[^>]*href=\"{url}\"[^>]*aria-current=\"page\"[^>]*>[\\s\\S]*?{etiqueta}[\\s\\S]*?</a>", pagina);
        }
        var otroPeriodo = await Page("/Reportes?desde=2025-01-02&hasta=2025-01-02");
        Assert.Contains("Lavados: 0", otroPeriodo);
        Assert.Contains("30,00", otroPeriodo);
        Assert.Contains("No hay consumos en el período.", otroPeriodo);
        var pagos = await Page("/PagosReportes?Desde=2025-01-01&Hasta=2025-01-01&MedioPago=Efectivo&MontoMinimo=10&MontoMaximo=10");
        Assert.Contains("<section class=\"p-4 bg-white dark:bg-gray-800 dark:text-white rounded-lg\">", pagos);
        Assert.Contains("<label for=\"MedioPago\">Medio de pago</label>", pagos);
        Assert.Contains("<select id=\"MedioPago\" name=\"MedioPago\"", pagos);
        foreach (var medio in new[] { "Efectivo", "Tarjeta de Débito", "Tarjeta de Crédito", "Transferencia Bancaria", "MercadoPago", "Otro" })
            Assert.Contains($"value=\"{medio}\"", pagos);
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
    public void BenchmarkSeOmitePorDefectoEnDiscovery()
    {
        if (Environment.GetEnvironmentVariable("PAGOS_BENCHMARK") == "1") return;
        var fact = Assert.Single(typeof(PagosReportesTests).GetMethod(nameof(PagosReportesRendimientoMilLavados))!.GetCustomAttributes(typeof(FactAttribute), false).Cast<FactAttribute>());
        Assert.NotNull(fact.Skip);
    }

    [PagosBenchmarkFact]
    public async Task PagosReportesRendimientoMilLavados()
    {
        var java = Environment.GetEnvironmentVariable("PAGOS_BENCHMARK_JAVA");
        var jar = Environment.GetEnvironmentVariable("PAGOS_BENCHMARK_JAR");
        Assert.True(Path.IsPathFullyQualified(java ?? "") && File.Exists(java) && Path.IsPathFullyQualified(jar ?? "") && File.Exists(jar), "Set PAGOS_BENCHMARK_JAVA and PAGOS_BENCHMARK_JAR to existing absolute paths; downloads forbidden.");
        Assert.DoesNotContain(System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(), e => e.Port == 8190);
        var previous = Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST");
        using var emulator = new System.Diagnostics.Process { StartInfo = new System.Diagnostics.ProcessStartInfo(java!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true } };
        foreach (var arg in new[] { "-jar", jar!, "--host=127.0.0.1", "--port=8190", "--project_id=demo-local" }) emulator.StartInfo.ArgumentList.Add(arg);
        var started = false;
        try
        {
            started = emulator.Start();
            Assert.True(started);
            var stderr = emulator.StandardError.ReadToEndAsync();
            async Task<bool> WaitForReady()
            {
                while (await emulator.StandardOutput.ReadLineAsync() is { } line)
                    if (line.Contains("Dev App Server is now running.", StringComparison.Ordinal)) return true;
                return false;
            }
            Assert.True(await WaitForReady().WaitAsync(TimeSpan.FromSeconds(60)), "Own Firestore emulator did not become ready within 60 seconds.");
            _ = emulator.StandardOutput.ReadToEndAsync();
            Environment.SetEnvironmentVariable("FIRESTORE_EMULATOR_HOST", "127.0.0.1:8190");
            var db = new FirestoreDbBuilder { ProjectId = "demo-perf-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            var date = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
            for (var start = 0; start < 1000; start += 500)
            {
                var batch = db.StartBatch();
                for (var i = start; i < start + 500; i++)
                {
                    var id = i.ToString("D4");
                    batch.Set(db.Collection("lavados").Document(id), new Dictionary<string, object> {
                        ["Id"] = id, ["Estado"] = "Realizado", ["ClienteId"] = "c", ["VehiculoId"] = "v", ["ClienteNombre"] = "Cliente sintetico", ["FechaCreacion"] = date,
                        ["Pago"] = new Dictionary<string, object> { ["Pagos"] = new object[] { new Dictionary<string, object> { ["Id"] = "p", ["Fecha"] = date, ["Monto"] = 10.0, ["MedioPago"] = "Efectivo" } } }
                    });
                }
                await batch.CommitAsync();
            }
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            builder.Services.AddControllersWithViews(options => options.Filters.Add(new TimingFilter())).AddApplicationPart(typeof(PagosReportesController).Assembly);
            builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("Test", _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
            builder.Services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
            builder.Services.Configure<Microsoft.AspNetCore.Builder.RequestLocalizationOptions>(o => o.SetDefaultCulture("es-AR").AddSupportedCultures("es-AR").AddSupportedUICultures("es-AR"));
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton<HistorialPagosService>();
            builder.Services.AddMemoryCache();
            builder.Services.AddScoped<InsumoService>();
            builder.Services.AddScoped<ConfiguracionService>();
            await using var app = builder.Build();
            app.Use(async (context, next) =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try { await next(context); }
                finally { Console.WriteLine($"Stage {context.Request.Headers["X-Timing-Id"]}: server pipeline (authentication through MVC result): {watch.Elapsed.TotalMilliseconds:F2} ms; status={context.Response.StatusCode}"); }
            });
            app.UseAuthentication(); app.UseAuthorization(); app.UseRequestLocalization();
            app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
            await app.StartAsync();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()), Timeout = TimeSpan.FromSeconds(60) };
            client.DefaultRequestHeaders.Add("X-User", "solo-pagos");
            async Task<(double Ms, string Error)> Request(int i, string batch)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, "/PagosReportes?Desde=2025-01-01&Hasta=2025-01-01");
                    request.Headers.Add("X-Timing-Id", $"{batch}-{i}");
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead);
                    var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
                    watch.Stop();
                    var valid = response.StatusCode == HttpStatusCode.OK && body.Contains("Página 1 de 40") && body.Contains("10.000,00") && System.Text.RegularExpressions.Regex.Matches(body, "Cliente sintetico").Count == 25;
                    return (watch.Elapsed.TotalMilliseconds, valid ? "none" : $"status={(int)response.StatusCode}, content invalid");
                }
                catch (Exception ex) { watch.Stop(); return (watch.Elapsed.TotalMilliseconds, ex.GetType().Name + ": " + ex.Message); }
            }
            var results = await Task.WhenAll(Enumerable.Range(1, 10).Select(i => Request(i, "cold")));
            Console.WriteLine($"Machine: {Environment.OSVersion}; {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}; CPUs={Environment.ProcessorCount}; .NET={Environment.Version}. Synthetic data: 1000 completed lavados, one identical 10 ARS efectivo payment each, same date; no other records. 10 initial concurrent GETs, no HTTP warmup; test header auth, no Auth emulator. Time: client request start through complete buffered response and body read, ms; excludes validation, seeding and startup; local Firestore emulator only, not production or browser performance.");
            for (var i = 0; i < results.Length; i++) Console.WriteLine($"Request {i + 1}: {results[i].Ms:F2} ms; error={results[i].Error}");
            Console.WriteLine($"Max: {results.Max(r => r.Ms):F2} ms; errors: {results.Count(r => r.Error != "none")}; threshold: 1000 ms per response.");
            Console.WriteLine($"First cold batch request: {results[0].Ms:F2} ms; error={results[0].Error}. It was concurrent, not a standalone request.");
            var fetchWatch = System.Diagnostics.Stopwatch.StartNew();
            var snapshot = await db.Collection("lavados").GetSnapshotAsync();
            fetchWatch.Stop();
            Console.WriteLine($"Separate warmed Firestore fetch: {fetchWatch.Elapsed.TotalMilliseconds:F2} ms; documents={snapshot.Count}; not a stage timing for any HTTP request. Not subtracted from HTTP timings; action timing includes the actual Firestore call but cannot separate it from calculation.");
            Assert.Equal(1000, snapshot.Count);
            var warmed = await Task.WhenAll(Enumerable.Range(1, 10).Select(i => Request(i, "warm")));
            for (var i = 0; i < warmed.Length; i++) Console.WriteLine($"Warm request {i + 1}: {warmed[i].Ms:F2} ms; error={warmed[i].Error}");
            Console.WriteLine($"Warm max: {warmed.Max(r => r.Ms):F2} ms; errors: {warmed.Count(r => r.Error != "none")}; diagnostic only, not a substitute for cold threshold.");
            Assert.All(warmed, r => Assert.Equal("none", r.Error));
            Assert.All(results, r => Assert.Equal("none", r.Error));
            Assert.All(results, r => Assert.True(r.Ms <= 1000, $"HTTP response exceeded 1000 ms: {r.Ms:F2} ms"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FIRESTORE_EMULATOR_HOST", previous);
            if (started)
            {
                try { emulator.Kill(); }
                catch (InvalidOperationException) when (emulator.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (emulator.HasExited) { }
                await emulator.WaitForExitAsync();
            }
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
