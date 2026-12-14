using System.Net;
using System.Text.Json;
using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Firebase.Tests.Integration;

public class TurnoOfertaRespuestaWhatsAppFlowTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Messages { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Messages.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [LocalFirestoreFact]
    public async Task ResponsesAndStaleSessionAreTransactional()
    {
        foreach (var answer in new[] { "SI", "NO", "stale" }) await CheckResponse(answer);
    }

    [LocalFirestoreFact]
    public Task StaleAcceptButtonDoesNotWrite() => CheckResponse("oferta_si_offer", staleButton: true);

    [LocalFirestoreFact]
    public Task StaleRejectButtonDoesNotWrite() => CheckResponse("oferta_no_offer", staleButton: true);

    [LocalFirestoreFact]
    public async Task DirectButtonsPreserveSuccessfulResponses()
    {
        await CheckResponse("oferta_si_offer");
        await CheckResponse("oferta_no_offer");
    }

    private async Task CheckResponse(string answer, bool staleButton = false)
    {
            var db = new FirestoreDbBuilder { ProjectId = "demo-wa-flow-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            const string phone = "5491112345678";
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            await sessions.GetOrCreateSession(phone);
            await sessions.AssociateClienteToSession(phone, "owner");
            var now = DateTime.UtcNow;
            now = now.AddTicks(-(now.Ticks % 10));
            var original = now.AddDays(2);
            var proposed = new DateTime(now.Year, now.Month, now.Day, 15, 0, 0, DateTimeKind.Utc).AddDays(1);
            await db.Collection("clientes").Document("owner").SetAsync(new { Id = "owner", Estado = "Activo", Email = "owner@example.invalid" });
            await db.Collection("turnos").Document("appointment").SetAsync(new Turno { Id = "appointment", ClienteId = "owner", Estado = "Pendiente", Origen = "test", ClaveIdempotencia = "appointment", AceptaAdelanto = true, InicioUtc = original, FinUtc = original.AddMinutes(30), Vehiculos = [new() { VehiculoId = "vehicle", CantidadEmpleadosRequeridos = 1, Servicios = [new() { ServicioId = "service", TiempoEstimado = 30 }] }] });
            await db.Collection("empleados").Document("one").SetAsync(new { Estado = "Activo" });
            await db.Collection("configuracion").Document("system_config").SetAsync(new Configuracion { CapacidadMaximaConcurrente = 1, HorariosOperacion = new() { ["Miércoles"] = "00:00-23:59", ["Jueves"] = "00:00-23:59", ["Viernes"] = "00:00-23:59", ["Sábado"] = "00:00-23:59", ["Domingo"] = "00:00-23:59", ["Lunes"] = "00:00-23:59", ["Martes"] = "00:00-23:59" } });
            await new TurnoOfertaPersistence(db).Create(new("cascade", "offer", "appointment", now, now.AddMinutes(10), original, proposed));
            var handler = new Handler();
            var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
            var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);
            await flow.ProcessMessage(phone, "ofertas_turno");
            using var list = JsonDocument.Parse(handler.Messages.Last());
            var choice = list.RootElement.GetProperty("interactive").GetProperty("action").GetProperty("sections")[0].GetProperty("rows")[0].GetProperty("id").GetString()!;
            await flow.ProcessMessage(phone, choice);
            if (staleButton)
            {
                var collections = new[] { "whatsapp_sessions", "turnos", "turno_ofertas", "turno_cascadas", "turno_ofertas_pendientes", "turno_aceptaciones", "turno_ofertas_terminales", "coordinacion", "clientes", "configuracion", "turno_adelanto_anclas", "empleados" };
                QuerySnapshot[]? beforeMutation = null;
                flow.AfterOfferSessionRead = async () =>
                {
                    await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync("Revision", FieldValue.Increment(1));
                    beforeMutation = await Task.WhenAll(collections.Select(c => db.Collection(c).GetSnapshotAsync()));
                };
                var count = handler.Messages.Count;
                await flow.ProcessMessage(phone, answer);
                Assert.NotNull(beforeMutation);
                var afterMutation = await Task.WhenAll(collections.Select(c => db.Collection(c).GetSnapshotAsync()));
                for (var i = 0; i < collections.Length; i++)
                {
                    var beforeDocs = beforeMutation[i].Documents.OrderBy(d => d.Id).ToArray();
                    var afterDocs = afterMutation[i].Documents.OrderBy(d => d.Id).ToArray();
                    Assert.Equal(beforeDocs.Select(d => d.Id), afterDocs.Select(d => d.Id));
                    Assert.Equal(beforeDocs.Select(d => d.UpdateTime), afterDocs.Select(d => d.UpdateTime));
                    Assert.Equal(beforeDocs.Select(d => JsonSerializer.Serialize(d.ToDictionary())), afterDocs.Select(d => JsonSerializer.Serialize(d.ToDictionary())));
                }
                using var response = JsonDocument.Parse(Assert.Single(handler.Messages.Skip(count)));
                Assert.Equal("⚠️ La sesión cambió. Intenta nuevamente.", response.RootElement.GetProperty("text").GetProperty("body").GetString());
                Assert.False(response.RootElement.TryGetProperty("interactive", out _));
                return;
            }
            var refs = new[] { db.Collection("turnos").Document("appointment"), db.Collection("turno_ofertas").Document("offer"), db.Collection("turno_cascadas").Document("cascade"), db.Collection("turno_ofertas_pendientes").Document("appointment"), db.Collection("coordinacion").Document("turnos"), db.Collection("coordinacion").Document("empleados") };
            if (answer == "stale") flow.AfterOfferSessionRead = async () => await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync("Revision", FieldValue.Increment(1));
            var before = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
            var sessionBefore = await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync();
            var messageCount = handler.Messages.Count;
            await flow.ProcessMessage(phone, answer == "stale" ? "SI" : answer);
            var after = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
            var sessionAfter = await sessionBefore.Reference.GetSnapshotAsync();
            var messages = handler.Messages.Skip(messageCount).Select(message => JsonDocument.Parse(message)).ToArray();
            if (answer == "stale")
            {
                for (var i = 0; i < refs.Length; i++) Assert.Equal(before[i].UpdateTime, after[i].UpdateTime);
                Assert.False((await db.Collection("turno_aceptaciones").Document("offer").GetSnapshotAsync()).Exists);
                Assert.Equal("TURNO_OFERTA_RESPUESTA", sessionAfter.GetValue<string>("CurrentState"));
                Assert.Equal(sessionBefore.GetValue<long>("Revision") + 1, sessionAfter.GetValue<long>("Revision"));
                Assert.Single(messages);
                Assert.Equal("⚠️ La oferta o sesión ya no está disponible. Intenta nuevamente.", messages[0].RootElement.GetProperty("text").GetProperty("body").GetString());
            }
            else
            {
                var accepted = answer == "SI" || answer == "oferta_si_offer";
                Assert.Equal(accepted ? "Aceptada" : "Rechazada", after[1].GetValue<string>("Estado"));
                Assert.Equal(accepted ? proposed : original, after[0].GetValue<DateTime>("InicioUtc"));
                Assert.Equal(accepted ? proposed.AddMinutes(30) : original.AddMinutes(30), after[0].GetValue<DateTime>("FinUtc"));
                Assert.Equal("", after[2].GetValue<string>("PendingId"));
                Assert.False(after[3].Exists);
                Assert.Equal(accepted, (await db.Collection("turno_aceptaciones").Document("offer").GetSnapshotAsync()).Exists);
                Assert.Equal("MENU_TURNOS", sessionAfter.GetValue<string>("CurrentState"));
                Assert.Equal(2, messages.Length);
                Assert.Equal(accepted ? "✅ Tu turno fue adelantado." : "La oferta fue rechazada.", messages[0].RootElement.GetProperty("text").GetProperty("body").GetString());
                var menu = messages[1].RootElement.GetProperty("interactive");
                Assert.Equal("📅 *Gestión de Turnos*\n\n¿Qué deseas hacer?", menu.GetProperty("body").GetProperty("text").GetString());
                Assert.Equal(new[] { "reservar_turno", "mis_turnos", "cancelar_turno", "ofertas_turno", "menu_principal" },
                    menu.GetProperty("action").GetProperty("sections")[0].GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray());
            }
            foreach (var message in messages) message.Dispose();
    }

