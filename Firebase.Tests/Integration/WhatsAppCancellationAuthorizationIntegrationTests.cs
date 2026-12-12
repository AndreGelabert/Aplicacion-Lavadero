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

    private static async Task<string> SnapshotState(FirestoreDb db)
    {
        var state = new SortedDictionary<string, object>();
        foreach (var collection in new[] { "whatsapp_sessions", "turnos", "coordinacion", "configuracion", "turno_cupones", "turno_cascadas" })
            foreach (var doc in (await db.Collection(collection).GetSnapshotAsync()).Documents)
                state[collection + "/" + doc.Id] = new { Data = new SortedDictionary<string, object>(doc.ToDictionary()), doc.UpdateTime };
        return System.Text.Json.JsonSerializer.Serialize(state);
    }
}
