using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Firebase.Controllers;
using Firebase.Models;
using Firebase.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Firebase.Tests.Integration;

public class WhatsAppWebhookHttpTests
{
    private const string Secret = "synthetic-secret";
    private const string Body = "{ \"entry\":[{\"changes\":[{\"field\":\"messages\",\"value\":{\"messaging_product\":\"whatsapp\",\"messages\":[{\"from\":\"123\",\"id\":\"id\",\"timestamp\":\"123\",\"type\":\"text\",\"text\":{\"body\":\"hello\"}}]}}]}]}";
    private static string Sign(string body) => "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong")]
    [InlineData("tampered")]
    [InlineData("no-secret")]
    [InlineData("valid")]
    [InlineData("chunked-oversized")]
    public async Task PublicWebhook_AuthenticatesRawBodyBeforeMessageEffects(string scenario)
    {
        var handler = new ReceiptHandler();
        var flowLogger = new FlowLogger();
        var settings = Options.Create(new WhatsAppSettings { AccessToken = "synthetic", PhoneNumberId = "synthetic", VerifyToken = "synthetic", AppSecret = scenario == "no-secret" ? null : Secret });
        var meta = new MetaWhatsAppService(new HttpClient(handler), settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<MetaWhatsAppService>.Instance);
        var flow = new WhatsAppFlowService(null!, meta, null!, null!, null!, null!, null!, null!, flowLogger);
        using var host = new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0")
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddControllers().AddApplicationPart(typeof(WhatsAppWebhookController).Assembly);
                services.Replace(ServiceDescriptor.Transient<IControllerActivator, ServiceBasedControllerActivator>());
                services.AddTransient(provider => new WhatsAppWebhookController(settings, flow, meta, provider.GetRequiredService<ILogger<WhatsAppWebhookController>>()));
            })
            .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapControllers()); })).Build();
        await host.StartAsync();
        try
        {
            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var payload = scenario == "tampered" ? Body + " " : scenario == "chunked-oversized" ? Body + new string(' ', 1024 * 1024) : Body;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/whatsapp/webhook") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            if (scenario == "chunked-oversized")
            {
                request.Content.Headers.ContentLength = null;
                request.Headers.TransferEncodingChunked = true;
            }
            if (scenario != "missing") request.Headers.TryAddWithoutValidation("X-Hub-Signature-256", scenario == "wrong" ? "sha256=" + new string('0', 64) : Sign(payload));
            if (scenario == "tampered") request.Headers.Remove("X-Hub-Signature-256");
            if (scenario == "tampered") request.Headers.TryAddWithoutValidation("X-Hub-Signature-256", Sign(Body));
            using var response = await client.SendAsync(request);
            Assert.Equal(scenario == "valid" ? HttpStatusCode.InternalServerError : scenario == "chunked-oversized" ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(scenario == "valid" ? 1 : 0, handler.Calls);
            Assert.Equal(scenario == "valid" ? 1 : 0, flowLogger.Entries);
        }
        finally { await host.StopAsync(); }
    }

    [LocalFirestoreFact]
    public async Task SignedWebhook_PreservesIncomingTextSelection()
    {
        var cases = new[]
        {
            ("\"type\":\"text\",\"text\":{\"body\":\"mis_turnos\"},\"button\":{\"id\":\"ignored\",\"title\":\"ignored\",\"payload\":\"reservar_turno\"}", false),
            ("\"type\":\"interactive\",\"interactive\":{\"type\":\"button_reply\",\"button_reply\":{\"id\":\"mis_turnos\",\"title\":\"ignored\"},\"list_reply\":{\"id\":\"reservar_turno\",\"title\":\"ignored\"}}", false),
            ("\"type\":\"interactive\",\"interactive\":{\"type\":\"list_reply\",\"button_reply\":{\"id\":\"reservar_turno\",\"title\":\"ignored\"},\"list_reply\":{\"id\":\"mis_turnos\",\"title\":\"ignored\"}}", false),
            ("\"type\":\"button\",\"button\":{\"id\":\"ignored\",\"title\":\"ignored\",\"payload\":\"mis_turnos\",\"text\":\"reservar_turno\"}", false),
            ("\"type\":\"button\",\"button\":{\"id\":\"ignored\",\"title\":\"ignored\",\"payload\":null,\"text\":\"reservar_turno\"}", true),
            ("\"type\":\"button\",\"button\":{\"id\":\"ignored\",\"title\":\"ignored\",\"payload\":\"\",\"text\":\"reservar_turno\"}", false)
        };
        foreach (var (content, booking) in cases)
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-wa-http-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678";
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            await sessions.GetOrCreateSession(phone);
            await sessions.AssociateClienteToSession(phone, "owner");
            var before = await sessions.GetOrCreateSession(phone);
            await db.Collection("vehiculos").Document("owned").SetAsync(new { ClienteId = "owner", Patente = "ABC123", Estado = "Activo", TipoVehiculo = "Auto" });
            var handler = new CaptureHandler();
            var settings = Options.Create(new WhatsAppSettings { AccessToken = "synthetic", PhoneNumberId = "synthetic", VerifyToken = "synthetic", AppSecret = Secret });
            var meta = new MetaWhatsAppService(new HttpClient(handler), settings, NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);
            var controller = new WhatsAppWebhookController(settings, flow, meta, NullLogger<WhatsAppWebhookController>.Instance);
            var json = "{\"entry\":[{\"changes\":[{\"field\":\"messages\",\"value\":{\"messaging_product\":\"whatsapp\",\"messages\":[{\"from\":\"" + phone + "\",\"id\":\"id\",\"timestamp\":\"123\"," + content + "}]}}]}]}";
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
            controller.Request.Headers["X-Hub-Signature-256"] = Sign(json);
            Assert.IsType<OkResult>(await controller.ReceiveMessage());
            var session = await sessions.GetOrCreateSession(phone);
            if (content.Contains("\"payload\":\"\""))
            {
                Assert.Empty(handler.Messages);
                Assert.Equal("MENU_CLIENTE_AUTENTICADO", session.CurrentState);
                Assert.Equal(before.Revision, session.Revision);
            }
            else
            {
                Assert.Equal(booking ? 2 : 3, handler.Messages.Count);
                using var receipt = JsonDocument.Parse(handler.Messages[0]);
                Assert.Equal("read", receipt.RootElement.GetProperty("status").GetString());
                Assert.Equal("id", receipt.RootElement.GetProperty("message_id").GetString());
                using var response = JsonDocument.Parse(handler.Messages[1]);
                if (booking) Assert.Contains("ABC123", response.RootElement.ToString());
                else
                {
                    Assert.Contains("No tienes próximos turnos", response.RootElement.GetProperty("text").GetProperty("body").GetString());
                    using var menu = JsonDocument.Parse(handler.Messages[2]);
                    Assert.Equal("list", menu.RootElement.GetProperty("interactive").GetProperty("type").GetString());
                    Assert.Contains("mis_turnos", menu.RootElement.ToString());
                }
                Assert.Equal(booking ? "TURNO_RESERVA_VEHICULO" : "MENU_TURNOS", session.CurrentState);
                Assert.Equal(before.Revision + 1, session.Revision);
            }
            Assert.Empty((await db.Collection("turnos").GetSnapshotAsync()).Documents);
        }
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<string> Messages { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Messages.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ReceiptHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class FlowLogger : ILogger<WhatsAppFlowService>
    {
        public int Entries { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("Procesando mensaje entrante", StringComparison.Ordinal)) Entries++;
        }
    }
}