    [LocalFirestoreFact]
    public async Task OwnedPendingOfferCanBeSelectedButForgedSelectionCannot()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-wa-flow-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        const string phone = "5491112345678";
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await sessions.GetOrCreateSession(phone);
        await sessions.AssociateClienteToSession(phone, "owner");
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10));
        var original = now.AddDays(2);
        await db.Collection("clientes").Document("owner").SetAsync(new { Id = "owner", Estado = "Activo", Email = "owner@example.invalid" });
        await db.Collection("turnos").Document("appointment").SetAsync(new Turno { Id = "appointment", ClienteId = "owner", Estado = "Pendiente", Origen = "test", ClaveIdempotencia = "appointment", AceptaAdelanto = true, InicioUtc = original, FinUtc = original.AddMinutes(30), Vehiculos = [new() { VehiculoId = "vehicle", CantidadEmpleadosRequeridos = 1, Servicios = [new() { ServicioId = "service", TiempoEstimado = 30 }] }] });
        await new TurnoOfertaPersistence(db).Create(new("cascade", "offer", "appointment", now, now.AddMinutes(10), original, now.AddDays(1)));
        var handler = new Handler();
        var meta = new MetaWhatsAppService(new HttpClient(handler), Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }), NullLogger<MetaWhatsAppService>.Instance);
        var flow = new WhatsAppFlowService(sessions, meta, null!, null!, null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);
        await flow.ProcessMessage(phone, "ofertas_turno");
        using var list = JsonDocument.Parse(handler.Messages.Last());
        var choice = list.RootElement.GetProperty("interactive").GetProperty("action").GetProperty("sections")[0].GetProperty("rows")[0].GetProperty("id").GetString()!;
        var before = await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync();
        await flow.ProcessMessage(phone, "offer");
        Assert.Equal(before.UpdateTime, (await before.Reference.GetSnapshotAsync()).UpdateTime);
        await flow.ProcessMessage(phone, choice);
        var after = await before.Reference.GetSnapshotAsync();
        Assert.Equal("TURNO_OFERTA_RESPUESTA", after.GetValue<string>("CurrentState"));
        Assert.Equal("offer", after.GetValue<string>("SelectionId"));
        Assert.Equal(before.GetValue<long>("Revision") + 1, after.GetValue<long>("Revision"));
        Assert.Equal("Pendiente", (await db.Collection("turno_ofertas").Document("offer").GetSnapshotAsync()).GetValue<string>("Estado"));
    }
}
