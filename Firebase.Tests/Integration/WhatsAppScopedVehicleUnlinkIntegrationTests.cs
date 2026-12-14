using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Firebase.Models;
using Firebase.Models.WhatsApp;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Firebase.Tests.Integration;

public class WhatsAppScopedVehicleUnlinkIntegrationTests
{
    private sealed class NoTransport : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Calls++; throw new InvalidOperationException("Unexpected transport"); }
    }

    [LocalFirestoreFact]
    public async Task ClaimedConfirmationUnlinksOnceOrRejectsWithoutWrites()
    {
        foreach (var scenario in new[] { "secondary", "last", "primary", "missing", "unlinked", "owner", "state", "input", "revision", "incarnation", "sender", "id" })
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-unlink-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678", account = "a", eventId = "one", owner = "client";
            var now = new DateTime(2030, 1, 8, 12, 1, 0, DateTimeKind.Utc);
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var initial = await sessions.GetOrCreateSession(phone);
            var sessionRef = db.Collection("whatsapp_sessions").Document(phone);
            await sessionRef.UpdateAsync(new Dictionary<string, object> { ["ClienteId"] = scenario == "owner" ? "other" : owner,
                ["CurrentState"] = scenario == "state" ? WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO : WhatsAppFlowStates.CONFIRMAR_ELIMINAR_VEHICULO,
                ["TemporaryData"] = new Dictionary<string, string> { ["vehiculo_modificar_id"] = "car", ["unrelated"] = "keep" } });
            await db.Collection("clientes").Document(owner).SetAsync(new Cliente { Id = owner, TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez", Telefono = "1234567890", Email = "ana@example.invalid", Estado = "Activo", VehiculosIds = new() { "car", "other-car" } });
            var vehicleRef = db.Collection("vehiculos").Document("car");
            if (scenario != "missing")
                await vehicleRef.SetAsync(new Vehiculo { Id = "car", Patente = "ABC123", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo",
                    ClienteId = scenario is "secondary" or "unlinked" ? "primary" : owner,
                    ClientesIds = scenario == "unlinked" ? new() { "primary" } : scenario == "secondary" ? new() { "primary", owner } : scenario == "primary" ? new() { owner, "other" } : new() { owner }, ClaveAsociacionHash = "KEY" });
            var handler = new NoTransport();
            var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db), null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null, db);
            var message = new JsonObject { ["from"] = scenario == "sender" ? "other" : phone, ["id"] = scenario == "id" ? "other" : eventId, ["timestamp"] = "1", ["type"] = "text", ["text"] = new JsonObject { ["body"] = scenario == "input" ? "NO" : " SÍ " } };
            var raw = message.ToJsonString();
            await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, raw);
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, eventId, now, now.AddMinutes(1)))!;
            var collections = new[] { "clientes", "vehiculos", "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" };
            async Task<List<DocumentSnapshot>> Snapshots()
            {
                var result = new List<DocumentSnapshot>();
                foreach (var name in collections) result.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                return result.OrderBy(x => x.Reference.Path).ToList();
            }
            void Unchanged(List<DocumentSnapshot> before, List<DocumentSnapshot> after)
            {
                Assert.Equal(before.Select(x => x.Reference.Path), after.Select(x => x.Reference.Path));
                for (var i = 0; i < before.Count; i++) { Assert.Equal(before[i].UpdateTime, after[i].UpdateTime); Assert.Equal(before[i].ToDictionary(), after[i].ToDictionary()); }
            }
            var before = await Snapshots();
            var method = typeof(WhatsAppFlowService).GetMethod("TryCompleteScopedVehicleUnlink", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            Task<bool> Consume() => (Task<bool>)method.Invoke(flow, new object[] { account, phone, eventId, lease.Token, lease.Generation, now, scenario == "incarnation" ? "old" : initial.IncarnationId!, scenario == "revision" ? initial.Revision + 1 : initial.Revision })!;
            if (scenario is "sender" or "id") await Assert.ThrowsAsync<InvalidOperationException>(Consume);
            else Assert.Equal(scenario is "secondary" or "last", await Consume());
            var after = await Snapshots();
            if (scenario is not ("secondary" or "last")) Unchanged(before, after);
            else
            {
                var vehicle = await vehicleRef.GetSnapshotAsync();
                Assert.DoesNotContain(owner, vehicle.GetValue<List<string>>("ClientesIds"));
                Assert.Equal(scenario == "last" ? "" : "primary", vehicle.GetValue<string>("ClienteId"));
                Assert.Equal(scenario == "last" ? "Inactivo" : "Activo", vehicle.GetValue<string>("Estado"));
                Assert.Equal(scenario == "last" ? null : "KEY", vehicle.GetValue<string>("ClaveAsociacionHash"));
                var client = await db.Collection("clientes").Document(owner).GetSnapshotAsync();
                Assert.Equal(new[] { "other-car" }, client.GetValue<List<string>>("VehiculosIds"));
                var session = await sessionRef.GetSnapshotAsync();
                Assert.Equal(owner, session.GetValue<string>("ClienteId")); Assert.Equal(initial.Revision + 1, session.GetValue<long>("Revision"));
                Assert.Equal(WhatsAppFlowStates.MENU_VEHICULOS, session.GetValue<string>("CurrentState")); Assert.Equal(now, session.GetValue<DateTime>("LastInteraction"));
                Assert.Equal("Completed", Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped").GetValue<string>("State"));
                var intent = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_outbox");
                Assert.Equal("Pending", intent.GetValue<string>("State"));
                var interactivePayload = intent.GetValue<string>("InteractivePayloadJson");
                using var interactiveDoc = System.Text.Json.JsonDocument.Parse(interactivePayload);
                var bodyText = interactiveDoc.RootElement.GetProperty("interactive").GetProperty("body").GetProperty("text").GetString()!;
                Assert.Contains("Vehículo desvinculado correctamente", bodyText);
                Assert.Contains("ABC123", bodyText);
                Assert.Equal("list", interactiveDoc.RootElement.GetProperty("interactive").GetProperty("type").GetString());
                Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, (await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, raw)).Result);
                Assert.False(await Consume()); Unchanged(after, await Snapshots());
            }
            Assert.Equal(0, handler.Calls);
        }
    }
}
