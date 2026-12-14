using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Firebase.Models;
using Firebase.Models.WhatsApp;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Firebase.Tests.Integration;

public class WhatsAppScopedRoutesIntegrationTests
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

    private static FirestoreDb CreateDb(string prefix) =>
        new FirestoreDbBuilder { ProjectId = $"demo-{prefix}-" + Guid.NewGuid().ToString("N")[..12], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();

    private static (MetaWhatsAppService Meta, NoTransport Handler) CreateMeta()
    {
        var handler = new NoTransport();
        var meta = new MetaWhatsAppService(new HttpClient(handler),
            Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }),
            NullLogger<MetaWhatsAppService>.Instance);
        return (meta, handler);
    }

    private static async Task<WhatsAppWebhookInbox.Lease> SeedInbox(FirestoreDb db, string account, string sender, string eventId, string body, DateTime now)
    {
        var msg = new JsonObject { ["from"] = sender, ["id"] = eventId, ["timestamp"] = "1", ["type"] = "text", ["text"] = new JsonObject { ["body"] = body } };
        await WhatsAppWebhookInbox.RegisterScoped(db, account, sender, eventId, msg.ToJsonString());
        return (await WhatsAppWebhookInbox.ClaimScoped(db, account, sender, eventId, now, now.AddMinutes(1)))!;
    }

    [LocalFirestoreFact]
    public async Task ClientEditAndPreferencesCommitAtomicallyAndRejectStaleRevision()
    {
        var db = CreateDb("cedit");
        const string phone = "5491112345678", account = "a";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var initial = await sessions.GetOrCreateSession(phone);
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["ClienteId"] = "client-1",
            ["CurrentState"] = WhatsAppFlowStates.CONFIRMAR_EDICION,
            ["TemporaryData"] = new Dictionary<string, string>
            {
                ["campo_editado"] = "Nombre",
                ["nuevo_nombre"] = "Carlos",
                ["nombre_anterior"] = "Ana",
                ["unrelated"] = "keep"
            }
        });
        await db.Collection("clientes").Document("client-1").SetAsync(new Cliente
        {
            Id = "client-1", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez",
            Telefono = "1112345678", Email = "ana@example.invalid", Estado = "Activo",
            NotificarPorWhatsApp = false, NotificarPorEmail = true
        });
        var (meta, handler) = CreateMeta();
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db), null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null, db);

        var lease1 = await SeedInbox(db, account, phone, "ev-1", "SÍ", now);
        // Stale revision rejected without writes
        Assert.False(await flow.TryCompleteScopedClientEdit(account, phone, "ev-1", lease1.Token, lease1.Generation, now, initial.IncarnationId!, initial.Revision + 1));
        Assert.Equal("Ana", (await db.Collection("clientes").Document("client-1").GetSnapshotAsync()).GetValue<string>("Nombre"));
        Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);

        // Valid revision succeeds atomically
        Assert.True(await flow.TryCompleteScopedClientEdit(account, phone, "ev-1", lease1.Token, lease1.Generation, now, initial.IncarnationId!, initial.Revision));
        // Idempotent replay returns false
        Assert.False(await flow.TryCompleteScopedClientEdit(account, phone, "ev-1", lease1.Token, lease1.Generation, now, initial.IncarnationId!, initial.Revision));

        var savedClient = await db.Collection("clientes").Document("client-1").GetSnapshotAsync();
        Assert.Equal("Carlos", savedClient.GetValue<string>("Nombre"));
        var savedSession = await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync();
        Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, savedSession.GetValue<string>("CurrentState"));
        Assert.Equal(initial.Revision + 1, savedSession.GetValue<long>("Revision"));
        var temp = savedSession.GetValue<Dictionary<string, object>>("TemporaryData");
        Assert.Equal("keep", temp["unrelated"]);
        Assert.False(temp.ContainsKey("nuevo_nombre"));
        Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);

        // Preferences edit
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["CurrentState"] = WhatsAppFlowStates.EDITAR_PREFERENCIAS
        });
        await db.Collection("whatsapp_inbox_conversations").Document(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{account.Length}:{account}{phone.Length}:{phone}"))))
            .UpdateAsync("Barrier", FieldValue.Delete);
        var lease2 = await SeedInbox(db, account, phone, "ev-2", "notificacion_ambos", now);
        Assert.True(await flow.TryCompleteScopedClientPreferencesEdit(account, phone, "ev-2", lease2.Token, lease2.Generation, now, initial.IncarnationId!, initial.Revision + 1));
        var updatedClient = await db.Collection("clientes").Document("client-1").GetSnapshotAsync();
        Assert.True(updatedClient.GetValue<bool>("NotificarPorWhatsApp"));
        Assert.True(updatedClient.GetValue<bool>("NotificarPorEmail"));
        Assert.Equal(0, handler.Calls);
    }

    [LocalFirestoreFact]
    public async Task VehicleEditAndKeyRotationEnforceOwnershipAndCommitAtomically()
    {
        var db = CreateDb("vedit");
        const string phone = "5491112345678", account = "a";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var initial = await sessions.GetOrCreateSession(phone);
        await db.Collection("vehiculos").Document("v1").SetAsync(new Vehiculo
        {
            Id = "v1", Patente = "ABC123", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla",
            Color = "Blanco", ClienteId = "primary", ClientesIds = new() { "primary", "secondary" },
            ClaveAsociacionHash = "OLDHASH", Estado = "Activo"
        });
        var (meta, handler) = CreateMeta();
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db), null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null, db);

        // Non-owner cannot edit vehicle color
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["ClienteId"] = "outsider",
            ["CurrentState"] = WhatsAppFlowStates.MODIFICAR_VEHICULO_COLOR,
            ["TemporaryData"] = new Dictionary<string, string> { ["vehiculo_modificar_id"] = "v1" }
        });
        var lease1 = await SeedInbox(db, account, phone, "ev-1", "Rojo", now);
        Assert.False(await flow.TryCompleteScopedVehicleUpdate(account, phone, "ev-1", lease1.Token, lease1.Generation, now, initial.IncarnationId!, initial.Revision));
        Assert.Equal("Blanco", (await db.Collection("vehiculos").Document("v1").GetSnapshotAsync()).GetValue<string>("Color"));

        // Secondary owner can edit color
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync("ClienteId", "secondary");
        Assert.True(await flow.TryCompleteScopedVehicleUpdate(account, phone, "ev-1", lease1.Token, lease1.Generation, now, initial.IncarnationId!, initial.Revision));
        Assert.Equal("Rojo", (await db.Collection("vehiculos").Document("v1").GetSnapshotAsync()).GetValue<string>("Color"));

        // Secondary owner cannot rotate key
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync("CurrentState", WhatsAppFlowStates.CONFIRMAR_REGENERAR_CLAVE);
        await db.Collection("whatsapp_inbox_conversations").Document(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{account.Length}:{account}{phone.Length}:{phone}"))))
            .UpdateAsync("Barrier", FieldValue.Delete);
        var lease2 = await SeedInbox(db, account, phone, "ev-2", "SI", now);
        Assert.False(await flow.TryCompleteScopedKeyRotation(account, phone, "ev-2", lease2.Token, lease2.Generation, now, initial.IncarnationId!, initial.Revision + 1));
        Assert.Equal("OLDHASH", (await db.Collection("vehiculos").Document("v1").GetSnapshotAsync()).GetValue<string>("ClaveAsociacionHash"));

        // Primary owner rotates key
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync("ClienteId", "primary");
        Assert.True(await flow.TryCompleteScopedKeyRotation(account, phone, "ev-2", lease2.Token, lease2.Generation, now, initial.IncarnationId!, initial.Revision + 1));
        Assert.NotEqual("OLDHASH", (await db.Collection("vehiculos").Document("v1").GetSnapshotAsync()).GetValue<string>("ClaveAsociacionHash"));
        Assert.Equal(0, handler.Calls);
    }

    [LocalFirestoreFact]
    public async Task ExistingClientVehicleCreationAndAssociationCommitAtomically()
    {
        var db = CreateDb("vadd");
        const string phone = "5491112345678", account = "a";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var initial = await sessions.GetOrCreateSession(phone);
        await db.Collection("clientes").Document("c1").SetAsync(new Cliente
        {
            Id = "c1", TipoDocumento = "DNI", NumeroDocumento = "111", Nombre = "Ana", Apellido = "Perez",
            Telefono = "1112345678", Email = "ana@example.invalid", Estado = "Activo", VehiculosIds = new()
        });
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["ClienteId"] = "c1",
            ["CurrentState"] = WhatsAppFlowStates.VEHICULO_CONFIRMACION,
            ["TemporaryData"] = new Dictionary<string, string>
            {
                ["VehiculoPatente"] = "XYZ999", ["VehiculoTipo"] = "Auto",
                ["VehiculoMarca"] = "Ford", ["VehiculoModelo"] = "Fiesta", ["VehiculoColor"] = "Azul"
            }
        });
        var (meta, handler) = CreateMeta();
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db), null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, null, db);

        var lease1 = await SeedInbox(db, account, phone, "ev-1", "SÍ", now);
        Assert.True(await flow.TryCompleteScopedExistingClientVehicleCreation(account, phone, "ev-1", lease1.Token, lease1.Generation, now, initial.IncarnationId!, initial.Revision));
        var createdVehicle = Assert.Single((await db.Collection("vehiculos").GetSnapshotAsync()).Documents);
        Assert.Equal("XYZ999", createdVehicle.GetValue<string>("Patente"));
        Assert.Equal("c1", createdVehicle.GetValue<string>("ClienteId"));
        Assert.Contains(createdVehicle.Id, (await db.Collection("clientes").Document("c1").GetSnapshotAsync()).GetValue<List<string>>("VehiculosIds"));

        // Orphan vehicle association for existing client
        await db.Collection("vehiculos").Document("orphan-v").SetAsync(new Vehiculo
        {
            Id = "orphan-v", Patente = "ORP111", TipoVehiculo = "Auto", Marca = "Fiat", Modelo = "Uno",
            Color = "Gris", ClienteId = "", ClientesIds = new(), ClaveAsociacionHash = null, Estado = "Inactivo"
        });
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["CurrentState"] = WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION,
            ["TemporaryData"] = new Dictionary<string, string>
            {
                ["AsociarVehiculoId"] = "orphan-v", ["AsociarVehiculoPatente"] = "ORP111",
                ["AsociarVehiculoInfo"] = "Fiat Uno - Gris", ["AsociarSinDueno"] = "true"
            }
        });
        await db.Collection("whatsapp_inbox_conversations").Document(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{account.Length}:{account}{phone.Length}:{phone}"))))
            .UpdateAsync("Barrier", FieldValue.Delete);
        var lease2 = await SeedInbox(db, account, phone, "ev-2", "SI", now);
        Assert.True(await flow.TryCompleteScopedExistingClientVehicleLink(account, phone, "ev-2", lease2.Token, lease2.Generation, now, initial.IncarnationId!, initial.Revision + 1));
        var claimed = await db.Collection("vehiculos").Document("orphan-v").GetSnapshotAsync();
        Assert.Equal("c1", claimed.GetValue<string>("ClienteId"));
        Assert.Equal("Activo", claimed.GetValue<string>("Estado"));
        Assert.False(string.IsNullOrEmpty(claimed.GetValue<string>("ClaveAsociacionHash")));
        Assert.Equal(0, handler.Calls);
    }

    [LocalFirestoreFact]
    public async Task ScopedBookingAdvanceAndConfirmationCommitAndHandleUnavailability()
    {
        var db = CreateDb("book");
        const string phone = "5491112345678", account = "a";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        await db.Collection("clientes").Document("owner").SetAsync(new { Id = "owner", Estado = "Activo" });
        await db.Collection("vehiculos").Document("owned").SetAsync(new { Id = "owned", ClienteId = "owner", Patente = "ABC123", Estado = "Activo", TipoVehiculo = "Auto" });
        await db.Collection("empleados").Document("e1").SetAsync(new { Estado = "Activo" });
        await db.Collection("tiposVehiculos").Document("t1").SetAsync(new TipoVehiculo { Id = "t1", Nombre = "Auto", FormatoPatente = "lllnnn", CantidadEmpleadosRequeridos = 1 });
        await db.Collection("servicios").Document("s1").SetAsync(new Servicio { Id = "s1", Nombre = "Lavado", Tipo = "Lavado", TipoVehiculo = "Auto", Estado = "Activo", Descripcion = "x", Precio = 100, TiempoEstimado = 30 });
        await db.Collection("configuracion").Document("system_config").SetAsync(new Configuracion
        {
            CapacidadMaximaConcurrente = 1, ToleranciaLlegadaTurnosMinutos = 15,
            HorariosOperacion = new() { ["Lunes"] = "09:00-18:00", ["Martes"] = "09:00-18:00", ["Miércoles"] = "09:00-18:00", ["Jueves"] = "09:00-18:00", ["Viernes"] = "09:00-18:00", ["Sábado"] = "09:00-18:00", ["Domingo"] = "09:00-18:00" }
        });
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var initial = await sessions.GetOrCreateSession(phone);
        var draftJson = JsonSerializer.Serialize(new
        {
            VehiculoId = "owned",
            TipoVehiculo = "Auto",
            Items = new[] { new { Kind = "servicio", Id = "s1", Name = "Lavado", ServiceIds = new[] { "s1" }, ServiceTypes = new[] { "Lavado" } } },
            InicioLocal = new DateTime(2030, 1, 15, 10, 0, 0, DateTimeKind.Unspecified)
        });
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["ClienteId"] = "owner",
            ["CurrentState"] = "TURNO_RESERVA_ADELANTO",
            ["BookingRequest"] = draftJson
        });
        var (meta, handler) = CreateMeta();
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db), null!, null!, null!, null!, NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db)
        {
            BookingSchedulerEnabled = () => true
        };

        var lease1 = await SeedInbox(db, account, phone, "ev-1", "si", now);
        Assert.True(await flow.TryCompleteScopedBookingAdvance(account, phone, "ev-1", lease1.Token, lease1.Generation, now, initial.IncarnationId!, initial.Revision));
        Assert.Single((await db.Collection("turnos").GetSnapshotAsync()).Documents);
        var savedSession = await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync();
        Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, savedSession.GetValue<string>("CurrentState"));

        // Second booking at the exact same occupied slot falls back to TURNO_RESERVA_FECHA
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["CurrentState"] = "TURNO_RESERVA_ADELANTO",
            ["BookingRequest"] = draftJson
        });
        await db.Collection("whatsapp_inbox_conversations").Document(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{account.Length}:{account}{phone.Length}:{phone}"))))
            .UpdateAsync("Barrier", FieldValue.Delete);
        var lease2 = await SeedInbox(db, account, phone, "ev-2", "si", now);
        Assert.True(await flow.TryCompleteScopedBookingAdvance(account, phone, "ev-2", lease2.Token, lease2.Generation, now, initial.IncarnationId!, initial.Revision + 1));
        Assert.Single((await db.Collection("turnos").GetSnapshotAsync()).Documents);
        var retrySession = await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync();
        Assert.Equal("TURNO_RESERVA_FECHA", retrySession.GetValue<string>("CurrentState"));
        Assert.Equal(0, handler.Calls);
    }

    [LocalFirestoreFact]
    public async Task ProcessClaimedScopedMessageRoutesConversationResetRejectionAndUnsupported()
    {
        var db = CreateDb("disp");
        const string phone = "5491112345678", account = "a";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await db.Collection("configuracion").Document("lavadero").SetAsync(new { NombreLavadero = "AutoClean" });
        await db.Collection("tiposDocumento").Document("dni").SetAsync(new { Nombre = "DNI" });
        var (meta, handler) = CreateMeta();
        var flow = new WhatsAppFlowService(sessions, meta, new ClienteService(db), new VehiculoService(db),
            new TipoDocumentoService(db), new TipoVehiculoService(db), new LavaderoInfoService(null!, null!, NullLogger<LavaderoInfoService>.Instance),
            Mock.Of<ICarQueryService>(), NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);

        // 1. New client first contact creates session + interactive doc type outbox
        var lease1 = await SeedInbox(db, account, phone, "ev-1", "Hola", now);
        Assert.True(await flow.ProcessClaimedScopedMessage(account, phone, "ev-1", lease1.Token, lease1.Generation, now));
        var session1 = await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync();
        Assert.Equal(WhatsAppFlowStates.REGISTRO_TIPO_DOCUMENTO, session1.GetValue<string>("CurrentState"));
        var outbox1 = await WhatsAppOutboxPersistence.LoadInteractive(db, account, "ev-1", 0);
        Assert.NotNull(outbox1);
        Assert.Contains("DNI", outbox1.InteractivePayloadJson);

        // Clear barrier helper
        var convRef = db.Collection("whatsapp_inbox_conversations").Document(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{account.Length}:{account}{phone.Length}:{phone}"))));

        // 2. Unsupported image message completes inbox without outbox or session write
        await convRef.UpdateAsync("Barrier", FieldValue.Delete);
        var imgMsg = new JsonObject { ["from"] = phone, ["id"] = "ev-2", ["timestamp"] = "2", ["type"] = "image" };
        await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, "ev-2", imgMsg.ToJsonString());
        var lease2 = (await WhatsAppWebhookInbox.ClaimScoped(db, account, phone, "ev-2", now, now.AddMinutes(1)))!;
        Assert.True(await flow.ProcessClaimedScopedMessage(account, phone, "ev-2", lease2.Token, lease2.Generation, now));
        Assert.Null(await WhatsAppOutboxPersistence.Load(db, account, "ev-2", 0));

        // 3. Primary-owner unlink rejection replies cleanly without deadlock
        await db.Collection("clientes").Document("p").SetAsync(new Cliente { Id = "p", TipoDocumento = "DNI", NumeroDocumento = "1", Nombre = "P", Apellido = "Q", Telefono = "1112345678", Email = "p@x.com", Estado = "Activo", VehiculosIds = new() { "v" } });
        await db.Collection("vehiculos").Document("v").SetAsync(new Vehiculo { Id = "v", Patente = "ABC123", TipoVehiculo = "Auto", Marca = "Ford", Modelo = "Ka", Color = "Rojo", Estado = "Activo", ClienteId = "p", ClientesIds = new() { "p", "s" } });
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["ClienteId"] = "p",
            ["CurrentState"] = WhatsAppFlowStates.CONFIRMAR_ELIMINAR_VEHICULO,
            ["TemporaryData"] = new Dictionary<string, string> { ["vehiculo_modificar_id"] = "v" }
        });
        var lease3 = await SeedInbox(db, account, phone, "ev-3", "SÍ", now);
        Assert.True(await flow.ProcessClaimedScopedMessage(account, phone, "ev-3", lease3.Token, lease3.Generation, now));
        var outbox3 = await WhatsAppOutboxPersistence.Load(db, account, "ev-3", 0);
        Assert.NotNull(outbox3);
        Assert.Contains("No se pudo desvincular", outbox3.Text);

        // 4. MENU reset transitions existing client back to MENU_CLIENTE_AUTENTICADO
        await convRef.UpdateAsync("Barrier", FieldValue.Delete);
        var lease4 = await SeedInbox(db, account, phone, "ev-4", "MENU", now);
        Assert.True(await flow.ProcessClaimedScopedMessage(account, phone, "ev-4", lease4.Token, lease4.Generation, now));
        var session4 = await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync();
        Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, session4.GetValue<string>("CurrentState"));
        Assert.Equal(0, handler.Calls);
    }
}
