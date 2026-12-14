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

public class WhatsAppScopedAssociatedRegistrationIntegrationTests
{
    private sealed class NoTransport : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Calls++; throw new InvalidOperationException("Unexpected transport"); }
    }

    [LocalFirestoreFact]
    public async Task ClaimedAssociationCommitsOnceOrRejectsWithoutWrites()
    {
        foreach (var scenario in new[] { "shared", "orphan", "missing", "not-reclaimable", "wrong-key", "revision", "incarnation", "sender", "id" })
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-reg-assoc-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678", account = "a", eventId = "one";
            var now = new DateTime(2030, 1, 8, 12, 1, 0, DateTimeKind.Utc);
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var initial = await sessions.GetOrCreateSession(phone);
            var orphan = scenario is "orphan" or "not-reclaimable";
            var keyHash = VehiculoService.HashClaveAsociacion("ABCD-EFGH");
            var vehicleRef = db.Collection("vehiculos").Document("car");
            if (scenario != "missing")
                await vehicleRef.SetAsync(new Vehiculo { Id = "car", Patente = "ABC123", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco",
                    Estado = scenario == "orphan" ? "Inactivo" : "Activo", ClienteId = scenario == "orphan" ? "" : "owner",
                    ClientesIds = scenario == "orphan" ? new() : new() { "owner" }, ClaveAsociacionHash = scenario == "orphan" ? "" : keyHash });
            var sessionRef = db.Collection("whatsapp_sessions").Document(phone);
            await sessionRef.UpdateAsync(new Dictionary<string, object> {
                ["CurrentState"] = WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION,
                ["TemporaryData"] = new Dictionary<string, string> { ["RegistroInicial"] = "true", ["TipoDocumento"] = "DNI", ["NumeroDocumento"] = "12345678",
                    ["Nombre"] = "Ana", ["Apellido"] = "Perez", ["Email"] = "ana@example.invalid", ["NotificarPorWhatsApp"] = "true", ["NotificarPorEmail"] = "false",
                    ["AsociarVehiculoId"] = "car", ["AsociarSinDueno"] = orphan ? "true" : "false", ["AsociarClaveHash"] = scenario == "wrong-key" ? "wrong" : keyHash, ["unrelated"] = "keep" }
            });
            var handler = new NoTransport();
            var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db), null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null, db);
            var message = new JsonObject { ["from"] = scenario == "sender" ? "other" : phone, ["id"] = scenario == "id" ? "other" : eventId, ["timestamp"] = "1", ["type"] = "text", ["text"] = new JsonObject { ["body"] = " SÍ " } };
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
            var method = typeof(WhatsAppFlowService).GetMethod("TryCompleteScopedAssociatedRegistration", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            Task<bool> Consume() => (Task<bool>)method.Invoke(flow, new object[] { account, phone, eventId, lease.Token, lease.Generation, now, scenario == "incarnation" ? "old" : initial.IncarnationId!, scenario == "revision" ? initial.Revision + 1 : initial.Revision })!;
            if (scenario is "sender" or "id") await Assert.ThrowsAsync<InvalidOperationException>(Consume);
            else Assert.Equal(scenario is "shared" or "orphan", await Consume());
            var after = await Snapshots();
            if (scenario is not ("shared" or "orphan")) Unchanged(before, after);
            else
            {
                var client = Assert.Single(after, x => x.Reference.Parent.Id == "clientes");
                Assert.Equal("Ana", client.GetValue<string>("Nombre")); Assert.Contains("car", client.GetValue<List<string>>("VehiculosIds"));
                var vehicle = await vehicleRef.GetSnapshotAsync();
                Assert.Equal(orphan ? client.Id : "owner", vehicle.GetValue<string>("ClienteId"));
                Assert.Contains(client.Id, vehicle.GetValue<List<string>>("ClientesIds"));
                if (!orphan) { Assert.Contains("owner", vehicle.GetValue<List<string>>("ClientesIds")); Assert.Equal(keyHash, vehicle.GetValue<string>("ClaveAsociacionHash")); }
                var session = await sessionRef.GetSnapshotAsync();
                Assert.Equal(client.Id, session.GetValue<string>("ClienteId")); Assert.Equal(initial.Revision + 1, session.GetValue<long>("Revision"));
                Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, session.GetValue<string>("CurrentState")); Assert.Equal(now, session.GetValue<DateTime>("LastInteraction"));
                Assert.Equal("Completed", Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped").GetValue<string>("State"));
                var intent = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_outbox");
                Assert.Equal("Pending", intent.GetValue<string>("State"));
                using var interactiveDoc = System.Text.Json.JsonDocument.Parse(intent.GetValue<string>("InteractivePayloadJson"));
                Assert.Equal("list", interactiveDoc.RootElement.GetProperty("interactive").GetProperty("type").GetString());
                var text = interactiveDoc.RootElement.GetProperty("interactive").GetProperty("body").GetProperty("text").GetString()!;
                Assert.Contains("🔗 Te has vinculado al vehículo:", text); Assert.Contains("Toyota Corolla - ABC123", text);
                if (orphan) { Assert.Contains("Clave de asociación", text); Assert.NotEmpty(vehicle.GetValue<string>("ClaveAsociacionHash")); }
                else Assert.DoesNotContain("Clave de asociación", text);
                Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, (await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, raw)).Result);
                Assert.False(await Consume()); Unchanged(after, await Snapshots());
            }
            Assert.Equal(0, handler.Calls);
        }
    }
}
