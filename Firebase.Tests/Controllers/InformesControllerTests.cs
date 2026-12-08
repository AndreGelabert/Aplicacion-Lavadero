using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Firebase.Models;
using Firebase.Security;
using Firebase.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace Firebase.Tests.Controllers;

public class InformesControllerTests
{
    [Fact]
    public async Task PipelineProtegeAmbasRutasYExportaConAntiforgery()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(InformesController).Assembly);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.AddSingleton(new InformesService(null!));
        builder.Services.AddSingleton<ExportacionInformesService>();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/antiforgery", (Microsoft.AspNetCore.Http.HttpContext context, IAntiforgery antiforgery) => antiforgery.GetAndStoreTokens(context).RequestToken!).RequireAuthorization(new AuthorizeAttribute { Roles = "Administrador" });
        app.MapControllerRoute("default", "{controller}/{action}");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(address) };
        async Task<HttpResponseMessage> Request(HttpMethod method, string path, string? role = null, string? user = null, Dictionary<string, string>? form = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (role != null) request.Headers.Add("X-Role", role);
            if (user != null) request.Headers.Add("X-User", user);
            if (form != null) request.Content = new FormUrlEncodedContent(form);
            return await client.SendAsync(request);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Request(HttpMethod.Get, "/Informes/Index?tipo=demanda")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request(HttpMethod.Get, "/Informes/Index?tipo=demanda", "Empleado", "emp")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Request(HttpMethod.Get, "/Informes/Index?tipo=otro")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request(HttpMethod.Get, "/Informes/Index?tipo=otro", "Empleado", "emp")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Request(HttpMethod.Get, "/Informes/Index?tipo=otro", "Administrador", "admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Request(HttpMethod.Post, "/Informes/Exportar")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Request(HttpMethod.Post, "/Informes/Exportar", "Empleado", "emp")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Request(HttpMethod.Post, "/Informes/Exportar", "Administrador", "admin")).StatusCode);
        async Task<string> Antiforgery(string user)
        {
            var response = await Request(HttpMethod.Get, "/antiforgery", "Administrador", user);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }
        var csrf = await Antiforgery("admin");
        var csrfOtro = await Antiforgery("otro");
        var protector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Informes.Exportacion", "admin").ToTimeLimitedDataProtector();
        var informe = new InformeVista { Tipo = "consumo", Consumos = [new("orden-42", "Lavado", "Jabón", "ml", 2.5m)] };
        var token = protector.Protect(JsonSerializer.Serialize(informe), TimeSpan.FromMinutes(20));
        async Task<HttpResponseMessage> Export(string user, string protectedToken, string formato) => await Request(HttpMethod.Post, "/Informes/Exportar", "Administrador", user, new() { ["__RequestVerificationToken"] = user == "otro" ? csrfOtro : csrf, ["token"] = protectedToken, ["formato"] = formato });
        foreach (var invalid in new[] { ("otro", token), ("admin", "invalido"), ("admin", protector.Protect("{}", DateTimeOffset.UtcNow.AddMinutes(-1))) })
        {
            var response = await Export(invalid.Item1, invalid.Item2, "excel");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("La vista previa venció o no es válida. Genérela nuevamente.", await response.Content.ReadAsStringAsync());
        }
        var posicion = token.Length / 2;
        var manipulado = token[..posicion] + (token[posicion] == 'A' ? 'B' : 'A') + token[(posicion + 1)..];
        foreach (var formato in new[] { "excel", "pdf" })
        {
            using var rechazado = await Export("admin", manipulado, formato);
            Assert.Equal(HttpStatusCode.BadRequest, rechazado.StatusCode);
            Assert.Equal("La vista previa venció o no es válida. Genérela nuevamente.", await rechazado.Content.ReadAsStringAsync());
            Assert.Null(rechazado.Content.Headers.ContentDisposition);
        }
        foreach (var formato in new[] { "excel", "pdf" })
        {
            var response = await Export("admin", token, formato);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(formato == "pdf" ? "application/pdf" : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType!.MediaType);
            Assert.Contains(formato == "pdf" ? "informe-consumo.pdf" : "informe-consumo.xlsx", response.Content.Headers.ContentDisposition!.ToString());
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (formato == "excel")
            {
                using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes));
                Assert.Equal("orden-42", libro.Worksheet(1).Cell(3, 1).GetString());
                Assert.Equal(2.5, libro.Worksheet(1).Cell(3, 4).GetDouble());
            }
            else Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        }
        var grande = new InformeVista { Tipo = "consumo", Consumos = Enumerable.Range(0, 50000).Select(i => new ConsumoInforme($"orden-{i}", "Lavado", "Jabón", "ml", 2)).ToArray() };
        var tokenGrande = protector.Protect(JsonSerializer.Serialize(grande), TimeSpan.FromMinutes(20));
        Assert.True(tokenGrande.Length > 4 * 1024 * 1024);
        var exportacionGrande = await Export("admin", tokenGrande, "excel");
        Assert.Equal(HttpStatusCode.OK, exportacionGrande.StatusCode);
        using (var libroGrande = new ClosedXML.Excel.XLWorkbook(new MemoryStream(await exportacionGrande.Content.ReadAsByteArrayAsync())))
            Assert.Equal("orden-49999", libroGrande.Worksheet(1).Cell(50002, 1).GetString());
        var demanda = protector.Protect(JsonSerializer.Serialize(new InformeVista { Tipo = "demanda", Demanda = new([new("p", "Paquete", 2)], [new("s", "Servicio", 3)], 1, 0, 0, 0, 0) }), TimeSpan.FromMinutes(20));
        using (var response = await Export("admin", demanda, "excel"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
            Assert.Contains(libro.Worksheet(1).CellsUsed(), c => c.GetString() == "Paquete");
            Assert.Contains(libro.Worksheet(1).CellsUsed(), c => c.GetString() == "Servicio");
        }
        var justificaciones = protector.Protect(JsonSerializer.Serialize(new InformeVista { Tipo = "desvios" }), TimeSpan.FromMinutes(20));
        foreach (var formato in new[] { "excel", "pdf" })
        {
            var response = await Export("admin", justificaciones, formato);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains(formato == "pdf" ? "informe-justificaciones-de-consumo.pdf" : "informe-justificaciones-de-consumo.xlsx", response.Content.Headers.ContentDisposition!.ToString());
        }
        var roto = protector.Protect("{\"Tipo\":\"consumo\",\"Consumos\":null}", TimeSpan.FromMinutes(20));
        var fallo = await Export("admin", roto, "excel");
        Assert.Equal(HttpStatusCode.InternalServerError, fallo.StatusCode);
        Assert.Equal("No se pudo generar el archivo. Intente nuevamente.", await fallo.Content.ReadAsStringAsync());
    }

    [Firebase.Tests.Integration.LocalFirestoreFact]
    public async Task InformesHttpConDatosAisladosGeneraVistasYDescargas()
    {
        Assert.Equal("127.0.0.1:8190", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder { ProjectId = "demo-informes-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var fecha = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        await db.Collection("insumos").Document("i1").SetAsync(new Dictionary<string, object> { ["Id"] = "i1", ["Nombre"] = "Jabon prueba", ["UnidadMedida"] = "ml" });
        await db.Collection("lavados").Document("orden1").SetAsync(new Dictionary<string, object> { ["Id"] = "orden1", ["ClienteId"] = "c", ["VehiculoId"] = "v", ["Servicios"] = new object[] { new Dictionary<string, object> { ["ServicioId"] = "s1", ["ServicioNombre"] = "Lavado prueba", ["Etapas"] = new object[] { new Dictionary<string, object> { ["EtapaId"] = "e1" } } } } });
        await db.Collection("movimientosStock").Document("m1").SetAsync(new Dictionary<string, object> { ["Id"] = "m1", ["InsumoId"] = "i1", ["Fecha"] = fecha, ["Tipo"] = "ConsumoEtapa", ["ReferenciaId"] = "orden1_s1_e1", ["Cantidad"] = -3.0, ["SaldoResultante"] = 7.0, ["Justificacion"] = "Uso adicional" });
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(InformesController).Assembly);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<InformesService>();
        builder.Services.AddMemoryCache();
        builder.Services.AddScoped<InsumoService>();
        builder.Services.AddScoped<ConfiguracionService>();
        builder.Services.AddSingleton<ExportacionInformesService>();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization();
        app.MapControllerRoute("default", "{controller}/{action}");
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/Informes/Index")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Role", "Empleado"); client.DefaultRequestHeaders.Add("X-User", "emp");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/Informes/Index")).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Role"); client.DefaultRequestHeaders.Remove("X-User");
        client.DefaultRequestHeaders.Add("X-Role", "Administrador"); client.DefaultRequestHeaders.Add("X-User", "admin");
        using (var demandaVacia = await client.GetAsync("/Informes/Index?tipo=demanda&desde=2025-01-01&hasta=2025-01-01"))
        {
            var html = WebUtility.HtmlDecode(await demandaVacia.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, demandaVacia.StatusCode);
            Assert.Contains("value=\"demanda\"", html);
            Assert.Contains("Paquetes registrados", html);
            Assert.Contains("Servicios realizados", html);
            Assert.Equal(3, html.Split("No hay datos para los filtros seleccionados.").Length - 1);
            Assert.Contains("name=\"token\"", html);
        }
        await db.Collection("lavados").Document("orden1").UpdateAsync(new Dictionary<string, object> {
            ["Estado"] = "Realizado", ["TiempoFinalizacion"] = fecha, ["Pago"] = new Dictionary<string, object> { ["Pagos"] = new object[] {
                new Dictionary<string, object> { ["Id"] = "pago-1", ["Fecha"] = fecha, ["Monto"] = 25.0, ["MedioPago"] = "Efectivo" },
                new Dictionary<string, object> { ["Id"] = "pago-sin-fecha", ["Monto"] = 1.0 }
            } }, ["Servicios"] = new object[] { new Dictionary<string, object> { ["ServicioId"] = "s1", ["ServicioNombre"] = "Lavado prueba", ["Estado"] = "Realizado", ["PaqueteId"] = "paquete-1", ["PaqueteNombre"] = "Paquete prueba", ["Etapas"] = new object[] { new Dictionary<string, object> { ["EtapaId"] = "e1" } } } }
        });
        await db.Collection("turnos").Document("turno-1").SetAsync(new Dictionary<string, object> { ["Id"] = "turno-1", ["InicioUtc"] = fecha, ["Estado"] = "Ausente" });
        await db.Collection("turnos").Document("turno-sin-fecha").SetAsync(new Dictionary<string, object> { ["Id"] = "turno-sin-fecha", ["Estado"] = "Pendiente" });
        foreach (var tipo in new[] { "lavados", "visitas", "pagos", "agenda", "demanda" })
        {
            var url = $"/Informes/Index?tipo={tipo}&desde=2025-01-01&hasta=2025-01-01";
            client.DefaultRequestHeaders.Remove("X-Role"); client.DefaultRequestHeaders.Add("X-Role", "Empleado");
            using (var forbidden = await client.GetAsync(url)) Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            client.DefaultRequestHeaders.Remove("X-Role"); client.DefaultRequestHeaders.Add("X-Role", "Administrador");
            using var response = await client.GetAsync(url);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            Assert.True(response.StatusCode == HttpStatusCode.OK, html);
            var valores = tipo switch {
                "lavados" => new[] { "orden1", "Cobertura histórica desconocida" },
                "visitas" => new[] { "orden1", "Cobertura histórica desconocida" },
                "pagos" => new[] { "orden1", "pago-1", "Pagos sin fecha UTC válida (sin período identificable): 1." },
                "agenda" => new[] { "turno-1", "Ausente", "Turnos sin fecha UTC válida (sin período identificable): 1." },
                _ => new[] { "s1", "paquete-1", "Lavado prueba", "Paquete prueba" }
            };
            foreach (var valor in valores) Assert.Contains(valor, html);
            if (tipo == "demanda")
            {
                Assert.Matches(@"<tr><td>.*?orden1.*?</td><td>Paquete</td><td>paquete-1</td><td>1</td></tr>", html);
                Assert.Matches(@"<tr><td>.*?orden1.*?</td><td>Servicio</td><td>s1</td><td>1</td></tr>", html);
            }
            var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"token\" value=\"([^\"]+)\"").Groups[1].Value;
            var csrf = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(token); Assert.NotEmpty(csrf);
            foreach (var formato in new[] { "excel", "pdf" })
            {
                var form = new Dictionary<string, string> { ["token"] = token, ["formato"] = formato, ["__RequestVerificationToken"] = csrf };
                client.DefaultRequestHeaders.Remove("X-Role"); client.DefaultRequestHeaders.Add("X-Role", "Empleado");
                using (var forbidden = await client.PostAsync("/Informes/Exportar", new FormUrlEncodedContent(form))) Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
                client.DefaultRequestHeaders.Remove("X-Role"); client.DefaultRequestHeaders.Add("X-Role", "Administrador");
                using var export = await client.PostAsync("/Informes/Exportar", new FormUrlEncodedContent(form));
                Assert.Equal(HttpStatusCode.OK, export.StatusCode);
                var bytes = await export.Content.ReadAsByteArrayAsync();
                string texto;
                if (formato == "excel")
                {
                    using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes));
                    texto = string.Join(" ", libro.Worksheet(1).CellsUsed().Select(c => c.GetString()));
                }
                else
                {
                    var carpetaPdf = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(carpetaPdf);
                    try
                    {
                        var archivo = Path.Combine(carpetaPdf, "informe.pdf");
                        await File.WriteAllBytesAsync(archivo, bytes);
                        var inicio = new System.Diagnostics.ProcessStartInfo("pdftotext") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, UseShellExecute = false };
                        inicio.ArgumentList.Add("-raw"); inicio.ArgumentList.Add("-enc"); inicio.ArgumentList.Add("UTF-8"); inicio.ArgumentList.Add(archivo); inicio.ArgumentList.Add("-");
                        using var proceso = System.Diagnostics.Process.Start(inicio)!;
                        var salida = proceso.StandardOutput.ReadToEndAsync(); var error = proceso.StandardError.ReadToEndAsync();
                        await proceso.WaitForExitAsync(); texto = await salida;
                        Assert.True(proceso.ExitCode == 0, await error);
                    }
                    finally { Directory.Delete(carpetaPdf, true); }
                }
                texto = System.Text.RegularExpressions.Regex.Replace(texto, @"\s+", " ");
                foreach (var valor in valores) Assert.Contains(valor, texto);
                if (tipo == "demanda")
                {
                    Assert.Contains("Detalle por orden", texto);
                    Assert.Contains("orden1 Paquete paquete-1 1", texto);
                    Assert.Contains("orden1 Servicio s1 1", texto);
                }
            }
        }
        foreach (var tipo in new[] { "consumo", "inventario", "desvios" })
        {
            var reloj = System.Diagnostics.Stopwatch.StartNew();
            using var response = await client.GetAsync($"/Informes/Index?tipo={tipo}&desde=2025-01-01&hasta=2025-01-01");
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            reloj.Stop();
            Assert.True(response.StatusCode == HttpStatusCode.OK, html);
            Console.WriteLine($"Vista {tipo}: {reloj.ElapsedMilliseconds} ms; 1 insumo, 1 lavado, 1 movimiento; emulador local, solicitudes iniciales y posteriores mezclan frío y cachés calientes; escala no representativa de producción.");
            Assert.Contains("<section class=\"p-4 bg-white dark:bg-gray-800 dark:text-white rounded-lg\">", html);
            foreach (var (id, label) in new[] { ("tipo", "Tipo de informe"), ("desde", "Desde"), ("hasta", "Hasta"), ("formato", "Formato de exportación") })
                Assert.Contains($"<label for=\"{id}\">{label}</label>", html);
            var region = tipo == "consumo" ? "consumos" : tipo == "inventario" ? "inventario" : "justificaciones";
            Assert.Contains($"<div class=\"overflow-x-auto\" tabindex=\"0\" role=\"region\" aria-label=\"Tabla de {region}\"><table", html);
            var (caption, columnas) = tipo switch {
                "consumo" => ("Consumo por orden y servicio", new[] { "Orden", "Servicio", "Insumo", "Cantidad" }),
                "inventario" => ("Balance de movimientos registrados del período", new[] { "Insumo", "Unidad", "Saldo inicial", "Entradas", "Salidas", "Saldo final" }),
                _ => ("Justificaciones de consumo registradas (desvío no inferido)", new[] { "Fecha (UTC)", "Referencia", "Insumo", "Cantidad", "Justificación" })
            };
            Assert.Contains($"<caption>{caption}</caption>", html);
            foreach (var columna in columnas) Assert.Contains($"<th scope=\"col\">{columna}</th>", html);
            Assert.Contains("Jabon prueba", html);
            if (tipo == "consumo") { Assert.Contains("orden1", html); Assert.Contains("Lavado prueba", html); }
            if (tipo == "inventario") { Assert.Contains(">10<", html); Assert.Contains(">7<", html); }
            if (tipo == "desvios")
            {
                Assert.Matches("<option value=\"desvios\"[^>]*selected[^>]*>Desvíos confirmados y justificaciones de consumo</option>", html);
                Assert.Contains("<h2>Desvíos confirmados y justificaciones de consumo</h2>", html);
                Assert.Contains("Uso adicional", html);
                Assert.Contains(InformeVista.LimitacionDesvios, html);
            }
            var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"token\" value=\"([^\"]+)\"").Groups[1].Value;
            var csrf = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(token); Assert.NotEmpty(csrf);
            foreach (var formato in new[] { "excel", "pdf" })
            {
                reloj.Restart();
                using var archivo = await client.PostAsync("/Informes/Exportar", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token, ["formato"] = formato, ["__RequestVerificationToken"] = csrf }));
                var bytes = await archivo.Content.ReadAsByteArrayAsync(); reloj.Stop();
                Assert.Equal(HttpStatusCode.OK, archivo.StatusCode);
                Console.WriteLine($"Exportación {tipo}/{formato}: {reloj.ElapsedMilliseconds} ms; 1 fila, datos de 1 insumo, 1 lavado y 1 movimiento; emulador local, solicitudes iniciales y posteriores mezclan frío y cachés calientes; escala no representativa de producción.");
                Assert.Equal(formato == "pdf" ? "application/pdf" : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", archivo.Content.Headers.ContentType!.MediaType);
                Assert.Contains($"informe-{(tipo == "desvios" ? "justificaciones-de-consumo" : tipo)}.{(formato == "pdf" ? "pdf" : "xlsx")}", archivo.Content.Headers.ContentDisposition!.ToString());
                if (formato == "excel")
                {
                    using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes));
                    var hoja = libro.Worksheet(1);
                    if (tipo == "consumo") { Assert.Equal("orden1", hoja.Cell(3, 1).GetString()); Assert.Equal("Lavado prueba", hoja.Cell(3, 2).GetString()); Assert.Equal(3, hoja.Cell(3, 4).GetDouble()); }
                    if (tipo == "inventario") { Assert.Equal("Jabon prueba", hoja.Cell(3, 1).GetString()); Assert.Equal(10, hoja.Cell(3, 3).GetDouble()); Assert.Equal(7, hoja.Cell(3, 6).GetDouble()); }
                    if (tipo == "desvios")
                    {
                        Assert.Equal("Desvíos de consumo registrados", hoja.Cell(3, 1).GetString());
                        Assert.Equal("No hay desvíos registrados para los filtros seleccionados.", hoja.Cell(5, 1).GetString());
                        Assert.Equal("Justificaciones de consumo registradas (desvío no inferido)", hoja.Cell(7, 1).GetString());
                        Assert.Equal("2025-01-01 03:00:00", hoja.Cell(9, 1).GetString());
                        Assert.Equal("Uso adicional", hoja.Cell(9, 6).GetString());
                    }
                }
                else Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            }
        }
        var relojVacio = System.Diagnostics.Stopwatch.StartNew();
        using var vacio = await client.GetAsync("/Informes/Index?tipo=consumo&desde=2025-01-02&hasta=2025-01-02");
        var htmlVacio = WebUtility.HtmlDecode(await vacio.Content.ReadAsStringAsync());
        relojVacio.Stop();
        Assert.Equal(HttpStatusCode.OK, vacio.StatusCode);
        Console.WriteLine($"Vista consumo vacía: {relojVacio.ElapsedMilliseconds} ms; 1 insumo, 1 lavado, 1 movimiento, 0 filas en el período; emulador local, cachés calientes posibles; escala no representativa de producción.");
        Assert.Contains("No hay datos para los filtros seleccionados.", htmlVacio);

        using var inventarioVacio = await client.GetAsync("/Informes/Index?tipo=inventario&desde=2025-01-02&hasta=2025-01-02");
        var htmlInventario = WebUtility.HtmlDecode(await inventarioVacio.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, inventarioVacio.StatusCode);
        Assert.Contains("No se registraron movimientos en el período.", htmlInventario);
        Assert.Contains("Jabon prueba", htmlInventario);
        Assert.Contains("Desconocido", htmlInventario);
        var tokenVacio = System.Text.RegularExpressions.Regex.Match(htmlInventario, "name=\"token\" value=\"([^\"]+)\"").Groups[1].Value;
        var csrfVacio = System.Text.RegularExpressions.Regex.Match(htmlInventario, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using var excelVacio = await client.PostAsync("/Informes/Exportar", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = tokenVacio, ["formato"] = "excel", ["__RequestVerificationToken"] = csrfVacio }));
        Assert.Equal(HttpStatusCode.OK, excelVacio.StatusCode);
        using var libroVacio = new ClosedXML.Excel.XLWorkbook(new MemoryStream(await excelVacio.Content.ReadAsByteArrayAsync()));
        Assert.Contains(libroVacio.Worksheet(1).CellsUsed(), c => c.GetString() == "No se registraron movimientos en el período.");
        Assert.Contains("<p>No se registraron movimientos en el período.</p>", htmlInventario);
        using var pdfVacio = await client.PostAsync("/Informes/Exportar", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = tokenVacio, ["formato"] = "pdf", ["__RequestVerificationToken"] = csrfVacio }));
        Assert.Equal(HttpStatusCode.OK, pdfVacio.StatusCode);
        var directorio = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directorio);
        try
        {
            var archivoPdf = Path.Combine(directorio, "informe.pdf");
            await File.WriteAllBytesAsync(archivoPdf, await pdfVacio.Content.ReadAsByteArrayAsync());
            var inicioPdf = new System.Diagnostics.ProcessStartInfo("pdftotext") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, UseShellExecute = false };
            inicioPdf.ArgumentList.Add("-enc"); inicioPdf.ArgumentList.Add("UTF-8"); inicioPdf.ArgumentList.Add(archivoPdf); inicioPdf.ArgumentList.Add("-");
            using var proceso = System.Diagnostics.Process.Start(inicioPdf)!;
            var textoTask = proceso.StandardOutput.ReadToEndAsync();
            var errorTask = proceso.StandardError.ReadToEndAsync();
            await proceso.WaitForExitAsync();
            var textoPdf = await textoTask;
            Assert.True(proceso.ExitCode == 0, await errorTask);
            Assert.Contains("No se registraron movimientos en el período.", textoPdf);
            Assert.Contains("Jabon prueba", textoPdf);
            Assert.Contains("Desconocido", textoPdf);
        }
        finally { Directory.Delete(directorio, true); }
        await db.Collection("movimientosStock").Document("cero").SetAsync(new Dictionary<string, object> { ["Id"] = "cero", ["InsumoId"] = "i1", ["Fecha"] = fecha.AddDays(1), ["Tipo"] = "MermaCancelacion", ["Cantidad"] = 0.0, ["SaldoResultante"] = 7.0 });
        using var inventarioCero = await client.GetAsync("/Informes/Index?tipo=inventario&desde=2025-01-02&hasta=2025-01-02");
        var htmlCero = WebUtility.HtmlDecode(await inventarioCero.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, inventarioCero.StatusCode);
        Assert.DoesNotContain("No se registraron movimientos en el período.", htmlCero);
        Assert.Contains("Jabon prueba", htmlCero);
        var tokenCero = System.Text.RegularExpressions.Regex.Match(htmlCero, "name=\"token\" value=\"([^\"]+)\"").Groups[1].Value;
        var csrfCero = System.Text.RegularExpressions.Regex.Match(htmlCero, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using var excelCero = await client.PostAsync("/Informes/Exportar", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = tokenCero, ["formato"] = "excel", ["__RequestVerificationToken"] = csrfCero }));
        Assert.Equal(HttpStatusCode.OK, excelCero.StatusCode);
        using var libroCero = new ClosedXML.Excel.XLWorkbook(new MemoryStream(await excelCero.Content.ReadAsByteArrayAsync()));
        Assert.DoesNotContain(libroCero.Worksheet(1).CellsUsed(), c => c.GetString() == "No se registraron movimientos en el período.");
    }

    [Firebase.Tests.Integration.LocalFirestoreFact]
    public async Task RendimientoHttpConDatosAislados()
    {
        Assert.Equal("127.0.0.1:8190", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new Google.Cloud.Firestore.FirestoreDbBuilder { ProjectId = "demo-perf-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var fecha = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var batch = db.StartBatch();
        batch.Set(db.Collection("insumos").Document("i1"), new Dictionary<string, object> { ["Id"] = "i1", ["Nombre"] = "Jabon prueba", ["Estado"] = "Activo", ["StockActual"] = 800.0, ["StockMinimo"] = 2.0, ["UnidadMedida"] = "ml" });
        for (var i = 0; i < 200; i++)
        {
            var id = $"orden{i:D3}";
            batch.Set(db.Collection("lavados").Document(id), new Dictionary<string, object> {
                ["Id"] = id, ["Estado"] = "Realizado", ["ClienteId"] = "c", ["VehiculoId"] = "v", ["ClienteNombre"] = "Cliente prueba", ["FechaCreacion"] = fecha,
                ["Pago"] = new Dictionary<string, object> { ["Pagos"] = new object[] { new Dictionary<string, object> { ["Id"] = "p1", ["Fecha"] = fecha, ["Monto"] = 10.0, ["MedioPago"] = "Efectivo" }, new Dictionary<string, object> { ["Id"] = "p2", ["Fecha"] = fecha, ["Monto"] = 20.0, ["MedioPago"] = "Transferencia" } } },
                ["Servicios"] = new object[] { new Dictionary<string, object> { ["ServicioId"] = "s1", ["ServicioNombre"] = "Lavado prueba", ["Etapas"] = new object[] { new Dictionary<string, object> { ["EtapaId"] = "e1" } } } }
            });
            batch.Set(db.Collection("movimientosStock").Document(id), new Dictionary<string, object> { ["Id"] = id, ["InsumoId"] = "i1", ["Fecha"] = fecha.AddSeconds(i), ["Tipo"] = "ConsumoEtapa", ["ReferenciaId"] = id + "_s1_e1", ["Cantidad"] = -1.0, ["SaldoResultante"] = 999.0 - i, ["Justificacion"] = "Uso adicional" });
        }
        await batch.CommitAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(InformesController).Assembly);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.Configure<RequestLocalizationOptions>(o => o.SetDefaultCulture("es-AR").AddSupportedCultures("es-AR").AddSupportedUICultures("es-AR"));
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<InformesService>();
        builder.Services.AddSingleton<HistorialPagosService>();
        builder.Services.AddSingleton<EstadisticasPanel>();
        builder.Services.AddMemoryCache();
        builder.Services.AddScoped<InsumoService>();
        builder.Services.AddScoped<ConfiguracionService>();
        builder.Services.AddSingleton<ExportacionInformesService>();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization(); app.UseRequestLocalization();
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        client.DefaultRequestHeaders.Add("X-Role", "Administrador"); client.DefaultRequestHeaders.Add("X-User", "admin");
        Console.WriteLine("Emulador aislado: 200 lavados, 400 pagos anidados, 200 movimientos y 1 insumo; una solicitud por ruta, incluye lectura completa HTTP, frío/caliente mezclados; no representa producción ni garantiza S8.");
        async Task<string> Page(string url)
        {
            var reloj = System.Diagnostics.Stopwatch.StartNew();
            using var response = await client.GetAsync(url);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            reloj.Stop();
            Console.WriteLine($"GET {url}: {reloj.ElapsedMilliseconds} ms");
            Assert.True(response.StatusCode == HttpStatusCode.OK, html);
            return html;
        }
        var dashboard = await Page("/Reportes?desde=2025-01-01&hasta=2025-01-01");
        Assert.Contains("Lavados: 200", dashboard);
        Assert.Contains("6.000,00", dashboard);
        var pagos = await Page("/PagosReportes?Desde=2025-01-01&Hasta=2025-01-01");
        Assert.Contains("6.000,00", pagos);
        Assert.Contains("Cliente prueba", pagos);
        foreach (var tipo in new[] { "consumo", "inventario", "desvios" })
        {
            var html = await Page($"/Informes/Index?tipo={tipo}&desde=2025-01-01&hasta=2025-01-01");
            Assert.Contains("Jabon prueba", html);
            if (tipo == "consumo") { Assert.Contains("orden000", html); Assert.Contains("orden199", html); }
            if (tipo == "desvios") Assert.Contains("Uso adicional", html);
            var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"token\" value=\"([^\"]+)\"").Groups[1].Value;
            var csrf = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(token); Assert.NotEmpty(csrf);
            foreach (var formato in new[] { "excel", "pdf" })
            {
                var reloj = System.Diagnostics.Stopwatch.StartNew();
                using var response = await client.PostAsync("/Informes/Exportar", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token, ["formato"] = formato, ["__RequestVerificationToken"] = csrf }));
                var bytes = await response.Content.ReadAsByteArrayAsync();
                reloj.Stop();
                Console.WriteLine($"POST exportar {tipo}/{formato}: {reloj.ElapsedMilliseconds} ms; {bytes.Length} bytes");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(formato == "pdf" ? "application/pdf" : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType!.MediaType);
                if (formato == "pdf") Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
                else { using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes)); Assert.NotNull(libro.Worksheet(1)); }
            }
        }
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Role", out var role)) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Role, role.ToString()), new Claim(ClaimTypes.NameIdentifier, Request.Headers["X-User"].ToString())], Scheme.Name);
            var permisos = RolCatalogo.RolesBase.FirstOrDefault(r => r.Nombre == role.ToString())?.Permisos ?? Array.Empty<string>();
            foreach (var permiso in permisos) identity.AddClaim(new Claim(PermisoClaim.Tipo, permiso));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    [Fact]
    public void SoloAdministradorPuedeAcceder()
    {
        var atributo = Assert.Single(typeof(InformesController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>());
        Assert.Equal("Administrador", atributo.Roles);
    }

    [Fact]
    public async Task DemandaEsTipoAdmitidoYConservaValidacionDeRango()
    {
        var controlador = new InformesController(null!);
        var resultado = Assert.IsType<BadRequestObjectResult>(await controlador.Index("demanda", new DateTime(2025, 2, 1), new DateTime(2025, 1, 1)));
        Assert.Equal("Rango de fechas no válido.", resultado.Value);
    }

    [Fact]
    public async Task RechazaFiltrosInvalidosSinConsultar()
    {
        var controlador = new InformesController(null!);
        var rango = Assert.IsType<BadRequestObjectResult>(await controlador.Index("consumo", new DateTime(2025, 2, 1), new DateTime(2025, 1, 1)));
        Assert.Equal("Rango de fechas no válido.", rango.Value);
        var tipo = Assert.IsType<BadRequestObjectResult>(await controlador.Index("otro", null, null));
        Assert.Equal("Tipo de informe no válido.", tipo.Value);
    }

    [Fact]
    public void ExportarSinIdentidadFallaCerrado()
    {
        var controlador = new InformesController(null!, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), new Firebase.Services.ExportacionInformesService());
        controlador.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
        Assert.IsType<ForbidResult>(controlador.Exportar("token", "pdf"));
    }

    [Fact]
    public void ExportarRechazaTokenDeOtroUsuarioYTokenVencido()
    {
        var proveedor = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        var protector = proveedor.CreateProtector("Informes.Exportacion", "admin").ToTimeLimitedDataProtector();
        var vigente = protector.Protect("{}", TimeSpan.FromMinutes(20));
        var vencido = protector.Protect("{}", DateTimeOffset.UtcNow.AddMinutes(-1));
        var controlador = new InformesController(null!, proveedor, new Firebase.Services.ExportacionInformesService());
        var contexto = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        contexto.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "otro") }, "test"));
        controlador.ControllerContext = new ControllerContext { HttpContext = contexto };
        Assert.Equal("La vista previa venció o no es válida. Genérela nuevamente.", Assert.IsType<BadRequestObjectResult>(controlador.Exportar(vigente, "pdf")).Value);
        contexto.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "admin") }, "test"));
        Assert.Equal("La vista previa venció o no es válida. Genérela nuevamente.", Assert.IsType<BadRequestObjectResult>(controlador.Exportar(vencido, "pdf")).Value);
    }

    [Fact]
    public void ExportarRechazaTokenYFormatoInvalidos()
    {
        var controlador = new InformesController(null!, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), new Firebase.Services.ExportacionInformesService());
        var contexto = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        contexto.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "admin") }, "test"));
        controlador.ControllerContext = new ControllerContext { HttpContext = contexto };
        Assert.Equal("Formato no válido.", Assert.IsType<BadRequestObjectResult>(controlador.Exportar("token", "otro")).Value);
        Assert.Equal("Genere una vista previa antes de exportar.", Assert.IsType<BadRequestObjectResult>(controlador.Exportar(null, "pdf")).Value);
        Assert.Equal("La vista previa venció o no es válida. Genérela nuevamente.", Assert.IsType<BadRequestObjectResult>(controlador.Exportar("invalido", "pdf")).Value);
    }

}
