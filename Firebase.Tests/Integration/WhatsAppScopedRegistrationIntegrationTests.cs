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

public class WhatsAppScopedRegistrationIntegrationTests
{
    private sealed class NoTransport : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Unexpected transport");
        }
    }

    [LocalFirestoreFact]
    public async Task ClaimedRegistrationCommitsOnceAndRejectsStaleOrInvalidMessagesWithoutWrites()
    {
        foreach (var scenario in new[] { "success", "revision", "incarnation", "input", "sender", "id" })
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-reg-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678", account = "a", eventId = "one";
            var now = new DateTime(2030, 1, 8, 12, 1, 0, DateTimeKind.Utc);
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var initial = await sessions.GetOrCreateSession(phone);
            var sessionRef = db.Collection("whatsapp_sessions").Document(phone);
            await sessionRef.UpdateAsync(new Dictionary<string, object> {
                ["CurrentState"] = WhatsAppFlowStates.VEHICULO_CONFIRMACION,
                ["TemporaryData"] = new Dictionary<string, string> {
                    ["RegistroInicial"] = "true", ["ClienteDatosConfirmados"] = "true", ["TipoDocumento"] = "DNI",
                    ["NumeroDocumento"] = "12345678", ["Nombre"] = "Ana", ["Apellido"] = "Perez", ["Email"] = "ana@example.invalid",
                    ["NotificarPorWhatsApp"] = "true", ["NotificarPorEmail"] = "false", ["VehiculoPatente"] = "ABC123",
                    ["VehiculoTipo"] = "Auto", ["VehiculoMarca"] = "Toyota", ["VehiculoModelo"] = "Corolla", ["VehiculoColor"] = "Blanco", ["unrelated"] = "keep"
                }
            });
            var handler = new NoTransport();
            var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db), null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null, db);
            var message = new JsonObject { ["from"] = scenario == "sender" ? "other" : phone, ["id"] = scenario == "id" ? "other" : eventId, ["timestamp"] = "1", ["type"] = "text", ["text"] = new JsonObject { ["body"] = scenario == "input" ? "no" : " SÍ " } };
            var raw = message.ToJsonString();
            await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, raw);
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, eventId, now, now.AddMinutes(1)))!;
            var collections = new[] { "clientes", "vehiculos", "vehicleCatalogueProposals", "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" };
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
            var method = typeof(WhatsAppFlowService).GetMethod("TryCompleteScopedRegistration", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            Task<bool> Consume() => (Task<bool>)method.Invoke(flow, new object[] { account, phone, eventId, lease.Token, lease.Generation, now, scenario == "incarnation" ? "old" : initial.IncarnationId!, scenario == "revision" ? initial.Revision + 1 : initial.Revision })!;
            if (scenario is "sender" or "id") await Assert.ThrowsAsync<InvalidOperationException>(Consume);
            else Assert.Equal(scenario == "success", await Consume());
            var after = await Snapshots();
            if (scenario != "success") Unchanged(before, after);
            else
            {
                var client = Assert.Single(after, x => x.Reference.Parent.Id == "clientes");
                var vehicle = Assert.Single(after, x => x.Reference.Parent.Id == "vehiculos");
                Assert.Equal("Ana", client.GetValue<string>("Nombre")); Assert.Equal("Perez", client.GetValue<string>("Apellido"));
                Assert.Equal("12345678", client.GetValue<string>("NumeroDocumento")); Assert.Equal("ana@example.invalid", client.GetValue<string>("Email"));
                Assert.True(client.GetValue<bool>("NotificarPorWhatsApp")); Assert.False(client.GetValue<bool>("NotificarPorEmail"));
                Assert.Equal("ABC123", vehicle.GetValue<string>("Patente")); Assert.Equal(client.Id, vehicle.GetValue<string>("ClienteId"));
                Assert.Contains(vehicle.Id, client.GetValue<List<string>>("VehiculosIds"));
                var saved = await sessionRef.GetSnapshotAsync();
                Assert.Equal(client.Id, saved.GetValue<string>("ClienteId")); Assert.Equal(initial.Revision + 1, saved.GetValue<long>("Revision"));
                Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, saved.GetValue<string>("CurrentState")); Assert.Equal(now, saved.GetValue<DateTime>("LastInteraction"));
                var temp = saved.GetValue<Dictionary<string, object>>("TemporaryData"); Assert.Equal("keep", temp["unrelated"]); Assert.False(temp.ContainsKey("Nombre")); Assert.False(temp.ContainsKey("VehiculoPatente"));
                Assert.Equal("Completed", Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped").GetValue<string>("State"));
                var intent = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_outbox");
                Assert.Equal("Pending", intent.GetValue<string>("State"));
                using var interactiveDoc = System.Text.Json.JsonDocument.Parse(intent.GetValue<string>("InteractivePayloadJson"));
                Assert.Equal("list", interactiveDoc.RootElement.GetProperty("interactive").GetProperty("type").GetString());
                var bodyText = interactiveDoc.RootElement.GetProperty("interactive").GetProperty("body").GetProperty("text").GetString()!;
                Assert.Contains("✅ ¡Registro completado con éxito, Ana!", bodyText);
                Assert.Contains("Clave de asociación", bodyText);
                Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, (await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, raw)).Result);
                Assert.False(await Consume()); Unchanged(after, await Snapshots());
            }
            Assert.Equal(0, handler.Calls);
        }
    }
}
