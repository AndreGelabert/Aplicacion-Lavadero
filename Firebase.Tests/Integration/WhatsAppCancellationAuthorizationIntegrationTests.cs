using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;

namespace Firebase.Tests.Integration;

public class WhatsAppCancellationAuthorizationIntegrationTests
{
    [LocalFirestoreFact]
    public async Task StaffCancellationStillWorksAndReplays()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-wa-staff-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var now = DateTime.UtcNow;
        var appointment = db.Collection("turnos").Document("staff");
        await appointment.SetAsync(new { Estado = "Pendiente", ClienteId = "owner", InicioUtc = now.AddDays(2), FinUtc = now.AddDays(2).AddMinutes(30) });
        await db.Collection("coordinacion").Document("turnos").SetAsync(new { Version = 7L });
        await db.Collection("configuracion").Document("system_config").SetAsync(new { CancelacionAnticipadaHorasMinimas = 24, CancelacionAnticipadaDescuento = 10d, CancelacionAnticipadaValidezDias = 30 });
        var service = new TurnoService(db);
        await service.Cancelar("staff");
        var cancelled = await appointment.GetSnapshotAsync();
        Assert.Equal("Cancelado", cancelled.GetValue<string>("Estado"));
        Assert.Equal(8L, (await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).GetValue<long>("Version"));
        Assert.Single((await db.Collection("turno_cupones").GetSnapshotAsync()).Documents);
        Assert.Single((await db.Collection("turno_cascadas").GetSnapshotAsync()).Documents);
        await service.Cancelar("staff");
        Assert.Equal(cancelled.UpdateTime, (await appointment.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task CancellationRequiresAndConsumesCurrentSessionCapability()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-wa-cancel-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var now = DateTime.UtcNow;
        var appointment = db.Collection("turnos").Document("t");
        var session = db.Collection("whatsapp_sessions").Document("5491112345678");
        await appointment.SetAsync(new { Estado = "Pendiente", ClienteId = "owner", InicioUtc = now.AddDays(2), FinUtc = now.AddDays(2).AddMinutes(30) });
        await db.Collection("coordinacion").Document("turnos").SetAsync(new { Version = 7L });
        await db.Collection("configuracion").Document("system_config").SetAsync(new { CancelacionAnticipadaHorasMinimas = 24, CancelacionAnticipadaDescuento = 10d, CancelacionAnticipadaValidezDias = 30 });
        await session.SetAsync(new { Id = "5491112345678", ClienteId = "owner", CurrentState = "TURNO_CONFIRMAR", Revision = 4L, IncarnationId = "incarnation", SelectionId = "choice", CancellationAppointmentId = "t" });
        var service = new TurnoService(db);
        Task Cancel(string incarnation)
        {
            var method = typeof(TurnoService).GetMethod("CancelarWhatsApp", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            return (Task)method.Invoke(service, new object[] { "t", "owner", "5491112345678", incarnation, 4L, "choice" })!;
        }
        var selected = await appointment.GetSnapshotAsync();
        await session.UpdateAsync("CancellationAppointmentVersion", selected.UpdateTime!);
        await appointment.UpdateAsync(new Dictionary<string, object> { ["InicioUtc"] = now.AddDays(3), ["FinUtc"] = now.AddDays(3).AddMinutes(30) });
        var changed = await appointment.GetSnapshotAsync();
        var unchangedSession = await session.GetSnapshotAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Cancel("incarnation"));
        Assert.Equal(changed.UpdateTime, (await appointment.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(unchangedSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(7L, (await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).GetValue<long>("Version"));
        Assert.Empty((await db.Collection("turno_cascadas").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("turno_cupones").GetSnapshotAsync()).Documents);
        await session.UpdateAsync("CancellationAppointmentVersion", changed.UpdateTime!);
        var before = await appointment.GetSnapshotAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Cancel("old-incarnation"));
        Assert.Equal(before.UpdateTime, (await appointment.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(7L, (await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).GetValue<long>("Version"));
        Assert.Empty((await db.Collection("turno_cascadas").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("turno_cupones").GetSnapshotAsync()).Documents);
        var operation = TurnoService.WhatsAppCancellationOperation.Prepare(service, "t", "owner", "5491112345678", "incarnation", 4L, "choice");
        var beforeSession = await session.GetSnapshotAsync();
        var beforeAbort = await SnapshotState(db);
        Transaction? foreign = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync<int>(tx =>
        {
            foreign = tx;
            throw new InvalidOperationException("capture");
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync<int>(async tx =>
        {
            var read = await operation.ReadAsync(tx);
            Assert.Throws<InvalidOperationException>(() => read.Stage(foreign!));
            read.Stage(tx);
            Assert.Throws<InvalidOperationException>(() => read.Stage(tx));
            throw new InvalidOperationException("abort");
        }));
        Assert.Equal(beforeAbort, await SnapshotState(db));
        Assert.Equal(before.UpdateTime, (await appointment.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(beforeSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(7L, (await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).GetValue<long>("Version"));
        Assert.Empty((await db.Collection("turno_cascadas").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("turno_cupones").GetSnapshotAsync()).Documents);
        var commitStart = DateTime.UtcNow;
        await db.RunTransactionAsync(async tx =>
        {
            var read = await operation.ReadAsync(tx);
            read.Stage(tx);
            return true;
        });
        var commitEnd = DateTime.UtcNow;
        var cascade = Assert.Single((await db.Collection("turno_cascadas").GetSnapshotAsync()).Documents);
        Assert.Equal("t", cascade.GetValue<string>("CancelledAppointmentId"));
        Assert.Equal("Pendiente", cascade.GetValue<string>("ContinuationState"));
        Assert.Equal("", cascade.GetValue<string>("PendingId"));
        Assert.Equal(before.GetValue<Timestamp>("InicioUtc"), cascade.GetValue<Timestamp>("VacancyStartUtc"));
        Assert.Equal(before.GetValue<Timestamp>("FinUtc"), cascade.GetValue<Timestamp>("VacancyEndUtc"));
        var coupon = Assert.Single((await db.Collection("turno_cupones").GetSnapshotAsync()).Documents);
        Assert.Equal("owner", coupon.GetValue<string>("Owner"));
        Assert.Equal("t", coupon.GetValue<string>("AppointmentId"));
        Assert.Equal(10d, coupon.GetValue<double>("Percentage"));
        Assert.False(coupon.GetValue<bool>("Consumed"));
        Assert.InRange(coupon.GetValue<Timestamp>("ExpiresUtc").ToDateTime(), now.AddDays(30).AddSeconds(-1), commitEnd.AddDays(30));
        var committedSession = await session.GetSnapshotAsync();
        Assert.False(committedSession.ContainsField("SelectionId"));
        Assert.False(committedSession.ContainsField("CancellationAppointmentId"));
        Assert.False(committedSession.ContainsField("CancellationAppointmentVersion"));
        Assert.Equal("owner", committedSession.GetValue<string>("ClienteId"));
        Assert.Equal("incarnation", committedSession.GetValue<string>("IncarnationId"));
        Assert.InRange(committedSession.GetValue<Timestamp>("LastInteraction").ToDateTime(), commitStart.AddSeconds(-1), commitEnd);
        var expectedAppointment = before.ToDictionary();
        expectedAppointment["Estado"] = "Cancelado";
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(new SortedDictionary<string, object>(expectedAppointment)), System.Text.Json.JsonSerializer.Serialize(new SortedDictionary<string, object>((await appointment.GetSnapshotAsync()).ToDictionary())));
        Assert.Equal("MENU_CLIENTE_AUTENTICADO", (await session.GetSnapshotAsync()).GetValue<string>("CurrentState"));
        Assert.Equal(5L, (await session.GetSnapshotAsync()).GetValue<long>("Revision"));
        Assert.Equal("Cancelado", (await appointment.GetSnapshotAsync()).GetValue<string>("Estado"));
        Assert.Equal(8L, (await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).GetValue<long>("Version"));
        var consumed = await session.GetSnapshotAsync();
        var beforeReplay = await SnapshotState(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Cancel("incarnation"));
        Assert.Equal(beforeReplay, await SnapshotState(db));
        Assert.Equal(consumed.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task CancellationAndScopedResponseCommitOrRollbackTogether()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-wa-compose-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var now = DateTime.UtcNow;
        const string phone = "5491112345678";
        var appointment = db.Collection("turnos").Document("t");
        var session = db.Collection("whatsapp_sessions").Document(phone);
        await appointment.SetAsync(new { Estado = "Pendiente", ClienteId = "owner", InicioUtc = now.AddDays(2), FinUtc = now.AddDays(2).AddMinutes(30) });
        await db.Collection("coordinacion").Document("turnos").SetAsync(new { Version = 7L });
        await db.Collection("configuracion").Document("system_config").SetAsync(new { CancelacionAnticipadaHorasMinimas = 24, CancelacionAnticipadaDescuento = 10d, CancelacionAnticipadaValidezDias = 30 });
        var selected = await appointment.GetSnapshotAsync();
        await session.SetAsync(new { Id = phone, ClienteId = "owner", CurrentState = "TURNO_CONFIRMAR", Revision = 4L, IncarnationId = "incarnation", SelectionId = "choice", CancellationAppointmentId = "t", CancellationAppointmentVersion = selected.UpdateTime });
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", now, now.AddMinutes(1)))!;
        var message = Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents, x => x.GetValue<string>("Id") == "one");
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var service = new TurnoService(db);
        var operation = TurnoService.WhatsAppCancellationOperation.Prepare(service, "t", "owner", phone, "incarnation", 4L, "choice");
        var stale = TurnoService.WhatsAppCancellationOperation.Prepare(service, "t", "owner", phone, "old", 4L, "choice");
        var wrongOwner = TurnoService.WhatsAppCancellationOperation.Prepare(service, "t", "other", phone, "incarnation", 4L, "choice");
        var calls = 0; var stages = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        async Task<bool> Run(TurnoService.WhatsAppCancellationOperation cancel, bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, now, "reply");
            if (response == null) return false;
            var read = await cancel.ReadAsync(tx);
            Assert.Equal(0, calls); stages++; read.Stage(tx);
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            if (abort) throw new InvalidOperationException("rollback");
            return true;
        });
        var before = await SnapshotState(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(stale, false));
        Assert.Equal(before, await SnapshotState(db)); Assert.Equal(0, stages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(wrongOwner, false));
        Assert.Equal(before, await SnapshotState(db)); Assert.Equal(0, stages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(operation, true));
        Assert.Equal(before, await SnapshotState(db)); Assert.Equal(1, stages);
        Assert.Empty((await db.Collection("turno_cupones").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("turno_cascadas").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        Assert.True(await Run(operation, false));
        var cancelled = await appointment.GetSnapshotAsync();
        var expected = selected.ToDictionary(); expected["Estado"] = "Cancelado";
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(new SortedDictionary<string, object>(expected)), System.Text.Json.JsonSerializer.Serialize(new SortedDictionary<string, object>(cancelled.ToDictionary())));
        var coupon = Assert.Single((await db.Collection("turno_cupones").GetSnapshotAsync()).Documents);
        Assert.Equal("owner", coupon.GetValue<string>("Owner")); Assert.Equal("t", coupon.GetValue<string>("AppointmentId"));
        Assert.Equal(10d, coupon.GetValue<double>("Percentage")); Assert.False(coupon.GetValue<bool>("Consumed"));
        Assert.InRange(coupon.GetValue<Timestamp>("ExpiresUtc").ToDateTime(), now.AddDays(30).AddSeconds(-1), DateTime.UtcNow.AddDays(30));
        var cascade = Assert.Single((await db.Collection("turno_cascadas").GetSnapshotAsync()).Documents);
        Assert.Equal("t", cascade.GetValue<string>("CancelledAppointmentId")); Assert.Equal("Pendiente", cascade.GetValue<string>("ContinuationState"));
        Assert.Equal("", cascade.GetValue<string>("PendingId"));
        Assert.Equal(selected.GetValue<Timestamp>("InicioUtc"), cascade.GetValue<Timestamp>("VacancyStartUtc")); Assert.Equal(selected.GetValue<Timestamp>("FinUtc"), cascade.GetValue<Timestamp>("VacancyEndUtc"));
        Assert.Equal(8L, (await db.Collection("coordinacion").Document("turnos").GetSnapshotAsync()).GetValue<long>("Version"));
        var savedSession = await session.GetSnapshotAsync();
        Assert.Equal("MENU_CLIENTE_AUTENTICADO", savedSession.GetValue<string>("CurrentState")); Assert.Equal(5L, savedSession.GetValue<long>("Revision"));
        Assert.False(savedSession.ContainsField("SelectionId")); Assert.False(savedSession.ContainsField("CancellationAppointmentId")); Assert.False(savedSession.ContainsField("CancellationAppointmentVersion"));
        Assert.Equal("Completed", (await message.Reference.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        var committed = await SnapshotState(db);
        Assert.False(await Run(operation, false)); Assert.Equal(2, stages); Assert.Equal(committed, await SnapshotState(db));
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
        Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
    }

    private static async Task<string> SnapshotState(FirestoreDb db)
    {
        var state = new SortedDictionary<string, object>();
        foreach (var collection in new[] { "whatsapp_sessions", "turnos", "coordinacion", "configuracion", "turno_cupones", "turno_cascadas", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" })
            foreach (var doc in (await db.Collection(collection).GetSnapshotAsync()).Documents)
                state[collection + "/" + doc.Id] = new { Data = new SortedDictionary<string, object>(doc.ToDictionary()), doc.UpdateTime };
        return System.Text.Json.JsonSerializer.Serialize(state);
    }
}
