using System.Net;
using System.Text.Json.Nodes;
using Firebase.Models;
using Firebase.Models.WhatsApp;
using Microsoft.Extensions.Options;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Firebase.Tests.Integration;

public class WhatsAppSessionTransitionIntegrationTests
{
    private sealed class MenuCaptureHandler(DocumentReference session) : HttpMessageHandler
    {
        public List<(string Body, DocumentSnapshot Session)> Sends { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends.Add((await request.Content!.ReadAsStringAsync(cancellationToken), await session.GetSnapshotAsync()));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [LocalFirestoreFact]
    public async Task TurnosMenuCallersPreservePayloadAndStateBeforeSend()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-menu-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        const string phone = "5491112345678";
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await sessions.GetOrCreateSession(phone);
        await sessions.AssociateClienteToSession(phone, "owner");
        await sessions.SaveTemporaryData(phone, "key", "value");
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var handler = new MenuCaptureHandler(doc);
        var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);
        var expected = JsonNode.Parse("""
            {"messaging_product":"whatsapp","to":"541112345678","type":"interactive","interactive":{
              "type":"list","header":null,"body":{"text":"📅 *Gestión de Turnos*\n\n¿Qué deseas hacer?"},"footer":null,
              "action":{"buttons":null,"button":"📋 Ver opciones","sections":[{"title":"Opciones de turnos","rows":[
                {"id":"reservar_turno","title":"📅 Pedir turno","description":"Reservar un nuevo turno"},
                {"id":"mis_turnos","title":"📋 Mis turnos","description":"Consultar próximos turnos agendados"},
                {"id":"cancelar_turno","title":"❌ Cancelar turno","description":"Cancelar un turno pendiente"},
                {"id":"ofertas_turno","title":"⚡ Ofertas de adelanto","description":"Consultar turnos más tempranos"},
                {"id":"menu_principal","title":"🏠 Menú principal","description":"Volver al menú anterior"}
              ]}]}}}
            """);
        foreach (var input in new[] { "turnos", "mis_turnos" })
        {
            await sessions.UpdateSessionState(phone, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
            var before = await doc.GetSnapshotAsync();
            handler.Sends.Clear();
            await flow.ProcessMessage(phone, input);
            Assert.Equal(input == "turnos" ? 1 : 2, handler.Sends.Count);
            if (input == "mis_turnos")
            {
                var emptyMessage = JsonNode.Parse("""
                    {"messaging_product":"whatsapp","recipient_type":"individual","to":"541112345678","type":"text",
                     "text":{"body":"📭 No tienes próximos turnos.","preview_url":null}}
                    """);
                Assert.True(JsonNode.DeepEquals(emptyMessage, JsonNode.Parse(handler.Sends[0].Body)), handler.Sends[0].Body);
                Assert.Equal(before.UpdateTime, handler.Sends[0].Session.UpdateTime);
            }
            var send = handler.Sends.Last();
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(send.Body)), send.Body);
            var sent = send.Session.ToDictionary();
            var original = before.ToDictionary();
            Assert.Equal(WhatsAppFlowStates.MENU_TURNOS, sent["CurrentState"]);
            Assert.Equal((long)original["Revision"] + 1, sent["Revision"]);
            Assert.Equal(send.Session.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
            foreach (var key in new[] { "CurrentState", "Revision", "LastInteraction" }) { sent.Remove(key); original.Remove(key); }
            Assert.Equal(original.Keys.OrderBy(x => x), sent.Keys.OrderBy(x => x));
            foreach (var key in original.Keys.Where(x => x != "TemporaryData")) Assert.Equal(original[key], sent[key]);
            Assert.Equal((Dictionary<string, object>)original["TemporaryData"], (Dictionary<string, object>)sent["TemporaryData"]);
        }
    }

