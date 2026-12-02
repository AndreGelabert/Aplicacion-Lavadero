using System.Net;
using System.Text.Json;
using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Firebase.Tests.Integration;

public class TurnoAdelantoLavadoFlowIntegrationTests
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
    public async Task OfertaAdelantoAceptadaPorWhatsAppConvierteTurnoEnLavado()
    {
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-adelanto-wash-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = EmulatorDetection.EmulatorOnly
        }.Build();

        const string phone = "5491112345678";
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await sessions.GetOrCreateSession(phone);
        await sessions.AssociateClienteToSession(phone, "owner");

        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10));
        var original = now.AddDays(2);
        var proposed = new DateTime(now.Year, now.Month, now.Day, 15, 0, 0, DateTimeKind.Utc).AddDays(1);

        await db.Collection("clientes").Document("owner").SetAsync(new
        {
            Id = "owner",
            Nombre = "Ana",
            Apellido = "Pérez",
            Estado = "Activo",
            Email = "owner@example.invalid"
        });
        await db.Collection("vehiculos").Document("vehicle").SetAsync(new Vehiculo
        {
            Id = "vehicle",
            ClienteId = "owner",
            Patente = "ABC123",
            TipoVehiculo = "Auto",
            Marca = "Test",
            Modelo = "Uno",
            Color = "Blanco"
        });
        await db.Collection("coordinacion").Document("turnos").SetAsync(new { Version = 1L });
        await db.Collection("empleados").Document("one").SetAsync(new { Estado = "Activo", Nombre = "Operador" });
        await db.Collection("configuracion").Document("system_config").SetAsync(new Configuracion
        {
            CapacidadMaximaConcurrente = 1,
            ToleranciaLlegadaTurnosMinutos = 15,
            HorariosOperacion = new()
            {
                ["Lunes"] = "00:00-23:59",
                ["Martes"] = "00:00-23:59",
                ["Miércoles"] = "00:00-23:59",
                ["Jueves"] = "00:00-23:59",
                ["Viernes"] = "00:00-23:59",
                ["Sábado"] = "00:00-23:59",
                ["Domingo"] = "00:00-23:59"
            }
        });
        await db.Collection("turnos").Document("appointment").SetAsync(new Turno
        {
            Id = "appointment",
            ClienteId = "owner",
            Estado = "Pendiente",
            Origen = "web",
            ClaveIdempotencia = "appointment",
            AceptaAdelanto = true,
            InicioUtc = original,
            FinUtc = original.AddMinutes(30),
            PrecioAcordado = 100,
            DesglosePrecio = new() { Version = 1, Subtotal = 100, Total = 100 },
            Vehiculos =
            [
                new()
                {
                    VehiculoId = "vehicle",
                    CantidadEmpleadosRequeridos = 1,
                    Servicios = [new() { ServicioId = "service", Precio = 100, TiempoEstimado = 30 }]
                }
            ],
            RecetaOperativa = new()
            {
                Version = 1,
                Servicios = [new() { ServicioId = "service", Nombre = "Lavado", Tipo = "Lavado" }]
            }
        });

        await new TurnoOfertaPersistence(db).Create(
            new("cascade", "offer", "appointment", now, now.AddMinutes(10), original, proposed));

        var handler = new Handler();
        var meta = new MetaWhatsAppService(
            new HttpClient(handler),
            Options.Create(new WhatsAppSettings { AccessToken = "test", VerifyToken = "test", PhoneNumberId = "123" }),
            NullLogger<MetaWhatsAppService>.Instance);
        var flow = new WhatsAppFlowService(
            sessions, meta, null!, null!, null!, null!, null!, null!,
            NullLogger<WhatsAppFlowService>.Instance, new TurnoConsultaService(db), db);

        await flow.ProcessMessage(phone, "ofertas_turno");
        using var list = JsonDocument.Parse(handler.Messages.Last());
        var choice = list.RootElement.GetProperty("interactive")
            .GetProperty("action")
            .GetProperty("sections")[0]
            .GetProperty("rows")[0]
            .GetProperty("id")
            .GetString()!;

        await flow.ProcessMessage(phone, choice);
        await flow.ProcessMessage(phone, "SI");

        var offerSnap = await db.Collection("turno_ofertas").Document("offer").GetSnapshotAsync();
        Assert.Equal("Aceptada", offerSnap.GetValue<string>("Estado"));

        var turnAfterOffer = (await db.Collection("turnos").Document("appointment").GetSnapshotAsync()).ConvertTo<Turno>();
        Assert.Equal(proposed, turnAfterOffer.InicioUtc);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var servicioService = new ServicioService(db);
        var lavadoService = new LavadoService(
            db,
            servicioService,
            new PaqueteServicioService(db, servicioService, cache),
            new PersonalService(db),
            new ConfiguracionService(db, cache));

        var lavadoId = await lavadoService.ConvertirTurnoEnLavado("appointment", null, () => proposed.AddMinutes(5));
        Assert.False(string.IsNullOrWhiteSpace(lavadoId));

        var turnAfterStartSnap = await db.Collection("turnos").Document("appointment").GetSnapshotAsync();
        Assert.Equal("EnProceso", turnAfterStartSnap.GetValue<string>("Estado"));
        Assert.Equal(lavadoId, turnAfterStartSnap.GetValue<string>("LavadoId"));

        var lavadoSnap = await db.Collection("lavados").Document(lavadoId).GetSnapshotAsync();
        Assert.True(lavadoSnap.Exists);
        Assert.Equal("appointment", lavadoSnap.GetValue<string>("TurnoId"));
    }
}
