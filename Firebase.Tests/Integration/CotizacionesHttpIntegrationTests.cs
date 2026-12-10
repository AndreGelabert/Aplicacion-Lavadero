using System.Net;
using System.Text.RegularExpressions;
using Firebase.Controllers;
using Firebase.Models;
using Firebase.Security;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Firebase.Tests.Integration;

public sealed class CotizacionesHttpIntegrationTests
{
    [LocalFirestoreFact]
    public async Task RespuestaUnicaCambiaEstadoYPermiteAdjudicar()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-cotiza-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var proveedor = new Proveedor { Id = "p", RazonSocial = "Proveedor", Estado = "Activo" };
        var solicitud = new SolicitudCotizacion { Id = "s", GrupoId = "g", ProveedorId = "p", EmailEnviado = true, Items = new() { new OrdenCompraItem { InsumoId = "i", NombreInsumo = "Jabon", Cantidad = 2 } } };
        proveedor.EmailOrdenes = "p@example.invalid";
        await db.Collection("proveedores").Document("p").SetAsync(proveedor);
        await db.Collection("proveedores").Document("p2").SetAsync(new Proveedor { Id = "p2", RazonSocial = "Segundo", EmailOrdenes = "p2@example.invalid" });
        await db.Collection("insumos").Document("i").SetAsync(new Insumo { Id = "i", Nombre = "Jabon" });
        var email = new Mock<IEmailSender>();
        email.Setup(x => x.EnviarAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ResultadoEnvioEmail(true, "Aceptado"));
        await db.Collection("solicitudesCotizacion").Document("s").SetAsync(solicitud);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(InsumosController).Assembly);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, ProveedorCatalogIntegrationTests.HeaderAuth>("Test", _ => { });
        builder.Services.AddAuthorization(); builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.AddSingleton(db); builder.Services.AddMemoryCache(); builder.Services.AddScoped<ConfiguracionService>();
        builder.Services.AddScoped<InsumoService>(); builder.Services.AddScoped<ProveedorService>(); builder.Services.AddScoped<StockService>(); builder.Services.AddScoped<ComprasService>();
        builder.Services.AddSingleton(Mock.Of<IAuditWriter>()); builder.Services.AddSingleton(email.Object);
        await using var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization(); app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}"); await app.StartAsync();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
            client.DefaultRequestHeaders.Add("X-Test-Permission", "Insumos.Modificar");
            var page = await client.GetStringAsync("/Insumos/Cotizaciones?grupoId=g");
            var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value; Assert.NotEmpty(token);
            Assert.Contains("Solicitudes de cotización", page);
            Assert.Contains("Registrar respuesta", page);
            Assert.Contains("Items[0].Disponible", page);
            Assert.DoesNotContain("asp-action=\"Adjudicar\"", page);
            var rechazo = await client.PostAsync("/Insumos/Adjudicar", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["id"] = "s" }));
            Assert.Equal(HttpStatusCode.Redirect, rechazo.StatusCode);
            Assert.Equal("Pendiente", (await db.Collection("solicitudesCotizacion").Document("s").GetSnapshotAsync()).ConvertTo<SolicitudCotizacion>().Estado);
            Assert.Empty((await db.Collection("ordenesCompra").GetSnapshotAsync()).Documents);
            email.Verify(x => x.EnviarAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()), Times.Never);
            var crear = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", token), new("proveedorIds", "p"), new("proveedorIds", "p2"), new("items[0].InsumoId", "i"), new("items[0].Cantidad", "3") };
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/Insumos/CrearSolicitudes", new FormUrlEncodedContent(crear))).StatusCode);
            client.DefaultRequestHeaders.Remove("X-Test-Permission"); client.DefaultRequestHeaders.Add("X-Test-Permission", "Insumos.Crear,Insumos.Modificar");
            Assert.Equal(HttpStatusCode.Redirect, (await client.PostAsync("/Insumos/CrearSolicitudes", new FormUrlEncodedContent(crear))).StatusCode);
            email.Verify(x => x.EnviarAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            page = WebUtility.HtmlDecode(await client.GetStringAsync("/Insumos/Cotizaciones"));
            var grupos = Regex.Matches(page, "/Insumos/Cotizaciones\\?grupoId=([^\"&]+)").Select(m => m.Groups[1].Value).ToArray();
            Assert.Equal(2, grupos.Length); Assert.Equal(2, grupos.Distinct().Count());
            var fields = new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["SolicitudId"] = "s", ["PlazoEntrega"] = "2", ["Items[0].InsumoId"] = "i", ["Items[0].Cantidad"] = "2", ["Items[0].PrecioUnitario"] = "5", ["Items[0].Disponible"] = "true" };
            Assert.Equal(HttpStatusCode.Redirect, (await client.PostAsync("/Insumos/RegistrarRespuesta", new FormUrlEncodedContent(fields))).StatusCode);
            page = WebUtility.HtmlDecode(await client.GetStringAsync("/Insumos/Cotizaciones?grupoId=g"));
            Assert.Contains("Respondida", page);
            Assert.Contains("10,00", page);
            Assert.Contains("Disponible", page);
            Assert.Equal(HttpStatusCode.Redirect, (await client.PostAsync("/Insumos/RegistrarRespuesta", new FormUrlEncodedContent(fields))).StatusCode);
            page = WebUtility.HtmlDecode(await client.GetStringAsync("/Insumos/Cotizaciones?grupoId=g"));
            Assert.Contains("La solicitud ya no está pendiente.", page);
            var respuestaId = Regex.Match(page, "name=\"respuestaId\" value=\"([^\"]+)\"").Groups[1].Value; Assert.NotEmpty(respuestaId);
            Assert.Equal(HttpStatusCode.Redirect, (await client.PostAsync("/Insumos/Adjudicar", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["id"] = "s", ["respuestaId"] = respuestaId }))).StatusCode);
            page = WebUtility.HtmlDecode(await client.GetStringAsync("/Insumos/Cotizaciones?grupoId=g")); Assert.Contains("Adjudicada", page);
            Assert.Contains("Adjudicada", page);

            var historica = new SolicitudCotizacion { Id = "historica", GrupoId = "historico", ProveedorId = "p", Estado = "Pendiente", Items = new() { new OrdenCompraItem { InsumoId = "i", NombreInsumo = "Jabon", Cantidad = 2 } } };
            var rival = new SolicitudCotizacion { Id = "rival", GrupoId = "historico", ProveedorId = "p2", Estado = "Respondida", Items = historica.Items };
            await db.Collection("solicitudesCotizacion").Document(historica.Id).SetAsync(historica);
            await db.Collection("solicitudesCotizacion").Document(rival.Id).SetAsync(rival);
            await db.Collection("cotizacionesRespuestas").Document("hist").SetAsync(new CotizacionRespuesta { Id = "hist", SolicitudId = "historica", ProveedorId = "p", PlazoEntrega = "3", Items = new() { new OrdenCompraItem { InsumoId = "i", NombreInsumo = "Jabon", Cantidad = 2, PrecioUnitario = 17 } } });
            await db.Collection("cotizacionesRespuestas").Document("ajena").SetAsync(new CotizacionRespuesta { Id = "ajena", SolicitudId = "rival", ProveedorId = "p2", Items = new() { new OrdenCompraItem { InsumoId = "i", Cantidad = 2, PrecioUnitario = 99 } } });
            var antes = (await db.Collection("ordenesCompra").GetSnapshotAsync()).Count;
            var ajena = await client.PostAsync("/Insumos/Adjudicar", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["id"] = "historica", ["respuestaId"] = "ajena" }));
            Assert.Equal(HttpStatusCode.Redirect, ajena.StatusCode);
            Assert.Contains("La respuesta no corresponde a la solicitud.", WebUtility.HtmlDecode(await client.GetStringAsync("/Insumos/Ordenes")));
            Assert.Equal(antes, (await db.Collection("ordenesCompra").GetSnapshotAsync()).Count);
            Assert.Equal("Pendiente", (await db.Collection("solicitudesCotizacion").Document("historica").GetSnapshotAsync()).GetValue<string>("Estado"));
            Assert.Equal("Respondida", (await db.Collection("solicitudesCotizacion").Document("rival").GetSnapshotAsync()).GetValue<string>("Estado"));
            page = WebUtility.HtmlDecode(await client.GetStringAsync("/Insumos/Cotizaciones?grupoId=historico"));
            Assert.Contains("name=\"respuestaId\" value=\"hist\"", page);
            var adjudicacion = await client.PostAsync("/Insumos/Adjudicar", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["id"] = "historica", ["respuestaId"] = "hist" }));
            Assert.Equal(HttpStatusCode.Redirect, adjudicacion.StatusCode);
            var ordenes = (await db.Collection("ordenesCompra").GetSnapshotAsync()).Documents.Select(d => d.ConvertTo<OrdenCompra>()).ToList();
            Assert.Equal(antes + 1, ordenes.Count);
            var ordenHistorica = Assert.Single(ordenes, o => o.GrupoCotizacionId == "historico");
            Assert.Equal(17, Assert.Single(ordenHistorica.Items).PrecioUnitario);
            Assert.Equal("Adjudicada", (await db.Collection("solicitudesCotizacion").Document("historica").GetSnapshotAsync()).GetValue<string>("Estado"));
            Assert.Equal("Descartada", (await db.Collection("solicitudesCotizacion").Document("rival").GetSnapshotAsync()).GetValue<string>("Estado"));
            email.Verify(x => x.EnviarAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
        }
        finally { await app.StopAsync(); }
    }

    [LocalFirestoreFact]
    public async Task EdicionYAprobacionGrupoSolicitudesHttpEditaApruebaYEnviaCorreos()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-aprob-grp-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var sol1 = new SolicitudCotizacion { Id = "sol-grp-1", GrupoId = "grupo-compulsa", ProveedorId = "p1", Estado = "PendienteAprobacion", Items = new() { new OrdenCompraItem { InsumoId = "ins-1", NombreInsumo = "Jabón", Cantidad = 5m } } };
        var sol2 = new SolicitudCotizacion { Id = "sol-grp-2", GrupoId = "grupo-compulsa", ProveedorId = "p2", Estado = "PendienteAprobacion", Items = new() { new OrdenCompraItem { InsumoId = "ins-1", NombreInsumo = "Jabón", Cantidad = 5m } } };
        await db.Collection("solicitudesCotizacion").Document(sol1.Id).SetAsync(sol1);
        await db.Collection("solicitudesCotizacion").Document(sol2.Id).SetAsync(sol2);
        await db.Collection("proveedores").Document("p1").SetAsync(new Proveedor { Id = "p1", RazonSocial = "Prov 1", EmailOrdenes = "p1@example.invalid", Estado = "Activo" });
        await db.Collection("proveedores").Document("p2").SetAsync(new Proveedor { Id = "p2", RazonSocial = "Prov 2", EmailOrdenes = "p2@example.invalid", Estado = "Activo" });
        await db.Collection("insumos").Document("ins-1").SetAsync(new Insumo { Id = "ins-1", Nombre = "Jabón", UnidadMedida = "l", Estado = "Activo" });

        var emailMock = new Mock<IEmailSender>();
        var enviados = new List<EmailMessage>();
        emailMock.Setup(x => x.EnviarAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()))
            .Callback<EmailMessage, CancellationToken>((m, _) => enviados.Add(m))
            .ReturnsAsync(new ResultadoEnvioEmail(true, "Enviado"));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(InsumosController).Assembly);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, ProveedorCatalogIntegrationTests.HeaderAuth>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.AddSingleton(db);
        builder.Services.AddMemoryCache();
        builder.Services.AddScoped<ConfiguracionService>();
        builder.Services.AddScoped<InsumoService>();
        builder.Services.AddScoped<ProveedorService>();
        builder.Services.AddScoped<StockService>();
        builder.Services.AddScoped<ComprasService>();
        builder.Services.AddSingleton(Mock.Of<IAuditWriter>());
        builder.Services.AddSingleton(emailMock.Object);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        await app.StartAsync();

        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
            {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
            };
            client.DefaultRequestHeaders.Add("X-Test-Permission", "Insumos.Modificar");

            var page = await client.GetStringAsync("/Insumos/Cotizaciones");
            var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(token);

            var editPost = await client.PostAsync("/Insumos/EditarGrupo", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["grupoId"] = "grupo-compulsa",
                ["items[0].InsumoId"] = "ins-1",
                ["items[0].Cantidad"] = "12",
                ["notas"] = "Entregar por la tarde"
            }));
            Assert.Equal(HttpStatusCode.Redirect, editPost.StatusCode);

            var post = await client.PostAsync("/Insumos/AprobarGrupo", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["grupoId"] = "grupo-compulsa"
            }));
            Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);

            var sol1Db = (await db.Collection("solicitudesCotizacion").Document("sol-grp-1").GetSnapshotAsync()).ConvertTo<SolicitudCotizacion>();
            var sol2Db = (await db.Collection("solicitudesCotizacion").Document("sol-grp-2").GetSnapshotAsync()).ConvertTo<SolicitudCotizacion>();
            Assert.Equal("Pendiente", sol1Db.Estado);
            Assert.Equal("Pendiente", sol2Db.Estado);
            Assert.Equal(12m, Assert.Single(sol1Db.Items).Cantidad);
            Assert.Equal("Entregar por la tarde", sol1Db.Notas);
            Assert.True(sol1Db.EmailEnviado);
            Assert.True(sol2Db.EmailEnviado);
            Assert.Equal(2, enviados.Count);
            Assert.All(enviados, m => Assert.Contains("Lo antes posible", m.Html));
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