    [LocalFirestoreFact]
    public async Task BatchToTurnosMenuDispatchReleasesNextFifoMessage()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-menu-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        const string phone = "5491112345678", account = "a";
        const string first = "{ \"id\":\"one\", \"from\":\"5491112345678\", \"timestamp\":\"1\", \"type\":\"text\", \"text\":{\"body\":\"turnos\"}, \"unknown\":{\"x\":1} }";
        const string second = "{ \"id\":\"two\", \"from\":\"5491112345678\", \"timestamp\":\"2\", \"type\":\"text\", \"text\":{\"body\":\"turnos\"}, \"unknown\":[1,2] }";
        using var batch = System.Text.Json.JsonDocument.Parse("{\"entry\":[{\"changes\":[{\"field\":\"messages\",\"value\":{\"messages\":[" + first + "," + second + "]}}]}]}");
        var adapter = new WhatsAppInboxBatchAdapter(async (id, payload) => (await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, id, payload)).Result);
        Assert.True(await adapter.Register(batch.RootElement));
        var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        var one = Assert.Single(messages, x => x.GetValue<string>("Id") == "one");
        var two = Assert.Single(messages, x => x.GetValue<string>("Id") == "two");
        Assert.Equal(first, one.GetValue<string>("Payload"));
        Assert.Equal(second, two.GetValue<string>("Payload"));
        Assert.Equal(1L, one.GetValue<long>("Sequence"));
        Assert.Equal(2L, two.GetValue<long>("Sequence"));
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await sessions.GetOrCreateSession(phone);
        await sessions.UpdateSessionState(phone, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
        var session = await sessions.GetOrCreateSession(phone);
        var handler = new MenuCaptureHandler(db.Collection("whatsapp_sessions").Document(phone));
        var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null!, db);
        var now = DateTime.UtcNow;
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, "two", now, now.AddMinutes(1)));
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, "one", now, now.AddMinutes(1)))!;
        Assert.NotNull(lease);
        Assert.True(await flow.TryCompleteScopedTurnosMenu(account, phone, "one", lease.Token, lease.Generation, now, session.IncarnationId!, session.Revision));
        var updated = await sessions.GetOrCreateSession(phone);
        Assert.Equal(WhatsAppFlowStates.MENU_TURNOS, updated.CurrentState);
        Assert.Equal(session.Revision + 1, updated.Revision);
        Assert.Equal("Completed", (await one.Reference.GetSnapshotAsync()).GetValue<string>("State"));
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        Assert.Equal("one", conversation.GetValue<string>("Barrier"));
        Assert.Equal(2L, conversation.GetValue<long>("Head"));
        var outbox = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        Assert.Equal("Pending", outbox.GetValue<string>("State"));
        var expected = JsonNode.Parse("""
            {"messaging_product":"whatsapp","to":"541112345678","type":"interactive","interactive":{
              "type":"list","header":null,"body":{"text":"📅 *Gestión de Turnos*\n\n¿Qué deseas hacer?"},"footer":null,
              "action":{"buttons":null,"button":"📋 Ver opciones","sections":[{"title":"Opciones de turnos","rows":[
                {"id":"reservar_turno","title":"📅 Pedir turno","description":"Reservar un nuevo turno"},
                {"id":"mis_turnos","title":"📋 Mis turnos","description":"Consultar próximos turnos agendados"},
                {"id":"cancelar_turno","title":"❌ Cancelar turno","description":"Cancelar un turno pendiente"},
                {"id":"ofertas_turno","title":"⚡ Ofertas de adelanto","description":"Consultar turnos más tempranos"},
                {"id":"menu_principal","title":"🏠 Menú principal","description":"Volver al menú anterior"}
              ]}]}}}
            """);
        var json = outbox.GetValue<string>("InteractivePayloadJson");
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(json)), json);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, "two", now, now.AddMinutes(1)));
        Assert.Empty(handler.Sends);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Send(string sender, string payload, CancellationToken token)
        {
            try
            {
                Assert.Equal(phone, sender);
                Assert.Equal(json, payload);
                Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, account, "one", 0))!.State);
                Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, "two", now, now.AddMinutes(1)));
                entered.SetResult(true);
                return true;
            }
            catch (Exception ex) { entered.TrySetException(ex); throw; }
        }
        var dispatcher = new WhatsAppInteractiveOutboxDispatcher(db, account, Send, TimeSpan.FromMinutes(1));
        var dispatch = dispatcher.Dispatch(account, "one", 0);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatch);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, account, "one", 0))!.State);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, "two", now, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task UncertainDispatchSurvivesRestartAndIsolatesConversations()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-menu-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        const string account = "a", first = "5491112345678", other = "5491112345679";
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        foreach (var phone in new[] { first, other })
        {
            await sessions.GetOrCreateSession(phone);
            await sessions.UpdateSessionState(phone, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
        }
        var handler = new MenuCaptureHandler(db.Collection("whatsapp_sessions").Document(first));
        var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null!, db);
        var messages = new[] { ("one", first), ("two", first), ("other", other) };
        var payloads = messages.Select(x => new JsonObject { ["id"] = x.Item1, ["from"] = x.Item2,
            ["timestamp"] = "1", ["type"] = "text", ["text"] = new JsonObject { ["body"] = "turnos" } }.ToJsonString());
        using var batch = System.Text.Json.JsonDocument.Parse("{\"entry\":[{\"changes\":[{\"field\":\"messages\",\"value\":{\"messages\":[" + string.Join(",", payloads) + "]}}]}]}");
        var adapter = new WhatsAppInboxBatchAdapter(async (id, payload) =>
            (await WhatsAppWebhookInbox.RegisterScoped(db, account, id == "other" ? other : first, id, payload)).Result);
        Assert.True(await adapter.Register(batch.RootElement));
        var now = DateTime.UtcNow;
        var session = await sessions.GetOrCreateSession(first);
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, account, first, "one", now, now.AddMinutes(1)))!;
        Assert.NotNull(lease);
        Assert.True(await flow.TryCompleteScopedTurnosMenu(account, first, "one", lease.Token, lease.Generation, now, session.IncarnationId!, session.Revision));
        var sends = 0;
        string? stateAtSend = null;
        async Task<bool> Fail(string sender, string payload, CancellationToken token)
        {
            sends++;
            stateAtSend = (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, account, "one", 0))!.State;
            throw new InvalidOperationException("uncertain transport");
        }
        var dispatcher = new WhatsAppInteractiveOutboxDispatcher(db, account, Fail, TimeSpan.FromMinutes(1));
        Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await dispatcher.Dispatch(account, "one", 0));
        Assert.Equal("Unknown", stateAtSend);
        Assert.Equal(1, sends);
        Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, account, "one", 0))!.State);
        var later = now.AddMinutes(2);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, account, first, "two", later, later.AddMinutes(1)));
        var restarted = new WhatsAppInteractiveOutboxDispatcher(db, account, Fail, TimeSpan.FromMinutes(1));
        Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await restarted.Dispatch(account, "one", 0));
        Assert.Equal(1, sends);
        Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, account, "one", 0))!.State);

        var otherSession = await sessions.GetOrCreateSession(other);
        var otherLease = (await WhatsAppWebhookInbox.ClaimScoped(db, account, other, "other", now, now.AddMinutes(1)))!;
        Assert.NotNull(otherLease);
        Assert.True(await flow.TryCompleteScopedTurnosMenu(account, other, "other", otherLease.Token, otherLease.Generation, now, otherSession.IncarnationId!, otherSession.Revision));
        var otherSends = 0;
        string? sentTo = null;
        Task<bool> Accept(string sender, string payload, CancellationToken token) { otherSends++; sentTo = sender; return Task.FromResult(true); }
        var otherDispatcher = new WhatsAppInteractiveOutboxDispatcher(db, account, Accept, TimeSpan.FromMinutes(1));
        Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await otherDispatcher.Dispatch(account, "other", 0));
        Assert.Equal(1, otherSends);
        Assert.Equal(other, sentTo);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, account, "other", 0))!.State);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, account, first, "two", later, later.AddMinutes(1)));
        Assert.Empty(handler.Sends);
    }

    [LocalFirestoreFact]
    public async Task ScopedOfferRejectionConsumesClaimedButtonAtomically()
    {
        foreach (var scenario in new[] { "success", "mismatch", "revision", "owner", "overflow" })
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-offer-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678", eventId = "one", account = "a";
            var now = new DateTime(2030, 1, 8, 12, 1, 0, DateTimeKind.Utc);
            var start = now.AddMinutes(-1);
            var booking = new Firebase.Models.Turno { Id = "appointment", ClienteId = "owner", Estado = "Pendiente", Origen = "test", ClaveIdempotencia = "appointment", AceptaAdelanto = true, InicioUtc = start.AddDays(2), FinUtc = start.AddDays(2).AddMinutes(30), Vehiculos = [new() { VehiculoId = "vehicle", CantidadEmpleadosRequeridos = 1, Servicios = [new() { ServicioId = "service", TiempoEstimado = 30 }] }] };
            await db.Collection("clientes").Document("owner").SetAsync(new { Id = "owner", Estado = "Activo", Email = "owner@example.invalid" });
            await db.Collection("turnos").Document("appointment").SetAsync(booking);
            await db.Collection("empleados").Document("one").SetAsync(new { Estado = "Activo" });
            await db.Collection("configuracion").Document("system_config").SetAsync(new Firebase.Models.Configuracion { CapacidadMaximaConcurrente = 1, HorariosOperacion = new() { ["Miércoles"] = "00:00-23:59", ["Jueves"] = "00:00-23:59", ["Viernes"] = "00:00-23:59", ["Sábado"] = "00:00-23:59", ["Domingo"] = "00:00-23:59", ["Lunes"] = "00:00-23:59", ["Martes"] = "00:00-23:59" } });
            await new TurnoOfertaPersistence(db).Create(new("cascade", "offer", "appointment", start, start.AddMinutes(10), start.AddDays(2), start.AddDays(1)));
            if (scenario == "owner") await db.Collection("turnos").Document("appointment").UpdateAsync("ClienteId", "other");
            var sessionDoc = db.Collection("whatsapp_sessions").Document(phone);
            await sessionDoc.SetAsync(new { Id = phone, ClienteId = "owner", IncarnationId = "inc", Revision = 4L, CurrentState = "TURNO_OFERTA_RESPUESTA", SelectionId = "offer" });
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var handler = new MenuCaptureHandler(sessionDoc);
            var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null!, db);
            var message = new JsonObject { ["from"] = phone, ["id"] = eventId, ["timestamp"] = "1", ["type"] = "interactive",
                ["interactive"] = new JsonObject { ["type"] = "button_reply", ["button_reply"] = new JsonObject { ["id"] = scenario == "mismatch" ? "oferta_no_other" : "oferta_no_offer", ["title"] = "No" } } };
            await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, message.ToJsonString());
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, eventId, now, now.AddMinutes(1)))!;
            if (scenario == "overflow")
            {
                var claimed = Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents);
                var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
                await claimed.Reference.UpdateAsync("Sequence", long.MaxValue);
                await conversation.Reference.UpdateAsync(new Dictionary<string, object> { ["Sequence"] = long.MaxValue, ["Head"] = long.MaxValue });
            }
            var collections = new[] { "clientes", "turnos", "empleados", "configuracion", "turno_cascadas", "turno_ofertas", "turno_ofertas_pendientes", "turno_ofertas_terminales", "turno_aceptaciones", "turno_adelanto_anclas", "coordinacion", "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" };
            async Task<List<DocumentSnapshot>> Snapshots()
            {
                var result = new List<DocumentSnapshot>();
                foreach (var name in collections) result.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                return result.OrderBy(x => x.Reference.Path).ToList();
            }
            var before = await Snapshots();
            var method = typeof(WhatsAppFlowService).GetMethod("TryCompleteScopedOfferRejection", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            Task<bool> Consume() => (Task<bool>)method.Invoke(flow, new object[] { account, phone, eventId, lease.Token, lease.Generation, now, "inc", scenario == "revision" ? 5L : 4L })!;
            if (scenario == "owner") await Assert.ThrowsAsync<InvalidOperationException>(Consume);
            else if (scenario == "overflow") await Assert.ThrowsAsync<OverflowException>(Consume);
            else Assert.Equal(scenario == "success", await Consume());
            var after = await Snapshots();
            if (scenario != "success")
            {
                Assert.Equal(before.Select(x => x.Reference.Path), after.Select(x => x.Reference.Path));
                for (var i = 0; i < before.Count; i++) { Assert.Equal(before[i].UpdateTime, after[i].UpdateTime); Assert.Equal(before[i].ToDictionary(), after[i].ToDictionary()); }
            }
            else
            {
                Assert.Equal("Rechazada", (await db.Collection("turno_ofertas").Document("offer").GetSnapshotAsync()).GetValue<string>("Estado"));
                Assert.Equal("", (await db.Collection("turno_cascadas").Document("cascade").GetSnapshotAsync()).GetValue<string>("PendingId"));
                Assert.False((await db.Collection("turno_ofertas_pendientes").Document("appointment").GetSnapshotAsync()).Exists);
                Assert.Equal("Rechazada", Assert.Single((await db.Collection("turno_ofertas_terminales").GetSnapshotAsync()).Documents).GetValue<string>("Estado"));
                var session = await sessionDoc.GetSnapshotAsync();
                Assert.Equal(5L, session.GetValue<long>("Revision"));
                Assert.Equal("MENU_CLIENTE_AUTENTICADO", session.GetValue<string>("CurrentState"));
                Assert.False(session.ContainsField("SelectionId"));
                Assert.Equal("Completed", Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped").GetValue<string>("State"));
                var outbox = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_outbox");
                Assert.Equal("Pending", outbox.GetValue<string>("State"));
                var rejectPayload = outbox.GetValue<string>("InteractivePayloadJson");
                Assert.Contains("La oferta fue rechazada.", rejectPayload);
                Assert.Contains("list", rejectPayload);
            }
            Assert.Empty(handler.Sends);
        }
    }

    [LocalFirestoreFact]
    public async Task ScopedCancellationConsumesClaimedConfirmationAtomically()
    {
        foreach (var scenario in new[] { "success", "mismatch", "revision", "owner", "rollback" })
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-cancel-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678", eventId = "one", account = "a";
            var now = DateTime.UtcNow;
            var appointment = db.Collection("turnos").Document("selected");
            await appointment.SetAsync(new { Estado = "Pendiente", ClienteId = scenario == "owner" ? "other" : "owner", InicioUtc = now.AddDays(2), FinUtc = now.AddDays(2).AddMinutes(30) });
            await db.Collection("turnos").Document("other").SetAsync(new { Estado = "Pendiente", ClienteId = "owner", InicioUtc = now.AddDays(3), FinUtc = now.AddDays(3).AddMinutes(30) });
            await db.Collection("coordinacion").Document("turnos").SetAsync(new { Version = scenario == "rollback" ? long.MaxValue : 7L });
            await db.Collection("configuracion").Document("system_config").SetAsync(new { CancelacionAnticipadaHorasMinimas = 24, CancelacionAnticipadaDescuento = 10d, CancelacionAnticipadaValidezDias = 30 });
            var selected = await appointment.GetSnapshotAsync();
            var sessionDoc = db.Collection("whatsapp_sessions").Document(phone);
            await sessionDoc.SetAsync(new { Id = phone, ClienteId = "owner", CurrentState = "TURNO_CONFIRMAR", Revision = 4L, IncarnationId = "incarnation", SelectionId = "choice", CancellationAppointmentId = "selected", CancellationAppointmentVersion = selected.UpdateTime });
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var handler = new MenuCaptureHandler(sessionDoc);
            var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null!, db);
            var message = new JsonObject { ["from"] = phone, ["id"] = eventId, ["timestamp"] = "1", ["type"] = "interactive",
                ["interactive"] = new JsonObject { ["type"] = "button_reply", ["button_reply"] = new JsonObject { ["id"] = scenario == "mismatch" ? "confirmar_other" : "confirmar_choice", ["title"] = "Sí, cancelar" } } };
            await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, message.ToJsonString());
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, eventId, now, now.AddMinutes(1)))!;
            Assert.NotNull(lease);
            var collections = new[] { "turnos", "coordinacion", "configuracion", "turno_cascadas", "turno_cupones", "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" };
            async Task<List<DocumentSnapshot>> Snapshots()
            {
                var result = new List<DocumentSnapshot>();
                foreach (var name in collections) result.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                return result.OrderBy(x => x.Reference.Path).ToList();
            }
            var before = await Snapshots();
            var method = typeof(WhatsAppFlowService).GetMethod("TryCompleteScopedCancellation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            Task<bool> Consume() => (Task<bool>)method.Invoke(flow, new object[] { account, phone, eventId, lease.Token, lease.Generation, now, "incarnation", scenario == "revision" ? 5L : 4L })!;
            if (scenario == "owner") await Assert.ThrowsAsync<InvalidOperationException>(Consume);
            else if (scenario == "rollback") await Assert.ThrowsAsync<OverflowException>(Consume);
            else Assert.Equal(scenario == "success", await Consume());
            var after = await Snapshots();
            if (scenario != "success")
            {
                Assert.Equal(before.Select(x => x.Reference.Path), after.Select(x => x.Reference.Path));
                for (var i = 0; i < before.Count; i++) { Assert.Equal(before[i].UpdateTime, after[i].UpdateTime); Assert.Equal(before[i].ToDictionary(), after[i].ToDictionary()); }
            }
            else
            {
                Assert.Equal("Cancelado", (await appointment.GetSnapshotAsync()).GetValue<string>("Estado"));
                Assert.Equal("Pendiente", (await db.Collection("turnos").Document("other").GetSnapshotAsync()).GetValue<string>("Estado"));
                var updated = await sessionDoc.GetSnapshotAsync();
                Assert.Equal(5L, updated.GetValue<long>("Revision"));
                Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, updated.GetValue<string>("CurrentState"));
                Assert.False(updated.ContainsField("SelectionId"));
                Assert.False(updated.ContainsField("CancellationAppointmentId"));
                Assert.Equal(8L, (await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).GetValue<long>("Version"));
                Assert.Single((await db.Collection("turno_cascadas").GetSnapshotAsync()).Documents);
                Assert.Single((await db.Collection("turno_cupones").GetSnapshotAsync()).Documents);
                Assert.Equal("Completed", Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped").GetValue<string>("State"));
                var outbox = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_outbox");
                Assert.Equal("Pending", outbox.GetValue<string>("State"));
                var cancelPayload = outbox.GetValue<string>("InteractivePayloadJson");
                Assert.Contains("Tu turno fue cancelado.", cancelPayload);
                Assert.Contains("list", cancelPayload);
            }
            Assert.Empty(handler.Sends);
        }
    }

    [LocalFirestoreFact]
    public async Task ScopedTurnosConsumesOnlyMatchingStoredMessagesAtomically()
    {
        var cases = new[] { "turnos", " GESTIONAR_TURNOS ", " Gestionar Turnos ", "reply-button", "reply-list", "legacy-payload", "legacy-text", "unsupported", "state", "lease", "revision", "from", "id", "malformed", "button", "list", "empty-button", "empty-list", "empty-payload", "unknown-interactive" };
        foreach (var scenario in cases)
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-menu-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678", eventId = "one";
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var session = await sessions.GetOrCreateSession(phone);
            await sessions.UpdateSessionState(phone, scenario == "state" ? "INICIO" : WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
            session = await sessions.GetOrCreateSession(phone);
            var handler = new MenuCaptureHandler(db.Collection("whatsapp_sessions").Document(phone));
            var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null!, db);
            var message = new JsonObject { ["from"] = scenario == "from" ? "other" : phone, ["id"] = scenario == "id" ? "other" : eventId,
                ["timestamp"] = "1", ["type"] = "text", ["text"] = new JsonObject { ["body"] = scenario == "unsupported" ? "ayuda" : Array.IndexOf(cases, scenario) < 3 ? scenario : "turnos" } };
            if (scenario is "legacy-payload" or "legacy-text" or "button" or "empty-payload")
            {
                message["type"] = "button";
                message["button"] = new JsonObject { ["id"] = "id", ["title"] = "Turnos", ["text"] = " turnos ",
                    ["payload"] = scenario switch { "legacy-payload" => " GESTIONAR_TURNOS ", "button" => "ayuda", "empty-payload" => "", _ => null } };
            }
            if (scenario is "reply-button" or "reply-list" or "list" or "empty-button" or "empty-list" or "unknown-interactive")
            {
                var reply = scenario is "reply-button" or "empty-button" ? "button_reply" : "list_reply";
                var id = scenario switch { "reply-button" => " Turnos ", "reply-list" => " GESTIONAR TURNOS ", "list" => "ayuda", _ => "" };
                message["type"] = "interactive";
                message["interactive"] = new JsonObject { ["type"] = scenario == "unknown-interactive" ? "unsupported" : reply,
                    [reply] = new JsonObject { ["id"] = id, ["title"] = "Turnos" } };
            }
            var now = DateTime.UtcNow;
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, eventId, scenario == "malformed" ? "{" : message.ToJsonString());
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, eventId, now, now.AddMinutes(1)))!;
            var collections = new[] { "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" };
            async Task<List<DocumentSnapshot>> Snapshots()
            {
                var snapshots = new List<DocumentSnapshot>();
                foreach (var name in collections) snapshots.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                return snapshots.OrderBy(x => x.Reference.Path).ToList();
            }
            var before = await Snapshots();
            Task<bool> Consume() => flow.TryCompleteScopedTurnosMenu("a", phone, eventId, scenario == "lease" ? "wrong" : lease.Token,
                lease.Generation, now, session.IncarnationId!, session.Revision + (scenario == "revision" ? 1 : 0));
            if (scenario is "from" or "id" or "malformed") await Assert.ThrowsAsync<InvalidOperationException>(Consume);
            else Assert.Equal(Array.IndexOf(cases, scenario) < 7, await Consume());
            var after = await Snapshots();
            if (Array.IndexOf(cases, scenario) >= 7)
            {
                Assert.Equal(before.Select(x => x.Reference.Path), after.Select(x => x.Reference.Path));
                for (var i = 0; i < before.Count; i++) { Assert.Equal(before[i].UpdateTime, after[i].UpdateTime); Assert.Equal(before[i].ToDictionary(), after[i].ToDictionary()); }
            }
            else
            {
                var updated = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_sessions");
                Assert.Equal(WhatsAppFlowStates.MENU_TURNOS, updated.GetValue<string>("CurrentState"));
                Assert.Equal(session.Revision + 1, updated.GetValue<long>("Revision"));
                Assert.Equal("Completed", Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped").GetValue<string>("State"));
                var conversation = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_conversations");
                Assert.Equal(eventId, conversation.GetValue<string>("Barrier"));
                Assert.Equal(2L, conversation.GetValue<long>("Head"));
                var outbox = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_outbox");
                Assert.Equal("Pending", outbox.GetValue<string>("State"));
                var expected = JsonNode.Parse("""
                    {"messaging_product":"whatsapp","to":"541112345678","type":"interactive","interactive":{
                      "type":"list","header":null,"body":{"text":"📅 *Gestión de Turnos*\n\n¿Qué deseas hacer?"},"footer":null,
                      "action":{"buttons":null,"button":"📋 Ver opciones","sections":[{"title":"Opciones de turnos","rows":[
                        {"id":"reservar_turno","title":"📅 Pedir turno","description":"Reservar un nuevo turno"},
                        {"id":"mis_turnos","title":"📋 Mis turnos","description":"Consultar próximos turnos agendados"},
                        {"id":"cancelar_turno","title":"❌ Cancelar turno","description":"Cancelar un turno pendiente"},
                        {"id":"ofertas_turno","title":"⚡ Ofertas de adelanto","description":"Consultar turnos más tempranos"},
                        {"id":"menu_principal","title":"🏠 Menú principal","description":"Volver al menú anterior"}
                      ]}]}}}
                    """);
                Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(outbox.GetValue<string>("InteractivePayloadJson"))));
            }
            if (scenario == "unsupported")
            {
                var claimed = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped");
                Assert.Equal("Claimed", claimed.GetValue<string>("State"));
                await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "next", "{\"id\":\"next\",\"from\":\"5491112345678\",\"timestamp\":\"1\",\"type\":\"text\",\"text\":{\"body\":\"turnos\"}}");
                Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "next", now.AddMinutes(2), now.AddMinutes(3)));
                const string other = "5491112345679";
                await sessions.GetOrCreateSession(other);
                await sessions.UpdateSessionState(other, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
                var otherSession = await sessions.GetOrCreateSession(other);
                await WhatsAppWebhookInbox.RegisterScoped(db, "a", other, "other", "{\"id\":\"other\",\"from\":\"5491112345679\",\"timestamp\":\"1\",\"type\":\"text\",\"text\":{\"body\":\"turnos\"}}");
                var otherLease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", other, "other", now, now.AddMinutes(1)))!;
                Assert.NotNull(otherLease);
                Assert.True(await flow.TryCompleteScopedTurnosMenu("a", other, "other", otherLease.Token, otherLease.Generation, now, otherSession.IncarnationId!, otherSession.Revision));
                Assert.Equal(claimed.UpdateTime, (await claimed.Reference.GetSnapshotAsync()).UpdateTime);
            }
            Assert.Empty(handler.Sends);
        }
    }

    [LocalFirestoreFact]
    public async Task PreparedTurnosMenuComposesStateInboxAndOutboxAtomically()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-menu-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        const string phone = "5491112345678";
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var session = await sessions.GetOrCreateSession(phone); // No ClienteId is required by the state-update participant.
        var handler = new MenuCaptureHandler(db.Collection("whatsapp_sessions").Document(phone));
        var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null!, db);
        var now = DateTime.UtcNow;
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", now, now.AddMinutes(1)))!;
        var operation = flow.PrepareTurnosMenu(phone, session.IncarnationId!, session.Revision, "a", "one", lease.Token, lease.Generation, now);
        var collections = new[] { "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" };
        async Task<List<DocumentSnapshot>> Snapshots()
        {
            var result = new List<DocumentSnapshot>();
            foreach (var name in collections) result.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
            return result.OrderBy(x => x.Reference.Path).ToList();
        }
        async Task Unchanged(List<DocumentSnapshot> before)
        {
            var after = await Snapshots();
            Assert.Equal(before.Select(x => x.Reference.Path), after.Select(x => x.Reference.Path));
            for (var i = 0; i < before.Count; i++)
            {
                Assert.Equal(before[i].UpdateTime, after[i].UpdateTime);
                Assert.Equal(before[i].ToDictionary(), after[i].ToDictionary());
            }
        }
        var before = await Snapshots();
        var wrongLease = flow.PrepareTurnosMenu(phone, session.IncarnationId!, session.Revision, "a", "one", new string('0', 64), lease.Generation, now);
        var stale = flow.PrepareTurnosMenu(phone, session.IncarnationId!, session.Revision + 1, "a", "one", lease.Token, lease.Generation, now);
        foreach (var rejected in new[] { wrongLease, stale })
            await db.RunTransactionAsync(async tx => { Assert.Null(await rejected.Read(tx)); return true; });
        await Unchanged(before);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync<bool>(async tx =>
        {
            var plan = (await operation.Read(tx))!;
            Assert.NotNull(plan);
            plan.Stage(tx);
            throw new InvalidOperationException("rollback");
        }));
        await Unchanged(before);
        await db.RunTransactionAsync(async tx =>
        {
            var plan = (await operation.Read(tx))!;
            Assert.NotNull(plan);
            await db.RunTransactionAsync(inner => { Assert.ThrowsAny<Exception>(() => plan.Stage(inner)); return Task.FromResult(true); });
            plan.Stage(tx);
            Assert.ThrowsAny<Exception>(() => plan.Stage(tx));
            return true;
        });
        var after = await Snapshots();
        var updated = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_sessions");
        Assert.Equal(WhatsAppFlowStates.MENU_TURNOS, updated.GetValue<string>("CurrentState"));
        Assert.Equal(session.Revision + 1, updated.GetValue<long>("Revision"));
        Assert.Null(updated.GetValue<string>("ClienteId"));
        var conversation = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_conversations");
        Assert.Equal("one", conversation.GetValue<string>("Barrier"));
        Assert.Equal(2L, conversation.GetValue<long>("Head"));
        Assert.Equal("Completed", Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped" && x.GetValue<string>("Id") == "one").GetValue<string>("State"));
        var outbox = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_outbox");
        Assert.Equal("Pending", outbox.GetValue<string>("State"));
        var expected = JsonNode.Parse("""
            {"messaging_product":"whatsapp","to":"541112345678","type":"interactive","interactive":{
              "type":"list","header":null,"body":{"text":"📅 *Gestión de Turnos*\n\n¿Qué deseas hacer?"},"footer":null,
              "action":{"buttons":null,"button":"📋 Ver opciones","sections":[{"title":"Opciones de turnos","rows":[
                {"id":"reservar_turno","title":"📅 Pedir turno","description":"Reservar un nuevo turno"},
                {"id":"mis_turnos","title":"📋 Mis turnos","description":"Consultar próximos turnos agendados"},
                {"id":"cancelar_turno","title":"❌ Cancelar turno","description":"Cancelar un turno pendiente"},
                {"id":"ofertas_turno","title":"⚡ Ofertas de adelanto","description":"Consultar turnos más tempranos"},
                {"id":"menu_principal","title":"🏠 Menú principal","description":"Volver al menú anterior"}
              ]}]}}}
            """);
        var json = outbox.GetValue<string>("InteractivePayloadJson");
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(json)), json);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
        Assert.Empty(handler.Sends);
    }

    [LocalFirestoreFact]
    public async Task IncarnationCasWritesDeleteAndLegacyFailClosed()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var initial = await service.GetOrCreateSession(phone);
        Assert.True(await service.TryUpdateState(phone, initial.IncarnationId!, 0, "next"));
        Assert.True(await service.TrySaveTemporaryData(phone, initial.IncarnationId!, 1, "key", "value"));
        Assert.True(await service.TryAssociateClient(phone, initial.IncarnationId!, 2, "client"));
        var current = await service.GetOrCreateSession(phone);
        Assert.Equal(3, current.Revision);
        Assert.Equal("value", current.TemporaryData["key"]);
        Assert.Equal("client", current.ClienteId);
        Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, current.CurrentState);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryUpdateState(phone, initial.IncarnationId!, 0, "stale"));
        Assert.False(await service.TryDeleteSession(phone, initial.IncarnationId!, 0));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.True(await service.TryDeleteSession(phone, initial.IncarnationId!, 3));
        var replacement = await service.GetOrCreateSession(phone);
        Assert.NotEqual(initial.IncarnationId, replacement.IncarnationId);
        before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryUpdateState(phone, initial.IncarnationId!, 0, "stale"));
        Assert.False(await service.TrySaveTemporaryData(phone, initial.IncarnationId!, 0, "key", "stale"));
        Assert.False(await service.TryAssociateClient(phone, initial.IncarnationId!, 0, "stale"));
        Assert.False(await service.TryDeleteSession(phone, initial.IncarnationId!, 0));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        await doc.UpdateAsync("IncarnationId", FieldValue.Delete);
        before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryUpdateState(phone, replacement.IncarnationId!, 0, "stale"));
        Assert.False(await service.TrySaveTemporaryData(phone, replacement.IncarnationId!, 0, "key", "stale"));
        Assert.False(await service.TryAssociateClient(phone, replacement.IncarnationId!, 0, "stale"));
        Assert.False(await service.TryDeleteSession(phone, replacement.IncarnationId!, 0));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task TransitionRejectsRecreatedAndLegacySessionsWithoutWrites()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var initial = await service.GetOrCreateSession(phone);
        await service.ClearSession(phone);
        var replacement = await service.GetOrCreateSession(phone);
        Assert.NotEqual(initial.IncarnationId, replacement.IncarnationId);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryTransition(phone, initial.IncarnationId, 0, "INICIO", null, "done", null));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.True(await service.TryTransition(phone, replacement.IncarnationId, 0, "INICIO", null, "done", null));
        await doc.UpdateAsync("IncarnationId", FieldValue.Delete);
        before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryTransition(phone, replacement.IncarnationId, 1, "done", null, "next", null));
        Assert.False(await service.TryTransition(phone, null, 1, "done", null, "next", null));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task ConcurrentChoicesAndReplayAreGuardedWithoutWrites()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var incarnation = (await service.GetOrCreateSession(phone)).IncarnationId;
        Assert.True(await service.TryTransition(phone, incarnation, 0, WhatsAppFlowStates.INICIO, null, "confirm", "opaque-choice"));
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryTransition(phone, incarnation, 1, "confirm", "wrong-choice", "done", null));
        Assert.False(await service.TryTransition(phone, incarnation, 0, WhatsAppFlowStates.INICIO, null, "confirm", "opaque-choice"));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        var results = await Task.WhenAll(
            service.TryTransition(phone, incarnation, 1, "confirm", "opaque-choice", "accepted", null),
            service.TryTransition(phone, incarnation, 1, "confirm", "opaque-choice", "rejected", null));
        Assert.Single(results.Where(x => x));
        var after = await doc.GetSnapshotAsync();
        var session = after.ConvertTo<WhatsAppSession>();
        Assert.Equal(2, session.Revision);
        Assert.Contains(session.CurrentState, new[] { "accepted", "rejected" });
        Assert.Null(session.SelectionId);
        Assert.False(await service.TryTransition(phone, incarnation, 1, "confirm", "opaque-choice", "accepted", null));
        Assert.Equal(after.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task InvalidInputsDoNotWrite()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var incarnation = (await service.GetOrCreateSession(phone)).IncarnationId;
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var before = await doc.GetSnapshotAsync();
        foreach (var invalid in new[] { "", "123", "+5491112345678", "5491112345678/", "5491112345678 ", "１２３４５６７８９０" })
            await Assert.ThrowsAsync<ArgumentException>(() => service.TryTransition(invalid, incarnation, 0, "INICIO", null, "done", null));
        foreach (var invalid in new[] { "", "bad state", "bad\nstate", new string('x', 513) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => service.TryTransition(phone, incarnation, 0, invalid, null, "done", null));
            await Assert.ThrowsAsync<ArgumentException>(() => service.TryTransition(phone, incarnation, 0, "INICIO", null, invalid, null));
            await Assert.ThrowsAsync<ArgumentException>(() => service.TryTransition(phone, incarnation, 0, "INICIO", invalid, "done", null));
            await Assert.ThrowsAsync<ArgumentException>(() => service.TryTransition(phone, incarnation, 0, "INICIO", null, "done", invalid));
        }
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Single((await db.Collection("whatsapp_sessions").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task CorruptDocumentsFailClosedAndLegacyDocumentTransitions()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        const string incarnation = "test-incarnation";
        var original = new Dictionary<string, object> {
            ["IncarnationId"] = incarnation, ["Id"] = phone, ["CurrentState"] = "INICIO", ["TemporaryData"] = new Dictionary<string, string>(),
            ["CreatedAt"] = Timestamp.FromDateTime(DateTime.UtcNow), ["LastInteraction"] = Timestamp.FromDateTime(DateTime.UtcNow)
        };
        foreach (var (field, value) in new (string, object)[] {
            ("Id", "other"), ("Id", 1L), ("CurrentState", "bad state"), ("CurrentState", 1L),
            ("Revision", -1L), ("Revision", "0"), ("SelectionId", "bad selection"), ("SelectionId", 1L),
            ("TemporaryData", "bad"), ("CreatedAt", "bad"), ("LastInteraction", "bad"), ("ClienteId", 1L)
        })
        {
            var corrupt = new Dictionary<string, object>(original) { [field] = value };
            await doc.SetAsync(corrupt);
            var before = await doc.GetSnapshotAsync();
            Assert.False(await service.TryTransition(phone, incarnation, 0, "INICIO", null, "done", null));
            Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        }
        foreach (var field in new[] { "Id", "CurrentState", "TemporaryData", "CreatedAt", "LastInteraction" })
        {
            var corrupt = new Dictionary<string, object>(original); corrupt.Remove(field);
            await doc.SetAsync(corrupt);
            var before = await doc.GetSnapshotAsync();
            Assert.False(await service.TryTransition(phone, incarnation, 0, "INICIO", null, "done", null));
            Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        }
        await doc.SetAsync(original);
        Assert.True(await service.TryTransition(phone, incarnation, 0, "INICIO", null, "done", "opaque-choice"));
        var after = await doc.GetSnapshotAsync();
        Assert.Equal(1L, after.GetValue<long>("Revision"));
        Assert.Equal("opaque-choice", after.GetValue<string>("SelectionId"));
    }

    [LocalFirestoreFact]
    public async Task TemporaryDataWritesSerializeWithTransitionAndEachOther()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var incarnation = (await service.GetOrCreateSession(phone)).IncarnationId;
        var transition = service.TryTransition(phone, incarnation, 0, "INICIO", null, "confirm", "choice");
        var save = service.SaveTemporaryData(phone, "first.key", "one");
        await Task.WhenAll(transition, save);
        var session = await service.GetOrCreateSession(phone);
        Assert.Equal("one", session.TemporaryData["first.key"]);
        Assert.Equal(transition.Result ? 2 : 1, session.Revision);
        Assert.Equal(transition.Result ? "confirm" : "INICIO", session.CurrentState);
        Assert.Equal(transition.Result ? "choice" : null, session.SelectionId);
        Assert.False(await service.TryTransition(phone, incarnation, 0, "INICIO", null, "confirm", "choice"));
        await Task.WhenAll(service.SaveTemporaryData(phone, "second", "two"), service.SaveTemporaryData(phone, "third", "three"));
        session = await service.GetOrCreateSession(phone);
        Assert.Equal("one", session.TemporaryData["first.key"]);
        Assert.Equal("two", session.TemporaryData["second"]);
        Assert.Equal("three", session.TemporaryData["third"]);
        Assert.Equal(transition.Result ? 4 : 3, session.Revision);
    }

    [LocalFirestoreFact]
    public async Task TemporaryDataCreatesAndUpdatesLegacySessions()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        await service.SaveTemporaryData(phone, "key", "initial");
        var session = await service.GetOrCreateSession(phone);
        Assert.Equal("INICIO", session.CurrentState);
        Assert.Equal("initial", session.TemporaryData["key"]);
        Assert.Equal(1, session.Revision);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        await doc.UpdateAsync(new Dictionary<string, object> { ["Revision"] = FieldValue.Delete });
        await service.SaveTemporaryData(phone, "key", "updated");
        session = await service.GetOrCreateSession(phone);
        Assert.Equal("updated", session.TemporaryData["key"]);
        Assert.Equal(1, session.Revision);
    }

    [LocalFirestoreFact]
    public async Task MissingLookupDoesNotOverwriteConcurrentSave()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.AfterMissingSessionRead = async () => { reached.TrySetResult(); await resume.Task; };
        var lookup = service.GetOrCreateSession(phone);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await service.SaveTemporaryData(phone, "key", "value");
        }
        finally { resume.TrySetResult(); }
        var result = await lookup;
        Assert.Equal("value", result.TemporaryData["key"]);
        Assert.Equal(1, result.Revision);
        var persisted = await service.GetOrCreateSession(phone);
        Assert.Equal("value", persisted.TemporaryData["key"]);
        Assert.Equal(1, persisted.Revision);
    }

    [LocalFirestoreFact]
    public async Task SaveThenStaleTransitionDoesNotWrite()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var initial = await service.GetOrCreateSession(phone);
        Assert.Equal("INICIO", initial.CurrentState);
        Assert.Equal(0, initial.Revision);
        await service.SaveTemporaryData(phone, "key", "value");
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryTransition(phone, initial.IncarnationId, initial.Revision, initial.CurrentState, null, "confirm", "choice"));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        var current = await service.GetOrCreateSession(phone);
        Assert.Equal(1, current.Revision);
        Assert.Equal("value", current.TemporaryData["key"]);
        Assert.Equal("INICIO", current.CurrentState);
    }

    [LocalFirestoreFact]
    public async Task SaveRejectsCorruptRevisionWithoutWriting()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        await service.GetOrCreateSession(phone);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        foreach (var revision in new object[] { -1L, long.MaxValue, "invalid" })
        {
            await doc.UpdateAsync("Revision", revision);
            var before = await doc.GetSnapshotAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveTemporaryData(phone, "key", "value"));
            Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        }
    }

    [LocalFirestoreFact]
    public async Task LegacyWritersInvalidateStaleRevisionAndPreserveFields()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var incarnation = (await service.GetOrCreateSession(phone)).IncarnationId;
        await service.UpdateSessionState(phone, "INICIO");
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryTransition(phone, incarnation, 0, "INICIO", null, "done", null));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        await service.AssociateClienteToSession(phone, "client");
        var session = await service.GetOrCreateSession(phone);
        Assert.Equal(2, session.Revision);
        Assert.Equal("client", session.ClienteId);
        Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, session.CurrentState);
        before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryTransition(phone, incarnation, 1, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, null, "done", null));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task LegacyWritersAndTransitionHaveSerializableRevision()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        foreach (var associate in new[] { false, true })
        {
            var phone = associate ? "5491112345678" : "5491112345679";
            var incarnation = (await service.GetOrCreateSession(phone)).IncarnationId;
            var transition = service.TryTransition(phone, incarnation, 0, "INICIO", null, "chosen", "choice");
            var writer = associate ? service.AssociateClienteToSession(phone, "client") : service.UpdateSessionState(phone, "legacy");
            await Task.WhenAll(transition, writer);
            var session = await service.GetOrCreateSession(phone);
            Assert.Equal(transition.Result ? 2 : 1, session.Revision);
            Assert.Equal(associate ? WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO : "legacy", session.CurrentState);
            Assert.Equal(associate ? "client" : null, session.ClienteId);
            Assert.Equal(transition.Result ? "choice" : null, session.SelectionId);
        }
    }

    [LocalFirestoreFact]
    public async Task CleanupUsesStrictThirtyMinuteBoundary()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var now = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance) { CleanupUtcNow = () => now };
        var collection = db.Collection("whatsapp_sessions");
        var boundary = now.AddMinutes(-30);
        foreach (var (id, activity) in new[] { ("before", boundary.AddMilliseconds(1)), ("exact", boundary), ("after", boundary.AddMilliseconds(-1)) })
        {
            await collection.Document(id).SetAsync(new Dictionary<string, object> {
                ["Id"] = id, ["CurrentState"] = "INICIO", ["TemporaryData"] = new Dictionary<string, string>(),
                ["CreatedAt"] = Timestamp.FromDateTime(now.AddHours(-1)), ["LastInteraction"] = Timestamp.FromDateTime(activity)
            });
        }
        var before = await collection.Document("before").GetSnapshotAsync();
        var exact = await collection.Document("exact").GetSnapshotAsync();
        await service.CleanupInactiveSessions();
        var beforeAfter = await collection.Document("before").GetSnapshotAsync();
        var exactAfter = await collection.Document("exact").GetSnapshotAsync();
        Assert.True(beforeAfter.Exists);
        Assert.True(exactAfter.Exists);
        Assert.Equal(before.UpdateTime, beforeAfter.UpdateTime);
        Assert.Equal(exact.UpdateTime, exactAfter.UpdateTime);
        Assert.False((await collection.Document("after").GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task CleanupRechecksActivityAndMissingCandidatesAndDeletesExpired()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string active = "5491112345678", expired = "5491112345679", missing = "5491112345680", recent = "5491112345681";
        var collection = db.Collection("whatsapp_sessions");
        foreach (var phone in new[] { active, expired, missing, recent })
            await service.GetOrCreateSession(phone);
        foreach (var phone in new[] { active, expired, missing })
            await collection.Document(phone).UpdateAsync("LastInteraction", DateTime.UtcNow.AddMinutes(-31));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.AfterCleanupSnapshot = async () => { reached.TrySetResult(); await resume.Task; };
        var cleanup = service.CleanupInactiveSessions();
        DocumentSnapshot before;
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await service.SaveTemporaryData(active, "activity", "preserved");
            before = await collection.Document(active).GetSnapshotAsync();
            await service.ClearSession(missing);
        }
        finally { resume.TrySetResult(); }
        await cleanup;
        var after = await collection.Document(active).GetSnapshotAsync();
        Assert.True(after.Exists);
        Assert.Equal(before.UpdateTime, after.UpdateTime);
        Assert.Equal("preserved", after.ConvertTo<WhatsAppSession>().TemporaryData["activity"]);
        Assert.False((await collection.Document(expired).GetSnapshotAsync()).Exists);
        Assert.False((await collection.Document(missing).GetSnapshotAsync()).Exists);
        Assert.True((await collection.Document(recent).GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task CleanupDoesNotDeleteRecreatedExpiredLegacySession()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var legacy = new Dictionary<string, object> {
            ["Id"] = phone, ["CurrentState"] = "INICIO", ["TemporaryData"] = new Dictionary<string, string>(),
            ["CreatedAt"] = Timestamp.FromDateTime(DateTime.UtcNow.AddHours(-2)),
            ["LastInteraction"] = Timestamp.FromDateTime(DateTime.UtcNow.AddHours(-1))
        };
        await doc.SetAsync(legacy);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.AfterCleanupSnapshot = async () => { reached.TrySetResult(); await resume.Task; };
        var cleanup = service.CleanupInactiveSessions();
        DocumentSnapshot replacement;
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await service.ClearSession(phone);
            await doc.CreateAsync(legacy);
            replacement = await doc.GetSnapshotAsync();
        }
        finally { resume.TrySetResult(); }
        await cleanup;
        var after = await doc.GetSnapshotAsync();
        Assert.True(after.Exists);
        Assert.Equal(replacement.UpdateTime, after.UpdateTime);
        Assert.Equal("INICIO", after.ConvertTo<WhatsAppSession>().CurrentState);
    }

    [LocalFirestoreFact]
    public async Task CleanupSkipsMalformedCandidatesAndContinues()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var collection = db.Collection("whatsapp_sessions");
        var legacy = new Dictionary<string, object> {
            ["Id"] = "legacy", ["CurrentState"] = "INICIO", ["TemporaryData"] = new Dictionary<string, string>(),
            ["CreatedAt"] = Timestamp.FromDateTime(DateTime.UtcNow.AddHours(-2)),
            ["LastInteraction"] = Timestamp.FromDateTime(DateTime.UtcNow.AddHours(-1))
        };
        var badTime = new Dictionary<string, object>(legacy) { ["LastInteraction"] = "bad" };
        var missingState = new Dictionary<string, object>(legacy); missingState.Remove("CurrentState");
        await collection.Document("a").SetAsync(badTime);
        await collection.Document("b").SetAsync(missingState);
        await collection.Document("z").SetAsync(legacy);
        var a = await collection.Document("a").GetSnapshotAsync();
        var b = await collection.Document("b").GetSnapshotAsync();
        await service.CleanupInactiveSessions();
        Assert.Equal(a.UpdateTime, (await collection.Document("a").GetSnapshotAsync()).UpdateTime);
        Assert.Equal(b.UpdateTime, (await collection.Document("b").GetSnapshotAsync()).UpdateTime);
        Assert.False((await collection.Document("z").GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task StateAndAssociationMissingDocumentsFailWithoutCreating()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        await Assert.ThrowsAnyAsync<Exception>(() => service.UpdateSessionState(phone, "state"));
        Assert.False((await doc.GetSnapshotAsync()).Exists);
        await Assert.ThrowsAnyAsync<Exception>(() => service.AssociateClienteToSession(phone, "client"));
        Assert.False((await doc.GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task StateAndAssociationPreserveOtherSessionFields()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var incarnation = (await service.GetOrCreateSession(phone)).IncarnationId;
        await service.SaveTemporaryData(phone, "key", "value");
        Assert.True(await service.TryTransition(phone, incarnation, 1, "INICIO", null, "chosen", "selection"));
        var initial = await service.GetOrCreateSession(phone);
        await service.UpdateSessionState(phone, "next");
        var state = await service.GetOrCreateSession(phone);
        Assert.Equal(initial.Id, state.Id);
        Assert.Equal(initial.CreatedAt, state.CreatedAt);
        Assert.Equal(initial.SelectionId, state.SelectionId);
        Assert.Equal("value", state.TemporaryData["key"]);
        Assert.Equal(initial.ClienteId, state.ClienteId);
        Assert.Equal("next", state.CurrentState);
        Assert.Equal(initial.Revision + 1, state.Revision);
        await service.AssociateClienteToSession(phone, "client");
        var associated = await service.GetOrCreateSession(phone);
        Assert.Equal(initial.Id, associated.Id);
        Assert.Equal(initial.CreatedAt, associated.CreatedAt);
        Assert.Equal(initial.SelectionId, associated.SelectionId);
        Assert.Equal("value", associated.TemporaryData["key"]);
        Assert.Equal("client", associated.ClienteId);
        Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, associated.CurrentState);
        Assert.Equal(state.Revision + 1, associated.Revision);
    }

    [LocalFirestoreFact]
    public async Task ConcurrentStateAndAssociationSerialize()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        await service.GetOrCreateSession(phone);
        await service.SaveTemporaryData(phone, "key", "value");
        var initial = await service.GetOrCreateSession(phone);
        await Task.WhenAll(service.UpdateSessionState(phone, "next"), service.AssociateClienteToSession(phone, "client"));
        var result = await service.GetOrCreateSession(phone);
        Assert.Equal(initial.Revision + 2, result.Revision);
        Assert.Equal("client", result.ClienteId);
        Assert.Contains(result.CurrentState, new[] { "next", WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO });
        Assert.Equal(initial.Id, result.Id);
        Assert.Equal(initial.CreatedAt, result.CreatedAt);
        Assert.Equal(initial.SelectionId, result.SelectionId);
        Assert.Equal("value", result.TemporaryData["key"]);
    }

    [LocalFirestoreFact]
    public async Task StateUpdateExposesOriginalStateWithoutWritingAndPreservesFieldsOnStage()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        await doc.SetAsync(new WhatsAppSession { Id = phone, CurrentState = "original", IncarnationId = "incarnation", Revision = 4,
            ClienteId = "client", TemporaryData = new() { ["key"] = "value" }, CreatedAt = DateTime.UtcNow, LastInteraction = DateTime.UtcNow });
        var before = await doc.GetSnapshotAsync();
        await db.RunTransactionAsync(async tx => {
            var plan = await service.ReadStateUpdate(tx, phone, "incarnation", 4, "next");
            Assert.NotNull(plan);
            Assert.Equal("original", plan.OriginalState);
        });
        var afterRead = await doc.GetSnapshotAsync();
        Assert.Equal(before.UpdateTime, afterRead.UpdateTime);
        Assert.Equal(before.ToDictionary(), afterRead.ToDictionary());
        await db.RunTransactionAsync(async tx => {
            var plan = await service.ReadStateUpdate(tx, phone, "incarnation", 4, "next");
            Assert.NotNull(plan);
            Assert.Equal("original", plan.OriginalState);
            service.StageStateUpdate(tx, plan);
        });
        var result = (await doc.GetSnapshotAsync()).ToDictionary();
        var expected = before.ToDictionary();
        Assert.Equal("next", result["CurrentState"]);
        Assert.Equal(5L, result["Revision"]);
        foreach (var key in new[] { "CurrentState", "Revision", "LastInteraction" }) { expected.Remove(key); result.Remove(key); }
        Assert.Equal(expected, result);
    }

    [Fact]
    public void StateUpdateExposesOnlyImmutableOriginalState()
    {
        var properties = typeof(WhatsAppSessionService.StateUpdate).GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        var property = Assert.Single(properties);
        Assert.Equal("OriginalState", property.Name);
        Assert.Equal(typeof(string), property.PropertyType);
        Assert.Null(property.SetMethod);
    }

    [LocalFirestoreFact]
    public async Task StateUpdateParticipatesAndRejectsStaleAndReusedPreparations()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var initial = await service.GetOrCreateSession(phone);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var other = db.Collection("synthetic").Document("counter");
        await other.SetAsync(new Dictionary<string, object> { ["value"] = 0 });
        var before = await doc.GetSnapshotAsync();
        var counterBefore = await other.GetSnapshotAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadStateUpdate(tx, phone, initial.IncarnationId!, 0, "next");
            Assert.NotNull(prepared);
            service.StageStateUpdate(tx, prepared);
            tx.Update(other, "value", 1);
            throw new InvalidOperationException("rollback");
        }));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(counterBefore.UpdateTime, (await other.GetSnapshotAsync()).UpdateTime);
        var foreign = await db.RunTransactionAsync(tx => service.ReadStateUpdate(tx, phone, initial.IncarnationId!, 0, "next"));
        Assert.NotNull(foreign);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(tx => {
            tx.Update(other, "value", 1);
            service.StageStateUpdate(tx, foreign);
            return Task.CompletedTask;
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadStateUpdate(tx, phone, initial.IncarnationId!, 0, "next");
            Assert.NotNull(prepared);
            service.StageStateUpdate(tx, prepared);
            service.StageStateUpdate(tx, prepared);
        }));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(counterBefore.UpdateTime, (await other.GetSnapshotAsync()).UpdateTime);
        await db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadStateUpdate(tx, phone, initial.IncarnationId!, 0, "next");
            Assert.NotNull(prepared);
            service.StageStateUpdate(tx, prepared);
            tx.Update(other, "value", 1);
        });
        Assert.Equal("next", (await service.GetOrCreateSession(phone)).CurrentState);
        Assert.Equal(1L, (await other.GetSnapshotAsync()).GetValue<long>("value"));
        before = await doc.GetSnapshotAsync();
        counterBefore = await other.GetSnapshotAsync();
        await db.RunTransactionAsync(async tx => {
            Assert.Null(await service.ReadStateUpdate(tx, phone, initial.IncarnationId!, 0, "stale"));
            Assert.Null(await service.ReadStateUpdate(tx, phone, "wrong", 1, "stale"));
        });
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(counterBefore.UpdateTime, (await other.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task PreparedStateUpdateMatchesWrapperFields()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678", second = "5491112345679";
        var initial = await service.GetOrCreateSession(phone);
        await service.SaveTemporaryData(phone, "key", "value");
        var source = db.Collection("whatsapp_sessions").Document(phone);
        var copy = db.Collection("whatsapp_sessions").Document(second);
        var fields = (await source.GetSnapshotAsync()).ToDictionary();
        fields["Id"] = second;
        fields["ClienteId"] = "client";
        fields["SelectionId"] = "selection";
        await source.UpdateAsync(new Dictionary<string, object> { ["ClienteId"] = "client", ["SelectionId"] = "selection" });
        await copy.SetAsync(fields);
        var start = DateTime.UtcNow;
        Assert.True(await service.TryUpdateState(phone, initial.IncarnationId!, 1, "next state"));
        await db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadStateUpdate(tx, second, initial.IncarnationId!, 1, "next state");
            Assert.NotNull(prepared);
            service.StageStateUpdate(tx, prepared);
        });
        var end = DateTime.UtcNow;
        var wrapped = (await source.GetSnapshotAsync()).ToDictionary();
        var staged = (await copy.GetSnapshotAsync()).ToDictionary();
        Assert.InRange(((Timestamp)wrapped["LastInteraction"]).ToDateTime(), start, end);
        Assert.InRange(((Timestamp)staged["LastInteraction"]).ToDateTime(), start, end);
        wrapped.Remove("LastInteraction"); staged.Remove("LastInteraction");
        wrapped.Remove("Id"); staged.Remove("Id");
        Assert.Equal(wrapped.Keys.OrderBy(x => x), staged.Keys.OrderBy(x => x));
        foreach (var key in wrapped.Keys.Where(x => x != "TemporaryData")) Assert.Equal(wrapped[key], staged[key]);
        Assert.Equal(((Dictionary<string, object>)wrapped["TemporaryData"])["key"], ((Dictionary<string, object>)staged["TemporaryData"])["key"]);
        Assert.Equal(2L, wrapped["Revision"]);
        Assert.Equal("next state", wrapped["CurrentState"]);
    }

    [Fact]
    public void ClientAssociationCannotBeConstructedByCallers()
    {
        Assert.Empty(typeof(WhatsAppSessionService.ClientAssociation).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).Where(c => !c.IsPrivate));
    }

    [LocalFirestoreFact]
    public async Task ClientAssociationComposesAndEnforcesOwnership()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var initial = await service.GetOrCreateSession(phone);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var other = db.Collection("synthetic").Document("association");
        await other.SetAsync(new Dictionary<string, object> { ["value"] = 0 });
        var before = await doc.GetSnapshotAsync();
        var otherBefore = await other.GetSnapshotAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var p = await service.ReadClientAssociation(tx, phone, initial.IncarnationId!, initial.Revision, "client");
            Assert.NotNull(p); service.StageClientAssociation(tx, p); tx.Update(other, "value", 1);
            throw new InvalidOperationException("abort");
        }));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(otherBefore.UpdateTime, (await other.GetSnapshotAsync()).UpdateTime);
        var foreign = await db.RunTransactionAsync(tx => service.ReadClientAssociation(tx, phone, initial.IncarnationId!, initial.Revision, "client"));
        Assert.NotNull(foreign);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(tx => { service.StageClientAssociation(tx, foreign); return Task.CompletedTask; }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var p = await service.ReadClientAssociation(tx, phone, initial.IncarnationId!, initial.Revision, "client");
            Assert.NotNull(p); service.StageClientAssociation(tx, p); service.StageClientAssociation(tx, p);
        }));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(otherBefore.UpdateTime, (await other.GetSnapshotAsync()).UpdateTime);
        await db.RunTransactionAsync(async tx => {
            Assert.Null(await service.ReadClientAssociation(tx, phone, "wrong", initial.Revision, "client"));
            Assert.Null(await service.ReadClientAssociation(tx, phone, initial.IncarnationId!, initial.Revision + 1, "client"));
            Assert.Null(await service.ReadClientAssociation(tx, phone, " ", initial.Revision, "client"));
            Assert.Null(await service.ReadClientAssociation(tx, phone, initial.IncarnationId!, -1, "client"));
            Assert.Null(await service.ReadClientAssociation(tx, phone, initial.IncarnationId!, long.MaxValue, "client"));
        });
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(otherBefore.UpdateTime, (await other.GetSnapshotAsync()).UpdateTime);
        var start = DateTime.UtcNow;
        await db.RunTransactionAsync(async tx => {
            var p = await service.ReadClientAssociation(tx, phone, initial.IncarnationId!, initial.Revision, "client");
            Assert.NotNull(p); service.StageClientAssociation(tx, p); tx.Update(other, "value", 1);
        });
        var result = await service.GetOrCreateSession(phone);
        Assert.Equal("client", result.ClienteId);
        Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, result.CurrentState);
        Assert.Equal(initial.Revision + 1, result.Revision);
        Assert.InRange(result.LastInteraction, start, DateTime.UtcNow);
        Assert.Equal(1L, (await other.GetSnapshotAsync()).GetValue<long>("value"));
    }

    [Fact]
    public void BookingTransitionCannotBeConstructedByCallers()
    {
        Assert.Empty(typeof(WhatsAppSessionService.BookingTransition).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).Where(c => !c.IsPrivate));
    }

    [LocalFirestoreFact]
    public async Task BookingTransitionComposesWithCallerTransaction()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        await service.GetOrCreateSession(phone);
        await service.AssociateClienteToSession(phone, "client");
        var expected = await service.GetOrCreateSession(phone);
        var other = db.Collection("synthetic").Document("second");
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadBookingTransition(tx, phone, expected, "choose", "cap", "draft", 10, new() { ["key"] = "value" });
            Assert.NotNull(prepared);
            service.StageBookingTransition(tx, prepared);
            tx.Set(other, new Dictionary<string, object> { ["value"] = 1 });
            throw new InvalidOperationException("rollback");
        }));
        Assert.False((await other.GetSnapshotAsync()).Exists);
        Assert.Equal(expected.Revision, (await service.GetOrCreateSession(phone)).Revision);
        await db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadBookingTransition(tx, phone, expected, "choose", "cap", "draft", 10, new() { ["key"] = "value" });
            Assert.NotNull(prepared);
            service.StageBookingTransition(tx, prepared);
            tx.Set(other, new Dictionary<string, object> { ["value"] = 1 });
        });
        var result = await service.GetOrCreateSession(phone);
        Assert.Equal(expected.Revision + 1, result.Revision);
        Assert.Equal("choose", result.CurrentState);
        Assert.Equal("cap", result.SelectionId);
        Assert.Equal("draft", result.BookingRequest);
        Assert.Equal(10, result.BookingTolerance);
        Assert.Equal("value", result.BookingChoices!["key"]);
        Assert.True((await other.GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task BookingWrapperRejectsInvalidArgumentsWithoutChangingSession()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        await service.GetOrCreateSession(phone);
        await service.AssociateClienteToSession(phone, "client");
        var expected = await service.GetOrCreateSession(phone);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var before = await doc.GetSnapshotAsync();
        Assert.False(await service.TryBookingTransition(phone, expected, "choose", "cap", "draft", -1, null));
        Assert.False(await service.TryBookingTransition(phone, expected, "choose", "cap", "draft", 525601, null));
        Assert.False(await service.TryBookingTransition(phone, expected, "", "cap", "draft", 10, null));
        Assert.False(await service.TryBookingTransition(phone, expected, "choose", "cap", "draft", 10, new() { ["key"] = "" }));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task BookingPreparedInAnotherTransactionCannotWrite()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        await service.GetOrCreateSession(phone);
        await service.AssociateClienteToSession(phone, "client");
        var expected = await service.GetOrCreateSession(phone);
        var session = db.Collection("whatsapp_sessions").Document(phone);
        var other = db.Collection("synthetic").Document("cross-transaction");
        await other.SetAsync(new Dictionary<string, object> { ["value"] = 1 });
        var before = await session.GetSnapshotAsync();
        var otherBefore = await other.GetSnapshotAsync();
        var prepared = await db.RunTransactionAsync(tx => service.ReadBookingTransition(tx, phone, expected, "choose", "cap", "draft", 10, null));
        Assert.NotNull(prepared);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(tx => {
            tx.Update(other, "value", 2);
            service.StageBookingTransition(tx, prepared);
            return Task.CompletedTask;
        }));
        Assert.Equal(before.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(otherBefore.UpdateTime, (await other.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task BookingPreparedSnapshotsChoicesAndPreservesUnrelatedFields()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        await service.GetOrCreateSession(phone);
        await service.AssociateClienteToSession(phone, "client");
        await service.SaveTemporaryData(phone, "key", "value");
        var expected = await service.GetOrCreateSession(phone);
        var choices = new Dictionary<string, string> { ["key"] = "original" };
        var before = DateTime.UtcNow;
        await db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadBookingTransition(tx, phone, expected, "choose", "cap", "draft", 10, choices);
            Assert.NotNull(prepared);
            choices["key"] = "mutated";
            service.StageBookingTransition(tx, prepared);
        });
        var after = DateTime.UtcNow;
        var result = await service.GetOrCreateSession(phone);
        Assert.Equal("original", result.BookingChoices!["key"]);
        Assert.InRange(result.LastInteraction, before, after);
        Assert.Equal(expected.Id, result.Id);
        Assert.Equal(expected.IncarnationId, result.IncarnationId);
        Assert.Equal(expected.ClienteId, result.ClienteId);
        Assert.Equal(expected.CreatedAt, result.CreatedAt);
        Assert.Equal("value", result.TemporaryData["key"]);
        Assert.Equal(expected.Revision + 1, result.Revision);
    }

    [LocalFirestoreFact]
    public async Task TransitionGuardsAndTransactionOwnershipPreserveStoredFields()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var initial = await service.GetOrCreateSession(phone);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var before = await doc.GetSnapshotAsync();
        foreach (var guard in new[] { "id", "incarnation", "revision", "state", "selection", "client" })
        {
            if (guard == "id") await doc.UpdateAsync("Id", "other");
            if (guard == "client") await doc.UpdateAsync("ClienteId", 42);
            var snapshot = await doc.GetSnapshotAsync();
            var result = await service.TryTransition(phone, guard == "incarnation" ? "wrong" : initial.IncarnationId,
                guard == "revision" ? 1 : initial.Revision, guard == "state" ? "wrong" : initial.CurrentState,
                guard == "selection" ? "wrong" : null, "done", "choice");
            Assert.False(result);
            Assert.Equal(snapshot.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
            if (guard == "id" || guard == "client") await doc.SetAsync(before.ToDictionary());
        }
        var prepared = await db.RunTransactionAsync(tx => service.ReadTransition(tx, phone, initial.IncarnationId, initial.Revision, initial.CurrentState, null, "done", "choice"));
        Assert.NotNull(prepared);
        before = await doc.GetSnapshotAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(tx => { service.StageTransition(tx, prepared); return Task.CompletedTask; }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var p = await service.ReadTransition(tx, phone, initial.IncarnationId, initial.Revision, initial.CurrentState, null, "done", "choice");
            Assert.NotNull(p); service.StageTransition(tx, p); service.StageTransition(tx, p);
        }));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task TransitionWrapperMatchesPreparedAndConcurrentCasCommitsOnce()
    {
        var project = "demo-session-" + Guid.NewGuid().ToString("N")[..16];
        var db = new FirestoreDbBuilder { ProjectId = project, EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var db2 = new FirestoreDbBuilder { ProjectId = project, EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var otherService = new WhatsAppSessionService(db2, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678", second = "5491112345679";
        var initial = await service.GetOrCreateSession(phone);
        var doc = db.Collection("whatsapp_sessions").Document(phone);
        var copy = db.Collection("whatsapp_sessions").Document(second);
        var fields = (await doc.GetSnapshotAsync()).ToDictionary(); fields["Id"] = second; await copy.SetAsync(fields);
        var start = DateTime.UtcNow;
        Assert.True(await service.TryTransition(phone, initial.IncarnationId, initial.Revision, initial.CurrentState, null, "done", "choice"));
        await db.RunTransactionAsync(async tx => { var p = await service.ReadTransition(tx, second, initial.IncarnationId, initial.Revision, initial.CurrentState, null, "done", "choice"); Assert.NotNull(p); service.StageTransition(tx, p); });
        var end = DateTime.UtcNow;
        var a = (await doc.GetSnapshotAsync()).ToDictionary(); var b = (await copy.GetSnapshotAsync()).ToDictionary();
        Assert.InRange(((Timestamp)a["LastInteraction"]).ToDateTime(), start, end); Assert.InRange(((Timestamp)b["LastInteraction"]).ToDateTime(), start, end);
        a.Remove("LastInteraction"); b.Remove("LastInteraction"); a.Remove("Id"); b.Remove("Id");
        Assert.Equal(a.Keys.OrderBy(x => x), b.Keys.OrderBy(x => x));
        foreach (var key in a.Keys.Where(x => x != "TemporaryData")) Assert.Equal(a[key], b[key]);
        Assert.Equal((Dictionary<string, object>)a["TemporaryData"], (Dictionary<string, object>)b["TemporaryData"]);
        var effect = db.Collection("synthetic").Document("cas"); await effect.SetAsync(new Dictionary<string, object> { ["value"] = 0 });
        async Task<bool> Race(FirestoreDb client, WhatsAppSessionService svc) => await client.RunTransactionAsync(async tx => {
            var p = await svc.ReadTransition(tx, phone, initial.IncarnationId, initial.Revision + 1, "done", "choice", "final", null);
            if (p == null) return false;
            svc.StageTransition(tx, p); tx.Update(client.Collection("synthetic").Document("cas"), "value", FieldValue.Increment(1)); return true;
        });
        var results = await Task.WhenAll(Race(db, service), Race(db2, otherService));
        Assert.Single(results.Where(x => x)); Assert.Single(results.Where(x => !x));
        Assert.Equal(1L, (await effect.GetSnapshotAsync()).GetValue<long>("value"));
    }

    [Fact]
    public void TransitionCannotBeConstructedByCallers()
    {
        Assert.Empty(typeof(WhatsAppSessionService.Transition).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).Where(c => !c.IsPrivate));
    }

    [LocalFirestoreFact]
    public async Task PreparedTransitionComposesAndRollsBack()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        const string phone = "5491112345678";
        var expected = await service.GetOrCreateSession(phone);
        var other = db.Collection("synthetic").Document("transition");
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadTransition(tx, phone, expected.IncarnationId, expected.Revision, expected.CurrentState, null, "done", "choice");
            Assert.NotNull(prepared);
            service.StageTransition(tx, prepared);
            tx.Set(other, new Dictionary<string, object> { ["value"] = 1 });
            throw new InvalidOperationException("rollback");
        }));
        Assert.False((await other.GetSnapshotAsync()).Exists);
        Assert.Equal(expected.Revision, (await service.GetOrCreateSession(phone)).Revision);
        await db.RunTransactionAsync(async tx => {
            var prepared = await service.ReadTransition(tx, phone, expected.IncarnationId, expected.Revision, expected.CurrentState, null, "done", "choice");
            Assert.NotNull(prepared);
            service.StageTransition(tx, prepared);
            tx.Set(other, new Dictionary<string, object> { ["value"] = 1 });
        });
        Assert.True((await other.GetSnapshotAsync()).Exists);
        var result = await service.GetOrCreateSession(phone);
        Assert.Equal("done", result.CurrentState);
        Assert.Equal("choice", result.SelectionId);
        Assert.Equal(expected.Revision + 1, result.Revision);
    }

    [LocalFirestoreFact]
    public async Task ExistingStateWriterStillWorks()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await service.GetOrCreateSession("123");
        await service.UpdateSessionState("123", "legacy");
        Assert.Equal("legacy", (await service.GetOrCreateSession("123")).CurrentState);
    }
}
