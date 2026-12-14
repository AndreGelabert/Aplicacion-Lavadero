using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Firebase.Controllers;
using Firebase.Models;
using Firebase.Models.WhatsApp;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Firebase.Tests.Integration;

public class WhatsAppEndToEndDurableIntegrationTests
{
    private const string Secret = "synthetic-app-secret";
    private const string Account = "acct-1";

    private static string Sign(string body) => "sha256=" + Convert.ToHexString(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    private static FirestoreDb CreateDb(string prefix) =>
        new FirestoreDbBuilder { ProjectId = $"demo-{prefix}-" + Guid.NewGuid().ToString("N")[..12], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();

    private static string WebhookJson(string account, string sender, string eventId, string body) =>
        new JsonObject
        {
            ["entry"] = new JsonArray
            {
                new JsonObject
                {
                    ["changes"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["field"] = "messages",
                            ["value"] = new JsonObject
                            {
                                ["messaging_product"] = "whatsapp",
                                ["metadata"] = new JsonObject { ["phone_number_id"] = account, ["display_phone_number"] = "123456" },
                                ["messages"] = new JsonArray
                                {
                                    new JsonObject
                                    {
                                        ["from"] = sender,
                                        ["id"] = eventId,
                                        ["timestamp"] = "1",
                                        ["type"] = "text",
                                        ["text"] = new JsonObject { ["body"] = body }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }.ToJsonString();

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public List<string> SentPayloads { get; } = new();
        public Func<string, Task<HttpResponseMessage>>? Respond { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (SentPayloads) SentPayloads.Add(body);
            if (Respond != null) return await Respond(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static IHost BuildWebhookHost(FirestoreDb db, MetaWhatsAppService meta, WhatsAppFlowService flow)
    {
        var settings = Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = Account, AppSecret = Secret });
        return new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0")
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddSingleton(db);
                services.AddSingleton(settings);
                services.AddSingleton(meta);
                services.AddSingleton(flow);
                services.AddControllers().AddApplicationPart(typeof(WhatsAppWebhookController).Assembly).AddControllersAsServices();
                services.Replace(ServiceDescriptor.Transient<IControllerActivator, ServiceBasedControllerActivator>());
            })
            .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapControllers()); }))
            .Build();
    }

    private static async Task<HttpResponseMessage> PostSigned(HttpClient client, string json)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/whatsapp/webhook")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("X-Hub-Signature-256", Sign(json));
        return await client.SendAsync(req);
    }

    [LocalFirestoreFact]
    public async Task SignedWebhookPersistsBefore200AndRestartedWorkerDispatchesTypedOutbox()
    {
        var db = CreateDb("e2e-ok");
        const string phone = "5491112345678";
        await db.Collection("clientes").Document("c1").SetAsync(new Cliente
        {
            Id = "c1", TipoDocumento = "DNI", NumeroDocumento = "123", Nombre = "Ana", Apellido = "Perez",
            Telefono = "1112345678", Email = "ana@example.invalid", Estado = "Activo"
        });
        await db.Collection("configuracion").Document("lavadero").SetAsync(new { NombreLavadero = "AutoClean" });

        var handler = new ScriptedHandler();
        var settings = Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = Account, AppSecret = Secret });
        var meta = new MetaWhatsAppService(new HttpClient(handler), settings, NullLogger<MetaWhatsAppService>.Instance);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db),
            new TipoDocumentoService(db), new TipoVehiculoService(db), new LavaderoInfoService(null!, null!, NullLogger<LavaderoInfoService>.Instance),
            Mock.Of<ICarQueryService>(), NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);

        using var host = BuildWebhookHost(db, meta, flow);
        await host.StartAsync();
        try
        {
            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var payload = WebhookJson(Account, phone, "msg-1", "Hola");
            using var resp = await PostSigned(client, payload);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            // Zero Meta calls during HTTP request; persisted durably in inbox.
            Assert.Empty(handler.SentPayloads);
            Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents);
        }
        finally
        {
            await host.StopAsync();
        }

        // Simulated restart: fresh worker instance processes durable inbox, marks message as read & dispatches typed interactive outbox.
        var freshWorker = new WhatsAppDurableWorker(db, flow, meta, NullLogger<WhatsAppDurableWorker>.Instance);
        var work = await freshWorker.RunCycleAsync();
        Assert.True(work >= 2);
        Assert.Equal(2, handler.SentPayloads.Count);
        var readPayload = Assert.Single(handler.SentPayloads, p => p.Contains("\"status\":\"read\"", StringComparison.Ordinal));
        using var readDoc = JsonDocument.Parse(readPayload);
        Assert.Equal("msg-1", readDoc.RootElement.GetProperty("message_id").GetString());
        var replyPayload = Assert.Single(handler.SentPayloads, p => p.Contains("\"type\":\"interactive\"", StringComparison.Ordinal));
        using var sentDoc = JsonDocument.Parse(replyPayload);
        Assert.Equal("list", sentDoc.RootElement.GetProperty("interactive").GetProperty("type").GetString());
    }

    [LocalFirestoreFact]
    public async Task DuplicateSignedWebhooksExecuteBusinessOnceAndSendOnce()
    {
        var db = CreateDb("e2e-dup");
        const string phone = "5491112345678";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await sessions.GetOrCreateSession(phone);
        await db.Collection("clientes").Document("c1").SetAsync(new Cliente
        {
            Id = "c1", TipoDocumento = "DNI", NumeroDocumento = "123", Nombre = "Ana", Apellido = "Perez",
            Telefono = "1112345678", Email = "ana@example.invalid", Estado = "Activo"
        });
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["ClienteId"] = "c1",
            ["CurrentState"] = WhatsAppFlowStates.CONFIRMAR_EDICION,
            ["TemporaryData"] = new Dictionary<string, string> { ["campo_editado"] = "Nombre", ["nuevo_nombre"] = "Lucia" }
        });

        var handler = new ScriptedHandler();
        var settings = Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = Account, AppSecret = Secret });
        var meta = new MetaWhatsAppService(new HttpClient(handler), settings, NullLogger<MetaWhatsAppService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db), null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null, db);

        using var host = BuildWebhookHost(db, meta, flow);
        await host.StartAsync();
        try
        {
            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var payload = WebhookJson(Account, phone, "dup-1", "SÍ");
            var responses = await Task.WhenAll(PostSigned(client, payload), PostSigned(client, payload), PostSigned(client, payload));
            Assert.All(responses, r => { Assert.Equal(HttpStatusCode.OK, r.StatusCode); r.Dispose(); });
            Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents);
        }
        finally { await host.StopAsync(); }

        var worker = new WhatsAppDurableWorker(db, flow, meta, NullLogger<WhatsAppDurableWorker>.Instance, () => now, TimeSpan.FromMinutes(2));
        await worker.RunCycleAsync();
        await worker.RunCycleAsync();
        Assert.Equal(2, handler.SentPayloads.Count);
        var readPayload = Assert.Single(handler.SentPayloads, p => p.Contains("\"status\":\"read\"", StringComparison.Ordinal));
        using var readDoc = JsonDocument.Parse(readPayload);
        Assert.Equal("dup-1", readDoc.RootElement.GetProperty("message_id").GetString());
        var replyPayload = Assert.Single(handler.SentPayloads, p => p.Contains("\"type\":\"interactive\"", StringComparison.Ordinal));
        Assert.Contains("Lucia", replyPayload);
        Assert.Contains("list", replyPayload);
        Assert.Equal("Lucia", (await db.Collection("clientes").Document("c1").GetSnapshotAsync()).GetValue<string>("Nombre"));
    }

    [Fact]
    public async Task WebhookPersistenceFailureReturns500Never200()
    {
        var settings = Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = Account, AppSecret = Secret });
        var failingAdapter = new WhatsAppScopedInboxBatchAdapter((_, _, _, _) => throw new InvalidOperationException("Firestore down"));
        var controller = new WhatsAppWebhookController(settings, NullLogger<WhatsAppWebhookController>.Instance, failingAdapter);
        var json = WebhookJson(Account, "5491112345678", "fail-1", "Hola");
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        controller.Request.Headers["X-Hub-Signature-256"] = Sign(json);

        var result = Assert.IsType<StatusCodeResult>(await controller.ReceiveMessage());
        Assert.Equal(500, result.StatusCode);
    }

    [LocalFirestoreFact]
    public async Task UnknownOutboxPausesOnlyAffectedConversationUntilAdminResolutionWhileOtherConversationsProgress()
    {
        var db = CreateDb("e2e-fifo");
        const string senderA = "5491111111111", senderB = "5492222222222";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        await db.Collection("configuracion").Document("lavadero").SetAsync(new { NombreLavadero = "AutoClean" });
        await db.Collection("tiposDocumento").Document("dni").SetAsync(new { Nombre = "DNI" });
        await db.Collection("clientes").Document("cA").SetAsync(new Cliente
        {
            Id = "cA", TipoDocumento = "DNI", NumeroDocumento = "1", Nombre = "Ana", Apellido = "A",
            Telefono = "1111111111", Email = "a@x.com", Estado = "Activo"
        });
        await db.Collection("clientes").Document("cB").SetAsync(new Cliente
        {
            Id = "cB", TipoDocumento = "DNI", NumeroDocumento = "2", Nombre = "Beto", Apellido = "B",
            Telefono = "2222222222", Email = "b@x.com", Estado = "Activo"
        });

        var adapter = new WhatsAppScopedInboxBatchAdapter(db);
        using (var d1 = JsonDocument.Parse(WebhookJson(Account, senderA, "a-1", "Hola"))) Assert.True(await adapter.Register(d1.RootElement));
        using (var d2 = JsonDocument.Parse(WebhookJson(Account, senderA, "a-2", "vehiculos"))) Assert.True(await adapter.Register(d2.RootElement));
        using (var d3 = JsonDocument.Parse(WebhookJson(Account, senderB, "b-1", "Hola"))) Assert.True(await adapter.Register(d3.RootElement));

        var handler = new ScriptedHandler
        {
            Respond = body =>
            {
                // Sender A fails with uncertain transport (500); Sender B succeeds.
                if (body.Contains("1111111111", StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
        };
        var settings = Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = Account });
        var meta = new MetaWhatsAppService(new HttpClient(handler), settings, NullLogger<MetaWhatsAppService>.Instance);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db),
            new TipoDocumentoService(db), new TipoVehiculoService(db), new LavaderoInfoService(null!, null!, NullLogger<LavaderoInfoService>.Instance),
            Mock.Of<ICarQueryService>(), NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);

        var worker = new WhatsAppDurableWorker(db, flow, meta, NullLogger<WhatsAppDurableWorker>.Instance, () => now, TimeSpan.FromMinutes(2));
        await worker.RunCycleAsync();
        await worker.RunCycleAsync();

        // Sender A's first outbox is Unknown (never resent) and msg a-2 stays Pending; Sender B completed & Accepted!
        var outboxA1 = await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, Account, "a-1", 0);
        Assert.NotNull(outboxA1);
        Assert.Equal("Unknown", outboxA1.State);
        Assert.Equal(1, handler.SentPayloads.Count(p => p.Contains("1111111111", StringComparison.Ordinal)));
        Assert.Equal(1, handler.SentPayloads.Count(p => p.Contains("2222222222", StringComparison.Ordinal)));
        var outboxB1 = await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, Account, "b-1", 0);
        Assert.NotNull(outboxB1);
        Assert.Equal("Accepted", outboxB1.State);

        // Admin audited resolution clears Sender A's barrier without resending a-1, unblocking a-2!
        Assert.True(await WhatsAppWebhookInbox.ResolveScopedResponse(db, Account, senderA, "a-1", outboxA1.Generation, "admin-1", "ticket-1", now));
        handler.Respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        await worker.RunCycleAsync();
        Assert.Equal(1, handler.SentPayloads.Count(p => p.Contains("1111111111", StringComparison.Ordinal) && p.Contains("Bienvenido", StringComparison.Ordinal)));
        var outboxA2 = await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, Account, "a-2", 0);
        Assert.NotNull(outboxA2);
        Assert.Equal("Accepted", outboxA2.State);
    }

    [LocalFirestoreFact]
    public async Task PermanentMetaFailureMarksOutboxFailedAndLeaseExpiryAndCorruptMessageRecoverSafely()
    {
        var db = CreateDb("e2e-rec");
        const string senderOk = "5491112345678", senderBad = "5493333333333";
        var clock = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        await db.Collection("clientes").Document("c1").SetAsync(new Cliente
        {
            Id = "c1", TipoDocumento = "DNI", NumeroDocumento = "123", Nombre = "Ana", Apellido = "Perez",
            Telefono = "1112345678", Email = "ana@example.invalid", Estado = "Activo"
        });
        await db.Collection("configuracion").Document("lavadero").SetAsync(new { NombreLavadero = "AutoClean" });

        // 1. Corrupt payload on senderBad + valid message on senderOk with an expired lease (simulating crashed worker)
        await WhatsAppWebhookInbox.RegisterScoped(db, Account, senderBad, "bad-1", "{not-json");
        await WhatsAppWebhookInbox.RegisterScoped(db, Account, senderOk, "ok-1",
            new JsonObject { ["from"] = senderOk, ["id"] = "ok-1", ["timestamp"] = "1", ["type"] = "text", ["text"] = new JsonObject { ["body"] = "Hola" } }.ToJsonString());
        // Simulate worker 1 claiming ok-1 and crashing before completing
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, Account, senderOk, "ok-1", clock, clock.AddMinutes(1)));

        // Advance clock past lease expiry
        clock = clock.AddMinutes(2);

        // Permanent 400 from Meta on dispatch
        var handler = new ScriptedHandler { Respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)) };
        var settings = Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = Account });
        var meta = new MetaWhatsAppService(new HttpClient(handler), settings, NullLogger<MetaWhatsAppService>.Instance);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db),
            new TipoDocumentoService(db), new TipoVehiculoService(db), new LavaderoInfoService(null!, null!, NullLogger<LavaderoInfoService>.Instance),
            Mock.Of<ICarQueryService>(), NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);

        var worker = new WhatsAppDurableWorker(db, flow, meta, NullLogger<WhatsAppDurableWorker>.Instance, () => clock, TimeSpan.FromMinutes(2));
        await worker.RunCycleAsync();

        // Corrupt message is quarantined as Failed/Permanent; ok-1 recovered after lease expiry and outbox marked Failed (no resend).
        var badDoc = (await db.Collection("whatsapp_inbox_scoped").WhereEqualTo("Id", "bad-1").GetSnapshotAsync()).Documents.Single();
        Assert.Equal("Failed", badDoc.GetValue<string>("State"));
        Assert.Equal("Permanent", badDoc.GetValue<string>("Failure"));
        var okDoc = (await db.Collection("whatsapp_inbox_scoped").WhereEqualTo("Id", "ok-1").GetSnapshotAsync()).Documents.Single();
        Assert.Equal("Completed", okDoc.GetValue<string>("State"));
        var outboxOk = await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, Account, "ok-1", 0);
        Assert.NotNull(outboxOk);
        Assert.Equal("Failed", outboxOk.State);
        Assert.Equal(2, handler.SentPayloads.Count);
        var readPayload = Assert.Single(handler.SentPayloads, p => p.Contains("\"status\":\"read\"", StringComparison.Ordinal));
        using var readDoc = JsonDocument.Parse(readPayload);
        Assert.Equal("ok-1", readDoc.RootElement.GetProperty("message_id").GetString());
        var replyPayload = Assert.Single(handler.SentPayloads, p => p.Contains("\"type\":\"interactive\"", StringComparison.Ordinal));
        using var replyDoc = JsonDocument.Parse(replyPayload);
        Assert.Equal("interactive", replyDoc.RootElement.GetProperty("type").GetString());

        // Subsequent cycle does not retry Failed outbox or Failed inbox.
        await worker.RunCycleAsync();
        Assert.Equal(2, handler.SentPayloads.Count);
    }

    [LocalFirestoreFact]
    public async Task SignedWebhookWakesDurableHostImmediatelyEvenWithLongPollInterval()
    {
        var db = CreateDb("e2e-wakeup");
        const string phone = "5491112345678";
        await db.Collection("clientes").Document("c1").SetAsync(new Cliente
        {
            Id = "c1", TipoDocumento = "DNI", NumeroDocumento = "123", Nombre = "Ana", Apellido = "Perez",
            Telefono = "1112345678", Email = "ana@example.invalid", Estado = "Activo"
        });
        await db.Collection("configuracion").Document("lavadero").SetAsync(new { NombreLavadero = "AutoClean" });

        var handler = new ScriptedHandler();
        var dispatched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Respond = body =>
        {
            if (body.Contains("\"type\":\"interactive\"", StringComparison.Ordinal))
                dispatched.TrySetResult(true);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        var settings = Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = Account, AppSecret = Secret });
        var meta = new MetaWhatsAppService(new HttpClient(handler), settings, NullLogger<MetaWhatsAppService>.Instance);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db),
            new TipoDocumentoService(db), new TipoVehiculoService(db), new LavaderoInfoService(null!, null!, NullLogger<LavaderoInfoService>.Instance),
            Mock.Of<ICarQueryService>(), NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);
        var wakeup = new WhatsAppDurableWakeup();

        using var host = new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0")
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddSingleton(db);
                services.AddSingleton(settings);
                services.AddSingleton(meta);
                services.AddSingleton(flow);
                services.AddSingleton(wakeup);
                services.AddScoped<WhatsAppDurableWorker>();
                services.AddHostedService(sp => new Firebase.BackgroundServices.WhatsAppDurableHost(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<Firebase.BackgroundServices.WhatsAppDurableHost>.Instance,
                    TimeSpan.FromSeconds(30),
                    sp.GetRequiredService<WhatsAppDurableWakeup>()));
                services.AddControllers().AddApplicationPart(typeof(WhatsAppWebhookController).Assembly).AddControllersAsServices();
                services.Replace(ServiceDescriptor.Transient<IControllerActivator, ServiceBasedControllerActivator>());
            })
            .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapControllers()); }))
            .Build();

        await host.StartAsync();
        try
        {
            await Task.Delay(250);
            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            using var resp = await PostSigned(client, WebhookJson(Account, phone, "wake-1", "Hola"));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var completed = await Task.WhenAny(dispatched.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(dispatched.Task, completed);
        }
        finally
        {
            await host.StopAsync();
        }
    }
}
