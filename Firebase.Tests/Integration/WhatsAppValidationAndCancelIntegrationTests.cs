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

public class WhatsAppValidationAndCancelIntegrationTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<string> Payloads { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Payloads.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private static FirestoreDb CreateDb(string prefix) =>
        new FirestoreDbBuilder { ProjectId = $"demo-{prefix}-" + Guid.NewGuid().ToString("N")[..12], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();

    private static (WhatsAppFlowService Flow, WhatsAppSessionService Sessions, MetaWhatsAppService Meta, CaptureHandler Handler) CreateFlow(FirestoreDb db)
    {
        var handler = new CaptureHandler();
        var meta = new MetaWhatsAppService(
            new HttpClient(handler),
            Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "acct-1" }),
            NullLogger<MetaWhatsAppService>.Instance);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var flow = new WhatsAppFlowService(
            sessions,
            meta,
            new ClienteService(db),
            new VehiculoService(db),
            new TipoDocumentoService(db),
            new TipoVehiculoService(db),
            new LavaderoInfoService(null!, null!, NullLogger<LavaderoInfoService>.Instance),
            Mock.Of<ICarQueryService>(),
            NullLogger<WhatsAppFlowService>.Instance,
            new TurnoConsultaService(db),
            db);
        return (flow, sessions, meta, handler);
    }

    private static async Task<string> DispatchTextAsync(
        FirestoreDb db, WhatsAppFlowService flow, MetaWhatsAppService meta, CaptureHandler handler,
        string account, string phone, string eventId, string text, DateTime now)
    {
        var raw = new JsonObject
        {
            ["from"] = phone,
            ["id"] = eventId,
            ["timestamp"] = "1",
            ["type"] = "text",
            ["text"] = new JsonObject { ["body"] = text }
        }.ToJsonString();
        await WhatsAppWebhookInbox.RegisterScoped(db, account, phone, eventId, raw);
        var beforeCount = handler.Payloads.Count;
        var worker = new WhatsAppDurableWorker(db, flow, meta, NullLogger<WhatsAppDurableWorker>.Instance, () => now, TimeSpan.FromMinutes(2));
        await worker.RunCycleAsync();
        return handler.Payloads.Skip(beforeCount).Last(p => !p.Contains("\"status\":\"read\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Juan", true)]
    [InlineData("María José", true)]
    [InlineData("Raúl Güemes", true)]
    [InlineData("Ana 😊", false)]
    [InlineData("   ", false)]
    [InlineData("Juan  Carlos", false)]
    [InlineData("Juan\nCarlos", false)]
    [InlineData("Juan123", false)]
    [InlineData("Juan!", false)]
    [InlineData("Jo", false)]
    [InlineData("cancelar", false)]
    public void StrictNameValidationRejectsEmojisControlCharsAndWeirdSymbols(string input, bool expected)
    {
        Assert.Equal(expected, WhatsAppFlowService.EsTextoValido(input));
    }

    [Theory]
    [InlineData("Rojo", true)]
    [InlineData("Gris Plata", true)]
    [InlineData("Azul Eléctrico", true)]
    [InlineData("Rojo 🔴", false)]
    [InlineData("Rojo123", false)]
    [InlineData("Rojo!", false)]
    [InlineData("   ", false)]
    [InlineData("Gris  Plata", false)]
    public void StrictColorValidationRejectsEmojisNumbersAndSymbols(string input, bool expected)
    {
        Assert.Equal(expected, WhatsAppFlowService.EsColorVehiculoValido(input));
    }

    [Theory]
    [InlineData("Toyota", true)]
    [InlineData("Mercedes-Benz", true)]
    [InlineData("Toyota 🚗", false)]
    [InlineData("Toyota$", false)]
    [InlineData("   ", false)]
    public void StrictBrandValidationRejectsEmojisAndWeirdSymbols(string input, bool expected)
    {
        Assert.Equal(expected, WhatsAppFlowService.EsMarcaVehiculoValida(input));
    }

    [Theory]
    [InlineData("Corolla", true)]
    [InlineData("208", true)]
    [InlineData("C-HR", true)]
    [InlineData("Corolla 2.0", true)]
    [InlineData("208 🔥", false)]
    [InlineData("208!", false)]
    [InlineData("   ", false)]
    public void StrictModelValidationRejectsEmojisAndWeirdSymbols(string input, bool expected)
    {
        Assert.Equal(expected, WhatsAppFlowService.EsModeloVehiculoValido(input));
    }

    [Theory]
    [InlineData("12345678", "nnnnnnnn", true)]
    [InlineData("1234567", "nnnnnnnn", false)]
    [InlineData("1234567A", "nnnnnnnn", false)]
    [InlineData("ABC123456", "lllnnnnnn", true)]
    [InlineData("123456789", "lllnnnnnn", false)]
    [InlineData("20-12345678-9", "nn-nnnnnnnn-n", true)]
    [InlineData("20123456789", "nn-nnnnnnnn-n", false)]
    public void DocumentFormatValidationMatchesTipoDocumentoPattern(string value, string format, bool expected)
    {
        Assert.Equal(expected, WhatsAppFlowService.EsDocumentoValido(value, format));
    }

    [LocalFirestoreFact]
    public async Task ScopedVehicleColorEditRejectsEmojiAndSupportsCancelWithoutMutating()
    {
        var db = CreateDb("val-color");
        const string account = "acct-1", phone = "5491112345678";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        await db.Collection("clientes").Document("c1").SetAsync(new Cliente
        {
            Id = "c1", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez",
            Telefono = "1112345678", Email = "ana@example.invalid", Estado = "Activo", VehiculosIds = new List<string> { "v1" }
        });
        await db.Collection("vehiculos").Document("v1").SetAsync(new Vehiculo
        {
            Id = "v1", Patente = "ABC123", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco",
            ClienteId = "c1", ClientesIds = new List<string> { "c1" }, Estado = "Activo"
        });

        var (flow, sessions, meta, handler) = CreateFlow(db);
        await sessions.GetOrCreateSession(phone);
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["ClienteId"] = "c1",
            ["CurrentState"] = WhatsAppFlowStates.MODIFICAR_VEHICULO_COLOR,
            ["TemporaryData"] = new Dictionary<string, string> { ["vehiculo_modificar_id"] = "v1", ["total_vehiculos"] = "1" }
        });

        var emojiReply = await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-1", "Rojo 🔴", now);
        using var emojiDoc = JsonDocument.Parse(emojiReply);
        var emojiBody = emojiDoc.RootElement.GetProperty("interactive").GetProperty("body").GetProperty("text").GetString()!;
        Assert.Contains("sin emojis", emojiBody);
        Assert.Equal("Blanco", (await db.Collection("vehiculos").Document("v1").GetSnapshotAsync()).GetValue<string>("Color"));
        Assert.Equal(WhatsAppFlowStates.MODIFICAR_VEHICULO_COLOR, (await sessions.GetOrCreateSession(phone)).CurrentState);

        var cancelReply = await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-2", "cancelar_operacion", now);
        using var cancelDoc = JsonDocument.Parse(cancelReply);
        Assert.Equal("list", cancelDoc.RootElement.GetProperty("interactive").GetProperty("type").GetString());
        Assert.Contains("cancelada", cancelDoc.RootElement.GetProperty("interactive").GetProperty("body").GetProperty("text").GetString()!);
        var afterSession = await sessions.GetOrCreateSession(phone);
        Assert.Equal(WhatsAppFlowStates.MENU_VEHICULOS, afterSession.CurrentState);
        Assert.False(afterSession.TemporaryData.ContainsKey("vehiculo_modificar_id"));
    }

    [LocalFirestoreFact]
    public async Task RegistrationShowsTipoDocumentoListWithFormatsAndValidatesAgainstSelectedFormat()
    {
        var db = CreateDb("val-doc");
        const string account = "acct-1", phone = "5491112345678";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        await db.Collection("configuracion").Document("lavadero").SetAsync(new { NombreLavadero = "AutoClean" });
        await db.Collection("tiposDocumento").Document("dni").SetAsync(new { Nombre = "DNI", Formato = "nnnnnnnn", Estado = "Activo" });
        await db.Collection("tiposDocumento").Document("pas").SetAsync(new { Nombre = "Pasaporte", Formato = "lllnnnnnn", Estado = "Activo" });

        var (flow, sessions, meta, handler) = CreateFlow(db);

        var startPayload = await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-1", "Hola", now);
        using var startDoc = JsonDocument.Parse(startPayload);
        Assert.Equal("list", startDoc.RootElement.GetProperty("interactive").GetProperty("type").GetString());
        var rows = startDoc.RootElement.GetProperty("interactive").GetProperty("action").GetProperty("sections")[0].GetProperty("rows");
        Assert.Contains(rows.EnumerateArray(), r => r.GetProperty("title").GetString() == "Pasaporte" && r.GetProperty("description").GetString()!.Contains("lllnnnnnn"));

        var selectPayload = await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-2", "Pasaporte", now);
        using var selectDoc = JsonDocument.Parse(selectPayload);
        var selectBody = selectDoc.RootElement.GetProperty("interactive").GetProperty("body").GetProperty("text").GetString()!;
        Assert.Contains("lllnnnnnn", selectBody);
        Assert.Contains("ABC123456", selectBody);

        var invalidDocPayload = await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-3", "12345678", now);
        using var invalidDoc = JsonDocument.Parse(invalidDocPayload);
        Assert.Contains("lllnnnnnn", invalidDoc.RootElement.GetProperty("interactive").GetProperty("body").GetProperty("text").GetString()!);
        Assert.Equal(WhatsAppFlowStates.REGISTRO_NUM_DOCUMENTO, (await sessions.GetOrCreateSession(phone)).CurrentState);

        await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-4", "abc123456", now);
        var session = await sessions.GetOrCreateSession(phone);
        Assert.Equal(WhatsAppFlowStates.REGISTRO_NOMBRE, session.CurrentState);
        Assert.Equal("ABC123456", session.TemporaryData["NumeroDocumento"]);
    }

    [LocalFirestoreFact]
    public async Task CancelWorksInAssociationAndClientEditAndReiniciarIsRemoved()
    {
        var db = CreateDb("val-cancel");
        const string account = "acct-1", phone = "5491112345678";
        var now = new DateTime(2030, 1, 8, 12, 0, 0, DateTimeKind.Utc);
        await db.Collection("clientes").Document("c1").SetAsync(new Cliente
        {
            Id = "c1", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez",
            Telefono = "1112345678", Email = "ana@example.invalid", Estado = "Activo"
        });

        var (flow, sessions, meta, handler) = CreateFlow(db);
        await sessions.GetOrCreateSession(phone);
        await db.Collection("whatsapp_sessions").Document(phone).UpdateAsync(new Dictionary<string, object>
        {
            ["ClienteId"] = "c1",
            ["CurrentState"] = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO
        });

        var helpPayload = await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-1", "ayuda", now);
        Assert.DoesNotContain("REINICIAR", helpPayload);
        Assert.Contains("CANCELAR", helpPayload);

        // Return to client menu via button
        await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-2", "menu_principal", now);
        await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-3", "vehiculos", now);

        // Enter vehicle association, send REINICIAR (treated as invalid plate, not reset), then cancel
        var assocPrompt = await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-4", "asociar_vehiculo", now);
        Assert.Contains("cancelar_operacion", assocPrompt);

        await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-5", "REINICIAR", now);
        Assert.Equal(WhatsAppFlowStates.ASOCIAR_VEHICULO_PATENTE, (await sessions.GetOrCreateSession(phone)).CurrentState);

        var cancelAssoc = await DispatchTextAsync(db, flow, meta, handler, account, phone, "ev-6", "cancelar", now);
        using var cancelAssocDoc = JsonDocument.Parse(cancelAssoc);
        Assert.Equal("list", cancelAssocDoc.RootElement.GetProperty("interactive").GetProperty("type").GetString());
        Assert.Equal(WhatsAppFlowStates.MENU_VEHICULOS, (await sessions.GetOrCreateSession(phone)).CurrentState);
    }
}
