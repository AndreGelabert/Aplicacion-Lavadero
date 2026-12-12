using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;

namespace Firebase.Tests.Integration;

public class TurnoOfertaRespuestaWhatsAppIntegrationTests
{
    private static readonly DateTime T = new(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
    private const string Phone = "5491112345678";
    private static async Task<(FirestoreDb db, TurnoOfertaPersistence offers)> Setup()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-wa-offer-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var booking = new Turno { Id = "appointment", ClienteId = "owner", Estado = "Pendiente", Origen = "test", ClaveIdempotencia = "appointment", AceptaAdelanto = true, InicioUtc = T.AddDays(2), FinUtc = T.AddDays(2).AddMinutes(30), Vehiculos = [new() { VehiculoId = "vehicle", CantidadEmpleadosRequeridos = 1, Servicios = [new() { ServicioId = "service", TiempoEstimado = 30 }] }] };
        await db.Collection("clientes").Document("owner").SetAsync(new { Id = "owner", Estado = "Activo", Email = "owner@example.invalid" });
        await db.Collection("turnos").Document("appointment").SetAsync(booking);
        await db.Collection("empleados").Document("one").SetAsync(new { Estado = "Activo" });
        await db.Collection("configuracion").Document("system_config").SetAsync(new Configuracion { CapacidadMaximaConcurrente = 1, HorariosOperacion = new() { ["Miércoles"] = "00:00-23:59", ["Jueves"] = "00:00-23:59", ["Viernes"] = "00:00-23:59", ["Sábado"] = "00:00-23:59", ["Domingo"] = "00:00-23:59", ["Lunes"] = "00:00-23:59", ["Martes"] = "00:00-23:59" } });
        var offers = new TurnoOfertaPersistence(db);
        await offers.Create(new("cascade", "offer", "appointment", T, T.AddMinutes(10), T.AddDays(2), T.AddDays(1)));
        await db.Collection("whatsapp_sessions").Document(Phone).SetAsync(new { Id = Phone, ClienteId = "owner", IncarnationId = "inc", Revision = 4L, CurrentState = "TURNO_OFERTA_RESPUESTA", SelectionId = "offer" });
        return (db, offers);
    }
    private static TurnoOfertaPersistence.WhatsAppCapability Capability(string incarnation = "inc", string owner = "owner") => new(Phone, owner, incarnation, 4, "offer");
    private static Task Respond(TurnoOfertaPersistence offers, bool accept, TurnoOfertaPersistence.WhatsAppCapability cap) => accept ? offers.AcceptWhatsApp("cascade", "offer", T.AddMinutes(1), cap) : offers.RejectWhatsApp("cascade", "offer", T.AddMinutes(1), cap);
    private static DocumentReference[] Refs(FirestoreDb db) => [db.Collection("whatsapp_sessions").Document(Phone), db.Collection("turnos").Document("appointment"), db.Collection("turno_ofertas").Document("offer"), db.Collection("turno_cascadas").Document("cascade"), db.Collection("turno_ofertas_pendientes").Document("appointment"), db.Collection("turno_aceptaciones").Document("offer"), db.Collection("coordinacion").Document("turnos"), db.Collection("coordinacion").Document("empleados")];
    private static void SameSnapshots(IReadOnlyList<DocumentSnapshot> before, IReadOnlyList<DocumentSnapshot> after)
    {
        Assert.Equal(before.Count, after.Count);
        for (var i = 0; i < before.Count; i++)
        {
            Assert.Equal(before[i].Id, after[i].Id);
            Assert.Equal(before[i].Exists, after[i].Exists);
            Assert.Equal(before[i].UpdateTime, after[i].UpdateTime);
            if (before[i].Exists) Assert.Equal(before[i].ToDictionary(), after[i].ToDictionary());
        }
    }
    private static async Task Unchanged(FirestoreDb db, Func<Task> action)
    {
        var refs = Refs(db); var before = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var ledger = await db.Collection("turno_ofertas_terminales").GetSnapshotAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(action);
        var after = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        SameSnapshots(before, after);
        SameSnapshots(ledger.Documents.OrderBy(d => d.Id).ToArray(), (await db.Collection("turno_ofertas_terminales").GetSnapshotAsync()).Documents.OrderBy(d => d.Id).ToArray());
    }
    [LocalFirestoreFact]
    public async Task AuthorizedResponsesConsumeCapabilityAndReplayFailsClosed()
    {
        foreach (var accept in new[] { true, false })
        {
            var (db, offers) = await Setup();
            await Respond(offers, accept, Capability());
            Assert.Equal(accept ? "Aceptada" : "Rechazada", (await db.Collection("turno_ofertas").Document("offer").GetSnapshotAsync()).GetValue<string>("Estado"));
            Assert.Equal(5L, (await db.Collection("whatsapp_sessions").Document(Phone).GetSnapshotAsync()).GetValue<long>("Revision"));
            await Unchanged(db, () => Respond(offers, accept, Capability()));
        }
    }
    [LocalFirestoreFact]
    public async Task ForgeryRecreationAndOwnerMismatchDoNotWrite()
    {
        foreach (var accept in new[] { true, false })
        foreach (var scenario in new[] { "forged", "recreated", "owner", "offer-owner" })
        {
            var (db, offers) = await Setup();
            if (scenario == "recreated") await db.Collection("whatsapp_sessions").Document(Phone).UpdateAsync("IncarnationId", "new");
            if (scenario == "owner") await db.Collection("turnos").Document("appointment").UpdateAsync("ClienteId", "other");
            if (scenario == "offer-owner") await db.Collection("turno_ofertas").Document("offer").UpdateAsync("ClienteId", "other");
            await Unchanged(db, () => Respond(offers, accept, scenario == "forged" ? Capability(owner: "other") : Capability()));
        }
    }
    [LocalFirestoreFact]
    public async Task AcceptParticipantReadsWithoutWritingRollsBackAndStagesOnce()
    {
        var (db, offers) = await Setup();
        var operation = TurnoOfertaPersistence.WhatsAppAcceptOperation.Prepare(offers, "cascade", "offer", T.AddMinutes(1), Capability());
        var refs = Refs(db);
        var before = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var collections = new[] { "whatsapp_sessions", "turnos", "turno_ofertas", "turno_cascadas", "turno_ofertas_pendientes", "turno_aceptaciones", "turno_ofertas_terminales", "coordinacion", "clientes", "configuracion", "turno_adelanto_anclas", "empleados" };
        var snapshots = await Task.WhenAll(collections.Select(c => db.Collection(c).GetSnapshotAsync()));
        var ledger = snapshots[6];
        Assert.False(before[5].Exists);
        Assert.Empty(snapshots[5].Documents);
        async Task AssertUnchanged()
        {
            SameSnapshots(before, await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync())));
            var after = await Task.WhenAll(collections.Select(c => db.Collection(c).GetSnapshotAsync()));
            for (var i = 0; i < collections.Length; i++)
                SameSnapshots(snapshots[i].Documents.OrderBy(d => d.Id).ToArray(), after[i].Documents.OrderBy(d => d.Id).ToArray());
        }
        TurnoOfertaPersistence.WhatsAppAcceptOperation.WhatsAppAcceptRead? read = null;
        await db.RunTransactionAsync(async tx => { read = await operation.ReadAsync(tx); return true; });
        await AssertUnchanged();
        await db.RunTransactionAsync(tx => { Assert.Throws<InvalidOperationException>(() => read!.Stage(tx)); return Task.FromResult(true); });
        await AssertUnchanged();
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync<bool>(async tx =>
        {
            var aborted = await operation.ReadAsync(tx);
            aborted.Stage(tx);
            throw new InvalidOperationException("abort");
        }));
        await AssertUnchanged();
        await db.RunTransactionAsync(async tx =>
        {
            var current = await operation.ReadAsync(tx);
            current.Stage(tx);
            Assert.Throws<InvalidOperationException>(() => current.Stage(tx));
            return true;
        });
        var committed = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var session = committed[0].ToDictionary();
        var expectedSession = before[0].ToDictionary();
        expectedSession["Revision"] = 5L; expectedSession["CurrentState"] = "MENU_CLIENTE_AUTENTICADO";
        expectedSession.Remove("SelectionId"); Assert.IsType<Timestamp>(session["LastInteraction"]);
        expectedSession["LastInteraction"] = session["LastInteraction"]; Assert.Equal(expectedSession, session);
        var appointment = before[1].ToDictionary();
        appointment["InicioUtc"] = Timestamp.FromDateTime(T.AddDays(1)); appointment["FinUtc"] = Timestamp.FromDateTime(T.AddDays(1).AddMinutes(30));
        Assert.Equal(appointment, committed[1].ToDictionary());
        var offer = before[2].ToDictionary(); offer["Estado"] = "Aceptada"; Assert.Equal(offer, committed[2].ToDictionary());
        var cascade = before[3].ToDictionary(); cascade["PendingId"] = ""; Assert.Equal(cascade, committed[3].ToDictionary());
        Assert.False(committed[4].Exists);
        Assert.Equal(new Dictionary<string, object> { ["CascadeId"] = "cascade", ["AppointmentId"] = "appointment",
            ["OriginalUtc"] = Timestamp.FromDateTime(T.AddDays(2)), ["OriginalEndUtc"] = Timestamp.FromDateTime(T.AddDays(2).AddMinutes(30)),
            ["ProposedUtc"] = Timestamp.FromDateTime(T.AddDays(1)), ["AnchorUtc"] = Timestamp.FromDateTime(T.AddDays(2)) }, committed[5].ToDictionary());
        foreach (var i in new[] { 6, 7 })
            Assert.Equal(new Dictionary<string, object> { ["Version"] = (before[i].Exists ? before[i].GetValue<long>("Version") : 0L) + 1 }, committed[i].ToDictionary());
        SameSnapshots(ledger.Documents.OrderBy(d => d.Id).ToArray(), (await db.Collection("turno_ofertas_terminales").GetSnapshotAsync()).Documents.OrderBy(d => d.Id).ToArray());
        await Unchanged(db, () => db.RunTransactionAsync(async tx => { await operation.ReadAsync(tx); return true; }));
    }

    [LocalFirestoreFact]
    public async Task AcceptParticipantRejectsNullCapabilitySynchronously()
    {
        var (_, offers) = await Setup();
        Assert.Throws<ArgumentNullException>(() => { _ = TurnoOfertaPersistence.WhatsAppAcceptOperation.Prepare(offers, "cascade", "offer", T, null!); });
        Assert.Throws<ArgumentNullException>(() => { _ = offers.AcceptWhatsApp("cascade", "offer", T, null!); });
    }

    [LocalFirestoreFact]
    public async Task RejectParticipantReadsWithoutWritingAndStagesOnce()
    {
        var (db, offers) = await Setup();
        var operation = TurnoOfertaPersistence.WhatsAppRejectOperation.Prepare(offers, "cascade", "offer", T.AddMinutes(1), Capability());
        var refs = Refs(db);
        var before = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var ledger = await db.Collection("turno_ofertas_terminales").GetSnapshotAsync();
        TurnoOfertaPersistence.WhatsAppRejectOperation.WhatsAppRejectRead? read = null;
        await db.RunTransactionAsync(async tx => { read = await operation.ReadAsync(tx); return true; });
        await db.RunTransactionAsync(tx => { Assert.Throws<InvalidOperationException>(() => read!.Stage(tx)); return Task.FromResult(true); });
        var after = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        SameSnapshots(before, after);
        SameSnapshots(ledger.Documents.OrderBy(d => d.Id).ToArray(), (await db.Collection("turno_ofertas_terminales").GetSnapshotAsync()).Documents.OrderBy(d => d.Id).ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync<bool>(async tx =>
        {
            var aborted = await operation.ReadAsync(tx);
            aborted.Stage(tx);
            throw new InvalidOperationException("abort");
        }));
        SameSnapshots(before, await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync())));
        SameSnapshots(ledger.Documents.OrderBy(d => d.Id).ToArray(), (await db.Collection("turno_ofertas_terminales").GetSnapshotAsync()).Documents.OrderBy(d => d.Id).ToArray());
        await db.RunTransactionAsync(async tx =>
        {
            var current = await operation.ReadAsync(tx);
            current.Stage(tx);
            Assert.Throws<InvalidOperationException>(() => current.Stage(tx));
            return true;
        });
        var committed = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var session = committed[0].ToDictionary();
        Assert.Equal("MENU_CLIENTE_AUTENTICADO", session["CurrentState"]);
        Assert.False(session.ContainsKey("SelectionId"));
        Assert.IsType<Timestamp>(session["LastInteraction"]);
        var expectedSession = before[0].ToDictionary();
        expectedSession["Revision"] = 5L;
        expectedSession["CurrentState"] = "MENU_CLIENTE_AUTENTICADO";
        expectedSession.Remove("SelectionId");
        expectedSession["LastInteraction"] = session["LastInteraction"];
        Assert.Equal(expectedSession, session);
        var expectedOffer = before[2].ToDictionary(); expectedOffer["Estado"] = "Rechazada";
        Assert.Equal(expectedOffer, committed[2].ToDictionary());
        var expectedCascade = before[3].ToDictionary(); expectedCascade["PendingId"] = "";
        Assert.Equal(expectedCascade, committed[3].ToDictionary());
        Assert.False(committed[4].Exists);
        foreach (var i in new[] { 1, 5, 6, 7 }) SameSnapshots(new[] { before[i] }, new[] { committed[i] });
        var terminal = Assert.Single((await db.Collection("turno_ofertas_terminales").GetSnapshotAsync()).Documents);
        Assert.Equal(new Dictionary<string, object> { ["OfferId"] = "offer", ["Estado"] = "Rechazada" }, terminal.ToDictionary());
        await Unchanged(db, () => db.RunTransactionAsync(async tx => { await operation.ReadAsync(tx); return true; }));
    }

    [LocalFirestoreFact]
    public async Task RejectAndScopedResponseCommitOrRollbackTogether()
    {
        var (db, offers) = await Setup();
        var now = DateTime.UtcNow;
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", Phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", Phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", Phone, "one", now, now.AddMinutes(1)))!;
        var message = Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents, x => x.GetValue<string>("Id") == "one");
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var operation = TurnoOfertaPersistence.WhatsAppRejectOperation.Prepare(offers, "cascade", "offer", T.AddMinutes(1), Capability());
        var wrongOwner = TurnoOfertaPersistence.WhatsAppRejectOperation.Prepare(offers, "cascade", "offer", T.AddMinutes(1), Capability(owner: "other"));
        var stale = TurnoOfertaPersistence.WhatsAppRejectOperation.Prepare(offers, "cascade", "offer", T.AddMinutes(1), new(Phone, "owner", "inc", 3, "offer"));
        var calls = 0; var stages = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(Phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        async Task<bool> Run(TurnoOfertaPersistence.WhatsAppRejectOperation reject, bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", Phone, "one", lease.Token, lease.Generation, now, "reply");
            if (response == null) return false;
            var read = await reject.ReadAsync(tx);
            Assert.Equal(0, calls); stages++; read.Stage(tx);
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            if (abort) throw new InvalidOperationException("rollback");
            return true;
        });
        async Task<string> Snapshot()
        {
            var state = new SortedDictionary<string, object>();
            foreach (var collection in new[] { "whatsapp_sessions", "turnos", "turno_ofertas", "turno_cascadas", "turno_ofertas_pendientes", "turno_aceptaciones", "turno_ofertas_terminales", "coordinacion", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" })
                foreach (var doc in (await db.Collection(collection).GetSnapshotAsync()).Documents)
                    state[collection + "/" + doc.Id] = new { Data = new SortedDictionary<string, object>(doc.ToDictionary()), doc.UpdateTime };
            return System.Text.Json.JsonSerializer.Serialize(state);
        }
        var refs = Refs(db); var initial = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var before = await Snapshot();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(wrongOwner, false));
        Assert.Equal(before, await Snapshot()); Assert.Equal(0, stages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(stale, false));
        Assert.Equal(before, await Snapshot()); Assert.Equal(0, stages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(operation, true));
        Assert.Equal(before, await Snapshot()); Assert.Equal(1, stages); Assert.Equal(0, calls);
        Assert.True(await Run(operation, false));
        var committedRefs = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var session = committedRefs[0].ToDictionary();
        var expectedSession = initial[0].ToDictionary(); expectedSession["Revision"] = 5L; expectedSession["CurrentState"] = "MENU_CLIENTE_AUTENTICADO";
        expectedSession.Remove("SelectionId"); Assert.IsType<Timestamp>(session["LastInteraction"]); expectedSession["LastInteraction"] = session["LastInteraction"];
        Assert.Equal(expectedSession, session);
        var offer = initial[2].ToDictionary(); offer["Estado"] = "Rechazada"; Assert.Equal(offer, committedRefs[2].ToDictionary());
        var cascade = initial[3].ToDictionary(); cascade["PendingId"] = ""; Assert.Equal(cascade, committedRefs[3].ToDictionary());
        Assert.False(committedRefs[4].Exists);
        foreach (var i in new[] { 1, 5, 6, 7 }) SameSnapshots(new[] { initial[i] }, new[] { committedRefs[i] });
        var terminal = Assert.Single((await db.Collection("turno_ofertas_terminales").GetSnapshotAsync()).Documents);
        Assert.Equal(new Dictionary<string, object> { ["OfferId"] = "offer", ["Estado"] = "Rechazada" }, terminal.ToDictionary());
        Assert.Equal("Completed", (await message.Reference.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        var committed = await Snapshot();
        Assert.False(await Run(operation, false)); Assert.Equal(2, stages); Assert.Equal(committed, await Snapshot());
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", Phone, "two", now, now.AddMinutes(1)));
        Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", Phone, "two", now, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task AcceptAndScopedResponseCommitOrRollbackTogether()
    {
        var (db, offers) = await Setup();
        var now = DateTime.UtcNow;
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", Phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", Phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", Phone, "one", now, now.AddMinutes(1)))!;
        var message = Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents, x => x.GetValue<string>("Id") == "one");
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var operation = TurnoOfertaPersistence.WhatsAppAcceptOperation.Prepare(offers, "cascade", "offer", T.AddMinutes(1), Capability());
        var wrongOwner = TurnoOfertaPersistence.WhatsAppAcceptOperation.Prepare(offers, "cascade", "offer", T.AddMinutes(1), Capability(owner: "other"));
        var stale = TurnoOfertaPersistence.WhatsAppAcceptOperation.Prepare(offers, "cascade", "offer", T.AddMinutes(1), new(Phone, "owner", "inc", 3, "offer"));
        var calls = 0; var stages = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(Phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        async Task<bool> Run(TurnoOfertaPersistence.WhatsAppAcceptOperation accept, bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", Phone, "one", lease.Token, lease.Generation, now, "reply");
            if (response == null) return false;
            var read = await accept.ReadAsync(tx);
            Assert.Equal(0, calls); stages++; read.Stage(tx);
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            if (abort) throw new InvalidOperationException("rollback");
            return true;
        });
        async Task<string> Snapshot()
        {
            var state = new SortedDictionary<string, object>();
            foreach (var collection in new[] { "whatsapp_sessions", "turnos", "turno_ofertas", "turno_cascadas", "turno_ofertas_pendientes", "turno_aceptaciones", "turno_ofertas_terminales", "coordinacion", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox", "clientes", "configuracion", "turno_adelanto_anclas", "empleados" })
                foreach (var doc in (await db.Collection(collection).GetSnapshotAsync()).Documents)
                    state[collection + "/" + doc.Id] = new { Data = new SortedDictionary<string, object>(doc.ToDictionary()), doc.UpdateTime };
            return System.Text.Json.JsonSerializer.Serialize(state);
        }
        var refs = Refs(db); var initial = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var before = await Snapshot();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(wrongOwner, false));
        Assert.Equal(before, await Snapshot()); Assert.Equal(0, stages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(stale, false));
        Assert.Equal(before, await Snapshot()); Assert.Equal(0, stages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(operation, true));
        Assert.Equal(before, await Snapshot()); Assert.Equal(1, stages); Assert.Equal(0, calls);
        Assert.True(await Run(operation, false));
        var committedRefs = await Task.WhenAll(refs.Select(r => r.GetSnapshotAsync()));
        var session = committedRefs[0].ToDictionary();
        var expectedSession = initial[0].ToDictionary(); expectedSession["Revision"] = 5L; expectedSession["CurrentState"] = "MENU_CLIENTE_AUTENTICADO";
        expectedSession.Remove("SelectionId"); Assert.IsType<Timestamp>(session["LastInteraction"]); expectedSession["LastInteraction"] = session["LastInteraction"];
        Assert.Equal(expectedSession, session);
        var appointment = initial[1].ToDictionary(); appointment["InicioUtc"] = Timestamp.FromDateTime(T.AddDays(1)); appointment["FinUtc"] = Timestamp.FromDateTime(T.AddDays(1).AddMinutes(30));
        Assert.Equal(appointment, committedRefs[1].ToDictionary());
        var offer = initial[2].ToDictionary(); offer["Estado"] = "Aceptada"; Assert.Equal(offer, committedRefs[2].ToDictionary());
        var cascade = initial[3].ToDictionary(); cascade["PendingId"] = ""; Assert.Equal(cascade, committedRefs[3].ToDictionary());
        Assert.False(committedRefs[4].Exists);
        Assert.Equal(new Dictionary<string, object> { ["CascadeId"] = "cascade", ["AppointmentId"] = "appointment",
            ["OriginalUtc"] = Timestamp.FromDateTime(T.AddDays(2)), ["OriginalEndUtc"] = Timestamp.FromDateTime(T.AddDays(2).AddMinutes(30)),
            ["ProposedUtc"] = Timestamp.FromDateTime(T.AddDays(1)), ["AnchorUtc"] = Timestamp.FromDateTime(T.AddDays(2)) }, committedRefs[5].ToDictionary());
        foreach (var i in new[] { 6, 7 })
            Assert.Equal(new Dictionary<string, object> { ["Version"] = (initial[i].Exists ? initial[i].GetValue<long>("Version") : 0L) + 1 }, committedRefs[i].ToDictionary());
        Assert.Empty((await db.Collection("turno_ofertas_terminales").GetSnapshotAsync()).Documents);
        Assert.Equal("Completed", (await message.Reference.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        var committed = await Snapshot();
        Assert.False(await Run(operation, false)); Assert.Equal(2, stages); Assert.Equal(committed, await Snapshot());
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", Phone, "two", now, now.AddMinutes(1)));
        Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", Phone, "two", now, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task RejectParticipantRejectsNullCapabilitySynchronously()
    {
        var (_, offers) = await Setup();
        Assert.Throws<ArgumentNullException>(() => TurnoOfertaPersistence.WhatsAppRejectOperation.Prepare(offers, "cascade", "offer", T, null!));
        Assert.Throws<ArgumentNullException>(() => { _ = offers.RejectWhatsApp("cascade", "offer", T, null!); });
    }

    [Fact]
    public void CapabilityPropertiesAreInitOnly()
    {
        foreach (var property in typeof(TurnoOfertaPersistence.WhatsAppCapability).GetProperties())
            Assert.Contains(typeof(System.Runtime.CompilerServices.IsExternalInit), property.SetMethod!.ReturnParameter.GetRequiredCustomModifiers());
    }

    [LocalFirestoreFact]
    public async Task ExistingNonWhatsAppRejectAndReplayStillWork()
    {
        var (db, offers) = await Setup();
        await offers.Reject("cascade", "offer", T.AddMinutes(1));
        var before = await db.Collection("turno_ofertas").Document("offer").GetSnapshotAsync();
        await offers.Reject("cascade", "offer", T.AddMinutes(1));
        Assert.Equal(before.UpdateTime, (await before.Reference.GetSnapshotAsync()).UpdateTime);
    }
}
