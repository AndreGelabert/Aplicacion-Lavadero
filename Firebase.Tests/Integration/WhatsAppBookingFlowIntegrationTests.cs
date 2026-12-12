using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using System.Text.Json;

namespace Firebase.Tests.Integration;

public class WhatsAppBookingFlowIntegrationTests
{
    private static async Task<(FirestoreDb db, TurnoService service, TurnoService.SnapshotRequest request, TurnoService.BookingAuthorization auth)> Setup()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-wa-book-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        await db.Collection("empleados").Document("e").SetAsync(new { Estado = "Activo" });
        await db.Collection("clientes").Document("c").SetAsync(new { Id = "c" });
        await db.Collection("vehiculos").Document("v").SetAsync(new Vehiculo { Id = "v", Patente = "ABC123", TipoVehiculo = "Auto", Marca = "a", Modelo = "b", Color = "c", ClienteId = "c" });
        await db.Collection("tiposVehiculos").Document("t").SetAsync(new TipoVehiculo { Id = "t", Nombre = "Auto", FormatoPatente = "lllnnn", CantidadEmpleadosRequeridos = 1 });
        await db.Collection("servicios").Document("s").SetAsync(new Servicio { Id = "s", Nombre = "Lavado", Tipo = "Lavado", TipoVehiculo = "Auto", Descripcion = "x", Estado = "Activo", Precio = 100, TiempoEstimado = 30 });
        await db.Collection("configuracion").Document("system_config").SetAsync(new Configuracion { CapacidadMaximaConcurrente = 1, ToleranciaLlegadaTurnosMinutos = 10, HorariosOperacion = new() { ["Martes"] = "09:00-18:00" } });
        var request = new TurnoService.SnapshotRequest("id", "c", "v", "WhatsApp", "key", new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc), false, [new("s", null)]);
        var auth = new TurnoService.BookingAuthorization("5491112345678", "inc", 4, "token", 10);
        await db.Collection("whatsapp_sessions").Document(auth.Phone).SetAsync(new { Id = auth.Phone, ClienteId = "c", IncarnationId = auth.Incarnation, Revision = auth.Revision, CurrentState = "TURNO_RESERVA_CONFIRMAR", SelectionId = auth.Selection, BookingRequest = JsonSerializer.Serialize(request), BookingTolerance = 10 });
        return (db, new TurnoService(db), request, auth);
    }

    [LocalFirestoreFact]
    public async Task CapabilityAndToleranceAreAtomicAndReplayIsMarkerFirst()
    {
        var (db, service, request, auth) = await Setup();
        Assert.True(await service.ReservarWhatsApp(request, auth));
        var appointment = await db.Collection("turnos").Document("id").GetSnapshotAsync();
        var marker = Assert.Single((await db.Collection("turno_solicitudes").GetSnapshotAsync()).Documents);
        var capacity = await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync();
        var session = await db.Collection("whatsapp_sessions").Document(auth.Phone).GetSnapshotAsync();
        Assert.Equal("MENU_CLIENTE_AUTENTICADO", session.GetValue<string>("CurrentState"));
        Assert.Equal(5L, session.GetValue<long>("Revision"));
        await db.Collection("configuracion").Document("system_config").UpdateAsync("ToleranciaLlegadaTurnosMinutos", 20);
        Assert.True(await service.ReservarWhatsApp(request, auth));
        Assert.Equal(appointment.UpdateTime, (await appointment.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(marker.UpdateTime, (await marker.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(capacity.UpdateTime, (await capacity.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(session.UpdateTime, (await session.Reference.GetSnapshotAsync()).UpdateTime);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReservarWhatsApp(request with { VehiculoId = "other" }, auth));
    }

    [LocalFirestoreFact]
    public async Task StaleCapabilityOrToleranceRejectsWithoutWrites()
    {
        foreach (var field in new[] { "ClienteId", "IncarnationId", "Revision", "CurrentState", "SelectionId", "BookingRequest", "BookingTolerance", "config" })
        {
            var (db, service, request, auth) = await Setup();
            var session = db.Collection("whatsapp_sessions").Document(auth.Phone);
            var config = db.Collection("configuracion").Document("system_config");
            if (field == "config") await config.UpdateAsync("ToleranciaLlegadaTurnosMinutos", 11);
            else await session.UpdateAsync(field, field is "Revision" or "BookingTolerance" ? (object)11 : "wrong");
            var before = await session.GetSnapshotAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReservarWhatsApp(request, auth));
            Assert.Equal(before.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
            Assert.Empty((await db.Collection("turnos").GetSnapshotAsync()).Documents);
            Assert.Empty((await db.Collection("turno_solicitudes").GetSnapshotAsync()).Documents);
            Assert.False((await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).Exists);
            Assert.False((await db.Collection("coordinacion").Document("empleados").GetSnapshotAsync()).Exists);
        }
    }

    [LocalFirestoreFact]
    public async Task UnavailableBookingReturnsFalseWithoutWrites()
    {
        var (db, service, request, auth) = await Setup();
        await db.Collection("empleados").Document("e").UpdateAsync("Estado", "Inactivo");
        var session = await db.Collection("whatsapp_sessions").Document(auth.Phone).GetSnapshotAsync();
        Assert.False(await service.ReservarWhatsApp(request, auth));
        Assert.Equal(session.UpdateTime, (await session.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Empty((await db.Collection("turnos").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("turno_solicitudes").GetSnapshotAsync()).Documents);
        Assert.False((await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).Exists);
        Assert.False((await db.Collection("coordinacion").Document("empleados").GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task PreparedBookingStagesOnlyOnceAndRollsBack()
    {
        var (db, service, request, auth) = await Setup();
        var operation = TurnoService.WhatsAppBookingOperation.Prepare(service, request, auth);
        var membershipRef = db.Collection("coordinacion").Document("empleados");
        await membershipRef.SetAsync(new { Version = 7L });
        var before = new[] { await db.Collection("whatsapp_sessions").Document(auth.Phone).GetSnapshotAsync(), await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync(), await membershipRef.GetSnapshotAsync() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync<bool>(async tx =>
        {
            var read = await operation.ReadAsync(tx);
            Assert.True(read.Result.Success);
            read.Stage(tx);
            Assert.Throws<InvalidOperationException>(() => read.Stage(tx));
            throw new InvalidOperationException("rollback");
        }));
        Assert.Empty((await db.Collection("turnos").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("turno_solicitudes").GetSnapshotAsync()).Documents);
        foreach (var snapshot in before)
        {
            var after = await snapshot.Reference.GetSnapshotAsync();
            Assert.Equal(snapshot.Exists, after.Exists);
            Assert.Equal(snapshot.UpdateTime, after.UpdateTime);
            if (snapshot.Exists) Assert.Equal(snapshot.ToDictionary(), after.ToDictionary());
        }
        Assert.True(await db.RunTransactionAsync(async tx =>
        {
            var read = await operation.ReadAsync(tx);
            read.Stage(tx);
            return read.Result.Success;
        }));
        var saved = (await db.Collection("turnos").Document(request.Id).GetSnapshotAsync()).ConvertTo<Turno>();
        Assert.Equal((request.Id, request.ClienteId, request.Origen, request.ClaveIdempotencia, request.InicioUtc, "Pendiente"), (saved.Id, saved.ClienteId, saved.Origen, saved.ClaveIdempotencia, saved.InicioUtc, saved.Estado));
        Assert.Equal(request.VehiculoId, saved.Vehiculos.Single().VehiculoId);
        Assert.Equal(new[] { "s" }, saved.Vehiculos.Single().Servicios.Select(s => s.ServicioId));
        var marker = Assert.Single((await db.Collection("turno_solicitudes").GetSnapshotAsync()).Documents);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request.ClaveIdempotencia))), marker.Id);
        Assert.Equal("ids-v2", marker.GetValue<string>("Esquema"));
        Assert.Equal(JsonSerializer.Serialize(request), marker.GetValue<string>("Solicitud"));
        var session = await before[0].Reference.GetSnapshotAsync();
        Assert.Equal("MENU_CLIENTE_AUTENTICADO", session.GetValue<string>("CurrentState"));
        Assert.Equal(auth.Revision + 1, session.GetValue<long>("Revision"));
        Assert.False(session.ContainsField("SelectionId"));
        Assert.False(session.ContainsField("BookingRequest"));
        Assert.False(session.ContainsField("BookingTolerance"));
        Assert.Equal(1L, (await before[1].Reference.GetSnapshotAsync()).GetValue<long>("Version"));
        var membership = await membershipRef.GetSnapshotAsync();
        Assert.Equal(8L, membership.GetValue<long>("Version"));
    }

    [LocalFirestoreFact]
    public async Task PreparedBookingRejectsForeignTransactionAndFreezesServices()
    {
        var (db, service, request, auth) = await Setup();
        var services = new List<TurnoService.SnapshotSelection>(request.Servicios);
        request = request with { Servicios = services };
        var operation = TurnoService.WhatsAppBookingOperation.Prepare(service, request, auth);
        services.Clear();
        var foreign = await db.RunTransactionAsync(tx => Task.FromResult(tx));
        await db.RunTransactionAsync(async tx =>
        {
            var read = await operation.ReadAsync(tx);
            Assert.Throws<InvalidOperationException>(() => read.Stage(foreign));
            read.Stage(tx);
            return true;
        });
        var saved = (await db.Collection("turnos").Document(request.Id).GetSnapshotAsync()).ConvertTo<Turno>();
        Assert.Equal(new[] { "s" }, saved.Vehiculos.Single().Servicios.Select(s => s.ServicioId));
    }

    [LocalFirestoreFact]
    public async Task PreparedBookingAndScopedResponseCommitOrRollBackTogether()
    {
        var (db, service, request, auth) = await Setup();
        var now = DateTime.UtcNow;
        await db.Collection("coordinacion").Document("empleados").SetAsync(new { Version = 7L });
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", auth.Phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", auth.Phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", auth.Phone, "one", now, now.AddMinutes(1)))!;
        var message = Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents, x => x.GetValue<string>("Id") == "one");
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var before = new[] { await db.Collection("whatsapp_sessions").Document(auth.Phone).GetSnapshotAsync(), await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync(), await db.Collection("coordinacion").Document("empleados").GetSnapshotAsync(), message, conversation };
        var operation = TurnoService.WhatsAppBookingOperation.Prepare(service, request, auth);
        var calls = 0; var stages = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(auth.Phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        async Task<bool> Run(TurnoService.WhatsAppBookingOperation booking, bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var read = await booking.ReadAsync(tx);
            var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", auth.Phone, "one", lease.Token, lease.Generation, now, "reply");
            if (!read.Result.Success || response == null) return false;
            Assert.Equal(0, calls); stages++; read.Stage(tx);
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            if (abort) throw new InvalidOperationException("rollback");
            return true;
        });
        async Task Unchanged()
        {
            foreach (var snapshot in before)
            {
                var after = await snapshot.Reference.GetSnapshotAsync();
                Assert.Equal(snapshot.Exists, after.Exists); Assert.Equal(snapshot.UpdateTime, after.UpdateTime);
                if (snapshot.Exists) Assert.Equal(snapshot.ToDictionary(), after.ToDictionary());
            }
            Assert.Empty((await db.Collection("turnos").GetSnapshotAsync()).Documents);
            Assert.Empty((await db.Collection("turno_solicitudes").GetSnapshotAsync()).Documents);
            Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        }
        var stale = TurnoService.WhatsAppBookingOperation.Prepare(service, request, auth with { Revision = auth.Revision - 1 });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(stale, false));
        await Unchanged(); Assert.Equal(0, stages);
        await db.Collection("vehiculos").Document("v").UpdateAsync("ClienteId", "other");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(operation, false));
        await Unchanged(); Assert.Equal(0, stages);
        await db.Collection("vehiculos").Document("v").UpdateAsync("ClienteId", "c");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(operation, true));
        await Unchanged(); Assert.Equal(1, stages);
        Assert.True(await Run(operation, false));
        var saved = (await db.Collection("turnos").Document(request.Id).GetSnapshotAsync()).ConvertTo<Turno>();
        Assert.Equal((request.Id, request.ClienteId, request.Origen, request.ClaveIdempotencia, request.InicioUtc, "Pendiente"), (saved.Id, saved.ClienteId, saved.Origen, saved.ClaveIdempotencia, saved.InicioUtc, saved.Estado));
        Assert.Equal(request.VehiculoId, saved.Vehiculos.Single().VehiculoId);
        Assert.Equal(new[] { "s" }, saved.Vehiculos.Single().Servicios.Select(s => s.ServicioId));
        var marker = Assert.Single((await db.Collection("turno_solicitudes").GetSnapshotAsync()).Documents);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request.ClaveIdempotencia))), marker.Id);
        Assert.Equal("ids-v2", marker.GetValue<string>("Esquema")); Assert.Equal(JsonSerializer.Serialize(request), marker.GetValue<string>("Solicitud"));
        var session = await before[0].Reference.GetSnapshotAsync();
        Assert.Equal("MENU_CLIENTE_AUTENTICADO", session.GetValue<string>("CurrentState")); Assert.Equal(auth.Revision + 1, session.GetValue<long>("Revision"));
        Assert.False(session.ContainsField("SelectionId")); Assert.False(session.ContainsField("BookingRequest")); Assert.False(session.ContainsField("BookingTolerance"));
        Assert.Equal(1L, (await before[1].Reference.GetSnapshotAsync()).GetValue<long>("Version"));
        Assert.Equal(8L, (await before[2].Reference.GetSnapshotAsync()).GetValue<long>("Version"));
        Assert.Equal("Completed", (await message.Reference.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.False(await Run(operation, false)); Assert.Equal(2, stages);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", auth.Phone, "two", now, now.AddMinutes(1)));
        Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", auth.Phone, "two", now, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task ExistingWebReservationRemainsSupported()
    {
        var (db, service, request, _) = await Setup();
        Assert.True(await service.Reservar(request with { Origen = "Web" }));
        Assert.True((await db.Collection("turnos").Document("id").GetSnapshotAsync()).Exists);
    }
}
