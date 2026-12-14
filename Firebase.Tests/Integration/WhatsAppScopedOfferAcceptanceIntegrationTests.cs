using Firebase.Models;
using Firebase.Models.WhatsApp;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;

namespace Firebase.Tests.Integration;

public class WhatsAppScopedOfferAcceptanceIntegrationTests
{
    [LocalFirestoreFact]
    public async Task ClaimedAcceptanceCommitsOnceAndRejectsStaleOrWrongOwnerWithoutWrites()
    {
        foreach (var scenario in new[] { "success", "selection", "revision", "incarnation", "owner", "state", "sender", "id" })
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-accept-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678", eventId = "one", account = "a";
            var now = new DateTime(2030, 1, 8, 12, 1, 0, DateTimeKind.Utc);
            var start = now.AddMinutes(-1);
            var booking = new Turno { Id = "appointment", ClienteId = "owner", Estado = "Pendiente", Origen = "test", ClaveIdempotencia = "appointment", AceptaAdelanto = true, InicioUtc = start.AddDays(2), FinUtc = start.AddDays(2).AddMinutes(30), Vehiculos = [new() { VehiculoId = "vehicle", CantidadEmpleadosRequeridos = 1, Servicios = [new() { ServicioId = "service", TiempoEstimado = 30 }] }] };
            await db.Collection("clientes").Document("owner").SetAsync(new { Id = "owner", Estado = "Activo", Email = "owner@example.invalid" });
            await db.Collection("turnos").Document("appointment").SetAsync(booking);
            await db.Collection("empleados").Document("one").SetAsync(new { Estado = "Activo" });
            await db.Collection("configuracion").Document("system_config").SetAsync(new Configuracion { CapacidadMaximaConcurrente = 1, HorariosOperacion = new() { ["Miércoles"] = "00:00-23:59", ["Jueves"] = "00:00-23:59", ["Viernes"] = "00:00-23:59", ["Sábado"] = "00:00-23:59", ["Domingo"] = "00:00-23:59", ["Lunes"] = "00:00-23:59", ["Martes"] = "00:00-23:59" } });
            await new TurnoOfertaPersistence(db).Create(new("cascade", "offer", "appointment", start, start.AddMinutes(10), start.AddDays(2), start.AddDays(1)));
            if (scenario == "owner") await db.Collection("turnos").Document("appointment").UpdateAsync("ClienteId", "other");
            var session = db.Collection("whatsapp_sessions").Document(phone);
            await session.SetAsync(new { Id = phone, ClienteId = "owner", IncarnationId = "inc", Revision = 4L, CurrentState = scenario == "state" ? "MENU_CLIENTE_AUTENTICADO" : "TURNO_OFERTA_RESPUESTA", SelectionId = "offer" });
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var meta = new MetaWhatsAppService(new HttpClient(), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null!, db);
            var message = new JsonObject { ["from"] = scenario == "sender" ? "other" : phone, ["id"] = scenario == "id" ? "other" : eventId, ["timestamp"] = "1", ["type"] = "interactive",
                ["interactive"] = new JsonObject { ["type"] = "button_reply", ["button_reply"] = new JsonObject { ["id"] = scenario == "selection" ? "oferta_si_other" : "OFERTA_SI_ offer ", ["title"] = "Sí" } } };
            await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, message.ToJsonString());
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, eventId, now, now.AddMinutes(1)))!;
            var collections = new[] { "clientes", "turnos", "empleados", "configuracion", "turno_cascadas", "turno_ofertas", "turno_ofertas_pendientes", "turno_ofertas_terminales", "turno_aceptaciones", "turno_adelanto_anclas", "coordinacion", "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" };
            async Task<List<DocumentSnapshot>> Snapshots()
            {
                var result = new List<DocumentSnapshot>();
                foreach (var name in collections) result.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                return result.OrderBy(x => x.Reference.Path).ToList();
            }
            void EqualSnapshots(List<DocumentSnapshot> before, List<DocumentSnapshot> after)
            {
                Assert.Equal(before.Select(x => x.Reference.Path), after.Select(x => x.Reference.Path));
                for (var i = 0; i < before.Count; i++) { Assert.Equal(before[i].UpdateTime, after[i].UpdateTime); Assert.Equal(before[i].ToDictionary(), after[i].ToDictionary()); }
            }
            var before = await Snapshots();
            var method = typeof(WhatsAppFlowService).GetMethod("TryCompleteScopedOfferAcceptance", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            Task<bool> Consume() => (Task<bool>)method.Invoke(flow, new object[] { account, phone, eventId, lease.Token, lease.Generation, now, scenario == "incarnation" ? "old" : "inc", scenario == "revision" ? 5L : 4L })!;
            if (scenario is "owner" or "state" or "sender" or "id") await Assert.ThrowsAsync<InvalidOperationException>(Consume);
            else Assert.Equal(scenario == "success", await Consume());
            var after = await Snapshots();
            if (scenario != "success") EqualSnapshots(before, after);
            else
            {
                Assert.Equal("Aceptada", (await db.Collection("turno_ofertas").Document("offer").GetSnapshotAsync()).GetValue<string>("Estado"));
                var appointment = await db.Collection("turnos").Document("appointment").GetSnapshotAsync();
                Assert.Equal(start.AddDays(1), appointment.GetValue<DateTime>("InicioUtc"));
                Assert.Equal(start.AddDays(1).AddMinutes(30), appointment.GetValue<DateTime>("FinUtc"));
                Assert.False((await db.Collection("turno_ofertas_pendientes").Document("appointment").GetSnapshotAsync()).Exists);
                Assert.Single((await db.Collection("turno_aceptaciones").GetSnapshotAsync()).Documents);
                var savedSession = await session.GetSnapshotAsync();
                Assert.Equal(5L, savedSession.GetValue<long>("Revision"));
                Assert.Equal("MENU_CLIENTE_AUTENTICADO", savedSession.GetValue<string>("CurrentState"));
                Assert.False(savedSession.ContainsField("SelectionId"));
                Assert.Equal("Completed", Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped").GetValue<string>("State"));
                var outbox = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_outbox");
                Assert.Equal("Pending", outbox.GetValue<string>("State"));
                var payload = outbox.GetValue<string>("InteractivePayloadJson");
                Assert.Contains("Tu turno fue adelantado.", payload);
                Assert.Contains("list", payload);
                Assert.False(await Consume());
                EqualSnapshots(after, await Snapshots());
            }
        }
    }
}
