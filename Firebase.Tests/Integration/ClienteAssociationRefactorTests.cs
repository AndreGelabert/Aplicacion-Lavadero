using System.Security.Claims;
using System.Text.Json;
using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Firebase.Tests.Integration;

public class ClienteAssociationRefactorTests
{
    private static FirestoreDb Database() => new FirestoreDbBuilder { ProjectId = "demo-lava-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
    private static Cliente Client(string document, string state = "Activo") => new() { Id = "", TipoDocumento = "DNI", NumeroDocumento = document, Nombre = "Ana", Apellido = "Perez", Telefono = "1234567890", Email = "test@example.invalid", Estado = state };
    private static Vehiculo Vehicle(string plate, string owner, params string[] associated) => new() { Id = "", Patente = plate, Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Auto", Estado = "Activo", ClienteId = owner, ClientesIds = associated.ToList(), ClaveAsociacionHash = "key" };
    private static DefaultHttpContext Context(params string[] permissions) => new() { User = new ClaimsPrincipal(new ClaimsIdentity(permissions.Select(p => new Claim("permiso", p)).Append(new Claim(ClaimTypes.NameIdentifier, "test")), "test")) };
    private static ClienteController Controller(FirestoreDb db, DefaultHttpContext context)
    {
        var clients = new ClienteService(db); var vehicles = new VehiculoService(db); var audit = new AuditService(db);
        return new ClienteController(clients, new TipoDocumentoService(db), vehicles, audit, NullLogger<ClienteController>.Instance, new ClienteLifecycleService(clients, vehicles, audit), new ClienteVehicleService(clients, vehicles, audit)) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    [Fact]
    public void PreparedClientUpdateConstructorIsPrivate()
    {
        var constructors = typeof(ClienteService.PreparedClientUpdate).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        Assert.True(Assert.Single(constructors).IsPrivate);
    }

    [LocalFirestoreFact]
    public async Task ClientUpdateWrapperPreservesFieldsAndRejectsInvalidInputs()
    {
        var db = Database(); var service = new ClienteService(db); var client = Client("12345678");
        client.Id = "client"; client.TipoDocumento = "Otro"; client.Nombre = "Maria"; client.Apellido = "Lopez";
        client.Telefono = "1234567891"; client.Email = "maria@example.invalid"; client.Estado = "Inactivo";
        client.VehiculosIds = new() { "car", "car2" };
        var reference = db.Collection("clientes").Document(client.Id);
        await reference.SetAsync(client); await reference.UpdateAsync("unknown", "old");
        await service.ActualizarCliente(client);
        var snapshot = await reference.GetSnapshotAsync();
        Assert.False(snapshot.ContainsField("unknown")); Assert.True(client.NotificarPorEmail); Assert.Null(client.NotificarPorWhatsApp);
        Assert.Equal(JsonSerializer.Serialize(client), JsonSerializer.Serialize(snapshot.ConvertTo<Cliente>()));
        var before = JsonSerializer.Serialize(snapshot.ToDictionary());
        foreach (var id in new[] { "", "bad/id" })
        {
            var invalid = Client("87654321"); invalid.Id = id;
            await Assert.ThrowsAnyAsync<Exception>(() => service.ActualizarCliente(invalid));
            Assert.Null(invalid.NotificarPorEmail); Assert.Null(invalid.NotificarPorWhatsApp);
            Assert.Equal(before, JsonSerializer.Serialize((await reference.GetSnapshotAsync()).ToDictionary()));
            Assert.Single((await db.Collection("clientes").GetSnapshotAsync()).Documents);
        }
        var rejected = Client("87654321"); rejected.Id = client.Id; rejected.NotificarPorWhatsApp = false; rejected.NotificarPorEmail = false;
        await Assert.ThrowsAsync<System.ComponentModel.DataAnnotations.ValidationException>(() => service.ActualizarCliente(rejected));
        Assert.False(rejected.NotificarPorWhatsApp); Assert.False(rejected.NotificarPorEmail);
        Assert.Equal(before, JsonSerializer.Serialize((await reference.GetSnapshotAsync()).ToDictionary()));
    }

    [LocalFirestoreFact]
    public async Task ClientUpdateStagesSnapshotAtomically()
    {
        var db = Database(); var service = new ClienteService(db); var client = Client("12345678");
        client.Id = "client"; client.VehiculosIds.Add("car");
        var reference = db.Collection("clientes").Document(client.Id);
        await reference.SetAsync(client);
        await reference.UpdateAsync("unknown", "old");
        client.Nombre = "Changed";
        var inputs = service.CreateClientUpdateInputs(client);
        client.Nombre = "Later"; client.VehiculosIds.Add("later"); client.Id = "other";
        async Task Run(bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var plan = service.BindClientUpdate(tx, inputs);
            await db.RunTransactionAsync(async foreign => { Assert.Throws<InvalidOperationException>(() => service.StageClientUpdate(foreign, plan)); await Task.CompletedTask; return true; });
            service.StageClientUpdate(tx, plan);
            Assert.Throws<InvalidOperationException>(() => service.StageClientUpdate(tx, plan));
            tx.Create(db.Collection("syntheticEffects").Document("effect"), new Dictionary<string, object> { ["value"] = true });
            if (abort) throw new InvalidOperationException("abort");
            return true;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(true));
        Assert.Equal("Ana", (await reference.GetSnapshotAsync()).GetValue<string>("Nombre"));
        Assert.False((await db.Collection("syntheticEffects").Document("effect").GetSnapshotAsync()).Exists);
        await Run(false);
        var stored = await reference.GetSnapshotAsync();
        Assert.Equal("Changed", stored.GetValue<string>("Nombre")); Assert.False(stored.ContainsField("unknown"));
        var result = stored.ConvertTo<Cliente>(); Assert.Equal(new[] { "car" }, result.VehiculosIds);
        Assert.True(result.NotificarPorEmail); Assert.Null(result.NotificarPorWhatsApp);
        Assert.True((await db.Collection("syntheticEffects").Document("effect").GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task ClientUpdateSessionAndResponseShareTransaction()
    {
        const string phone = "5491112345678";
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var db = Database(); var clients = new ClienteService(db);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var client = Client("11111111"); client.Id = "client"; client.VehiculosIds.Add("car");
        var clientRef = db.Collection("clientes").Document(client.Id); await clientRef.SetAsync(client);
        client.Nombre = "Edited"; client.Telefono = "1234567891"; client.Email = "edited@example.invalid";
        var inputs = clients.CreateClientUpdateInputs(client); var original = JsonSerializer.Serialize(client);
        client.Nombre = "Later"; var later = JsonSerializer.Serialize(client);
        var initial = await sessions.GetOrCreateSession(phone);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", now, now.AddMinutes(1)))!;
        var session = db.Collection("whatsapp_sessions").Document(phone);
        var beforeClient = await clientRef.GetSnapshotAsync(); var beforeSession = await session.GetSnapshotAsync();
        var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var calls = 0; var stages = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        async Task<bool> Run(long revision, bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var transition = await sessions.ReadStateUpdate(tx, phone, initial.IncarnationId, revision, "edited");
            var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, now, "reply");
            if (transition == null || response == null) return false;
            var plan = clients.BindClientUpdate(tx, inputs);
            stages++; clients.StageClientUpdate(tx, plan);
            sessions.StageStateUpdate(tx, transition);
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            if (abort) throw new InvalidOperationException("abort");
            return true;
        });
        async Task Unchanged()
        {
            Assert.Equal(beforeClient.UpdateTime, (await clientRef.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(beforeSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
            foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
            Assert.Equal(later, JsonSerializer.Serialize(client)); Assert.Equal(0, calls);
        }
        Assert.False(await Run(1, false)); Assert.Equal(0, stages); await Unchanged();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(0, true)); Assert.Equal(1, stages); await Unchanged();
        Assert.True(await Run(0, false)); Assert.Equal(2, stages);
        var stored = (await clientRef.GetSnapshotAsync()).ConvertTo<Cliente>();
        var expected = JsonSerializer.Deserialize<Cliente>(original)!; expected.NotificarPorEmail = true;
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(stored));
        Assert.Equal(later, JsonSerializer.Serialize(client));
        var afterSession = await session.GetSnapshotAsync(); Assert.Equal("edited", afterSession.GetValue<string>("CurrentState")); Assert.Equal(1L, afterSession.GetValue<long>("Revision"));
        Assert.Equal("Completed", (await Assert.Single(messages, x => x.GetValue<string>("Id") == "one").Reference.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        var committed = await clientRef.GetSnapshotAsync();
        Assert.False(await Run(1, false)); Assert.Equal(2, stages);
        Assert.Equal(committed.UpdateTime, (await clientRef.GetSnapshotAsync()).UpdateTime);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
        Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task AssociatedRegistrationSessionAndResponseShareTransaction()
    {
        foreach (var orphan in new[] { false, true })
        {
            const string phone = "5491112345678";
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var db = Database(); var clients = new ClienteService(db);
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var client = Client("11111111"); var car = Vehicle("AB123CD", "owner", "owner"); car.Id = "car";
            if (orphan) { car.Estado = "Inactivo"; car.ClienteId = ""; car.ClientesIds.Clear(); car.ClaveAsociacionHash = ""; }
            var vehicle = db.Collection("vehiculos").Document(car.Id); await vehicle.SetAsync(car);
            var inputs = clients.CreateAssociatedRegistrationInputs(client, car.Id, orphan ? "fresh" : "KEY", orphan)!;
            var initial = await sessions.GetOrCreateSession(phone);
            Assert.True(await sessions.TryTransition(phone, initial.IncarnationId, 0, "INICIO", null, "confirm", "choice"));
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", now, now.AddMinutes(1)))!;
            var session = db.Collection("whatsapp_sessions").Document(phone); var before = await session.GetSnapshotAsync();
            var beforeVehicle = await vehicle.GetSnapshotAsync();
            var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
            var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
            var calls = 0;
            var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
            async Task<bool> Run(long revision, bool abort) => await db.RunTransactionAsync(async tx =>
            {
                Assert.Equal(0, calls);
                var registration = await clients.ReadAssociatedRegistration(tx, inputs);
                var transition = await sessions.ReadClientAssociation(tx, phone, initial.IncarnationId, revision, inputs.ClientId);
                var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, now, "reply");
                if (registration == null || transition == null || response == null) return false;
                clients.StageAssociatedRegistration(tx, registration);
                sessions.StageClientAssociation(tx, transition);
                WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
                if (abort) throw new InvalidOperationException("abort");
                return true;
            });
            async Task Unchanged()
            {
                Assert.Empty((await db.Collection("clientes").GetSnapshotAsync()).Documents);
                Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
                Assert.Equal(beforeVehicle.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime);
                Assert.Equal(before.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
                foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
                Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
                Assert.Equal("", client.Id); Assert.Empty(client.VehiculosIds); Assert.Equal(0, calls);
            }
            Assert.False(await Run(0, false)); await Unchanged();
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(1, true)); await Unchanged();
            Assert.True(await Run(1, false));
            var stored = Assert.Single((await db.Collection("clientes").GetSnapshotAsync()).Documents).ConvertTo<Cliente>();
            var linked = (await vehicle.GetSnapshotAsync()).ConvertTo<Vehiculo>();
            Assert.Equal(inputs.ClientId, stored.Id); Assert.Equal(new[] { car.Id }, stored.VehiculosIds);
            Assert.Equal(orphan ? stored.Id : "owner", linked.ClienteId);
            Assert.Equal(orphan ? new[] { stored.Id } : new[] { "owner", stored.Id }, linked.ClientesIds);
            Assert.Equal(orphan ? "fresh" : "key", linked.ClaveAsociacionHash); Assert.Equal("Activo", linked.Estado);
            var after = await session.GetSnapshotAsync(); Assert.Equal(stored.Id, after.GetValue<string>("ClienteId"));
            Assert.Equal("MENU_CLIENTE_AUTENTICADO", after.GetValue<string>("CurrentState")); Assert.Equal  (2L, after.GetValue<long>("Revision"));
            Assert.Equal("Completed", (await Assert.Single(messages, x => x.GetValue<string>("Id") == "one").Reference.GetSnapshotAsync()).GetValue<string>("State"));
            Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
            Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
            Assert.Null(await db.RunTransactionAsync(tx => WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, now, "reply")));
            Assert.False(await Run(1, false)); Assert.Single((await db.Collection("clientes").GetSnapshotAsync()).Documents);
            Assert.Equal("", client.Id); Assert.Empty(client.VehiculosIds);
            Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
            Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
            Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
            Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
        }
    }

    [LocalFirestoreFact]
    public async Task AssociatedRegistrationStagesAtomicallyAndOnlyOnce()
    {
        var db = Database(); var service = new ClienteService(db); var client = Client("12345678");
        var car = Vehicle("AB123CD", "owner", "owner"); car.Id = "car";
        var reference = db.Collection("vehiculos").Document(car.Id); await reference.SetAsync(car);
        var inputs = service.CreateAssociatedRegistrationInputs(client, car.Id, "KEY", false)!;
        Assert.NotEmpty(inputs.ClientId);
        async Task Run(bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var plan = await service.ReadAssociatedRegistration(tx, inputs); Assert.NotNull(plan);
            await db.RunTransactionAsync(async foreign => { Assert.Throws<InvalidOperationException>(() => service.StageAssociatedRegistration(foreign, plan)); await Task.CompletedTask; return true; });
            service.StageAssociatedRegistration(tx, plan);
            Assert.Throws<InvalidOperationException>(() => service.StageAssociatedRegistration(tx, plan));
            tx.Create(db.Collection("syntheticEffects").Document("effect"), new Dictionary<string, object> { ["value"] = true });
            if (abort) throw new InvalidOperationException("abort");
            return true;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(true));
        Assert.Empty((await db.Collection("clientes").GetSnapshotAsync()).Documents);
        Assert.False((await db.Collection("syntheticEffects").Document("effect").GetSnapshotAsync()).Exists);
        Assert.Equal(car.ClientesIds, (await reference.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds);
        Assert.Equal("", client.Id); Assert.Empty(client.VehiculosIds);
        await Run(false);
        var stored = Assert.Single((await db.Collection("clientes").GetSnapshotAsync()).Documents).ConvertTo<Cliente>();
        Assert.Equal(inputs.ClientId, stored.Id); Assert.Equal(new[] { car.Id }, stored.VehiculosIds);
        Assert.Equal(new[] { "owner", stored.Id }, (await reference.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds);
        Assert.True((await db.Collection("syntheticEffects").Document("effect").GetSnapshotAsync()).Exists);
        Assert.Equal("", client.Id); Assert.Empty(client.VehiculosIds);
    }

    [LocalFirestoreFact]
    public async Task AssociatedWrapperPreservesKeyAndOrphanGuards()
    {
        var db = Database(); var service = new ClienteService(db); var car = Vehicle("AB123CD", "owner", "owner"); car.Id = "car";
        var reference = db.Collection("vehiculos").Document(car.Id); await reference.SetAsync(car);
        var rejected = Client("11111111");
        Assert.False(await service.CrearClienteYVincular(rejected, car.Id, "bad", false));
        Assert.Equal("", rejected.Id); Assert.Empty(rejected.VehiculosIds);
        Assert.False(await service.CrearClienteYVincular(rejected, car.Id, "fresh", true));
        Assert.Empty((await db.Collection("clientes").GetSnapshotAsync()).Documents);
        Assert.Equal(car.ClientesIds, (await reference.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds);
        var linked = Client("22222222"); Assert.True(await service.CrearClienteYVincular(linked, car.Id, "KEY", false));
        Assert.NotEmpty(linked.Id); Assert.Equal(new[] { car.Id }, linked.VehiculosIds);
        var linkedId = linked.Id; var storedLinked = (await db.Collection("clientes").Document(linkedId).GetSnapshotAsync()).ConvertTo<Cliente>();
        Assert.Equal(linkedId, storedLinked.Id); Assert.Equal(new[] { car.Id }, storedLinked.VehiculosIds);
        Assert.Equal(new[] { "owner", linkedId }, (await reference.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds); Assert.Equal(linkedId, linked.Id);
        car.Id = "orphan"; car.Estado = "Inactivo"; car.ClienteId = ""; car.ClientesIds.Clear(); car.ClaveAsociacionHash = "";
        await db.Collection("vehiculos").Document(car.Id).SetAsync(car);
        var owner = Client("33333333"); Assert.True(await service.CrearClienteYVincular(owner, car.Id, "fresh", true));
        var claimed = (await db.Collection("vehiculos").Document(car.Id).GetSnapshotAsync()).ConvertTo<Vehiculo>();
        Assert.Equal(owner.Id, claimed.ClienteId); Assert.Equal(new[] { owner.Id }, claimed.ClientesIds); Assert.Equal("fresh", claimed.ClaveAsociacionHash); Assert.Equal("Activo", claimed.Estado);
    }

    [LocalFirestoreFact]
    public async Task AssociatedWrapperRejectsGuardsWithoutPublishingOrPersisting()
    {
        foreach (var scenario in new[] { "blank-id", "missing", "inactive", "wrong-key", "empty-key", "owned-orphan", "orphan-empty-key" })
        {
            var db = Database(); var service = new ClienteService(db); var car = Vehicle("AB123CD", "owner", "owner"); car.Id = "car";
            if (scenario == "inactive") car.Estado = "Inactivo";
            if (scenario == "orphan-empty-key") { car.Estado = "Inactivo"; car.ClienteId = ""; car.ClientesIds.Clear(); }
            var reference = db.Collection("vehiculos").Document(car.Id); await reference.SetAsync(car);
            var existing = Client("99999999"); existing.Id = "existing"; await db.Collection("clientes").Document(existing.Id).SetAsync(existing);
            var beforeCar = JsonSerializer.Serialize((await reference.GetSnapshotAsync()).ToDictionary());
            var beforeStored = JsonSerializer.Serialize((await db.Collection("clientes").Document(existing.Id).GetSnapshotAsync()).ToDictionary());
            var client = Client("11111111"); client.Id = "original"; client.VehiculosIds.Add("previous");
            var beforeClient = JsonSerializer.Serialize(client);
            var vehicleId = scenario == "blank-id" ? " " : scenario == "missing" ? "missing" : car.Id;
            var hash = scenario == "wrong-key" ? "bad" : scenario == "empty-key" || scenario == "orphan-empty-key" ? "" : "key";
            Assert.False(await service.CrearClienteYVincular(client, vehicleId, hash, scenario == "owned-orphan" || scenario == "orphan-empty-key"));
            Assert.Equal(beforeClient, JsonSerializer.Serialize(client));
            Assert.Equal(beforeCar, JsonSerializer.Serialize((await reference.GetSnapshotAsync()).ToDictionary()));
            Assert.Equal(beforeStored, JsonSerializer.Serialize((await db.Collection("clientes").Document(existing.Id).GetSnapshotAsync()).ToDictionary()));
            Assert.Single((await db.Collection("clientes").GetSnapshotAsync()).Documents);
        }
    }

    [LocalFirestoreFact]
    public async Task AssociatedWrapperExceptionDoesNotPublishOrPersist()
    {
        var db = Database(); var service = new ClienteService(db); var reference = db.Collection("vehiculos").Document("bad");
        await reference.SetAsync(new Dictionary<string, object> { ["ClientesIds"] = 123, ["Estado"] = "Activo" });
        var existing = Client("99999999"); existing.Id = "existing"; await db.Collection("clientes").Document(existing.Id).SetAsync(existing);
        var beforeCar = JsonSerializer.Serialize((await reference.GetSnapshotAsync()).ToDictionary());
        var beforeStored = JsonSerializer.Serialize((await db.Collection("clientes").Document(existing.Id).GetSnapshotAsync()).ToDictionary());
        var client = Client("11111111"); client.Id = "original"; client.VehiculosIds.Add("previous"); var beforeClient = JsonSerializer.Serialize(client);
        await Assert.ThrowsAnyAsync<Exception>(() => service.CrearClienteYVincular(client, "bad", "key", false));
        Assert.Equal(beforeClient, JsonSerializer.Serialize(client));
        Assert.Equal(beforeCar, JsonSerializer.Serialize((await reference.GetSnapshotAsync()).ToDictionary()));
        Assert.Equal(beforeStored, JsonSerializer.Serialize((await db.Collection("clientes").Document(existing.Id).GetSnapshotAsync()).ToDictionary()));
        Assert.Single((await db.Collection("clientes").GetSnapshotAsync()).Documents);
    }

    [Fact]
    public async Task VehicleQueryRequiresBothPermissionsBeforeAccessingServices()
    {
        foreach (var permissions in new[] { Array.Empty<string>(), new[] { "Clientes.Consultar" }, new[] { "Vehiculos.Consultar" } })
        {
            var controller = new ClienteController(null!, null!, null!, null!, NullLogger<ClienteController>.Instance, null!, null!) { ControllerContext = new ControllerContext { HttpContext = Context(permissions) } };
            Assert.IsType<ForbidResult>(await controller.GetVehiculosCliente("any"));
        }
    }

    [LocalFirestoreFact]
    public async Task VehicleQueryReportsCurrentListAndPrincipalOwnerRules()
    {
        var db = Database(); var clients = new ClienteService(db); var vehicles = new VehiculoService(db);
        var target = Client("11111111"); var active = Client("22222222"); var active2 = Client("33333333"); var inactive = Client("44444444", "Inactivo");
        foreach (var client in new[] { target, active, active2, inactive }) await clients.CrearCliente(client);
        var principal = Vehicle("AB101CD", active.Id, target.Id, inactive.Id);
        var list = Vehicle("AB102CD", active.Id, target.Id, active2.Id, inactive.Id);
        var titular = Vehicle("AB103CD", target.Id, target.Id, inactive.Id, "missing");
        var exclusive = Vehicle("AB104CD", target.Id);
        foreach (var vehicle in new[] { principal, list, titular, exclusive }) await vehicles.CrearVehiculo(vehicle);
        var controller = Controller(db, Context("Clientes.Consultar", "Vehiculos.Consultar"));
        var payload = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(await controller.GetVehiculosCliente(target.Id)).Value);
        Assert.True(payload.GetProperty("success").GetBoolean());
        var rows = payload.GetProperty("vehiculos").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString()!);
        Assert.Equal(4, rows.Count);
        void Check(Vehiculo vehicle, bool shared, bool owner, bool others, int count)
        {
            var row = rows[vehicle.Id];
            Assert.Equal(vehicle.Patente, row.GetProperty("patente").GetString()); Assert.Equal(vehicle.Marca, row.GetProperty("marca").GetString());
            Assert.Equal(vehicle.Modelo, row.GetProperty("modelo").GetString()); Assert.Equal(vehicle.Color, row.GetProperty("color").GetString());
            Assert.Equal(vehicle.TipoVehiculo, row.GetProperty("tipoVehiculo").GetString()); Assert.Equal(vehicle.Estado, row.GetProperty("estado").GetString());
            Assert.Equal(shared, row.GetProperty("esCompartido").GetBoolean()); Assert.Equal(owner, row.GetProperty("esTitular").GetBoolean());
            Assert.Equal(others, row.GetProperty("tieneOtrosAsociados").GetBoolean()); Assert.Equal(count, row.GetProperty("cantidadOtrosClientesActivos").GetInt32());
            Assert.Equal(11, row.EnumerateObject().Count());
        }
        Check(principal, true, false, true, 1); // Active principal is fallback when list has no active other.
        Check(list, true, false, true, 1); // Active list member suppresses the distinct active principal.
        Check(titular, false, true, true, 0);
        Check(exclusive, false, true, false, 0);
        var missing = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(await controller.GetVehiculosCliente("missing")).Value);
        Assert.False(missing.GetProperty("success").GetBoolean()); Assert.Equal("Cliente no encontrado", missing.GetProperty("message").GetString());
    }

    [LocalFirestoreFact]
    public async Task UpdateRejectsRemovingSharedPrimaryWithoutChangingPublicState()
    {
        var db = Database(); var clients = new ClienteService(db); var vehicles = new VehiculoService(db); var audit = new AuditService(db);
        var owner = Client("11111111"); var other = Client("22222222"); other.Telefono = "1234567891";
        await clients.CrearCliente(owner); await clients.CrearCliente(other);
        var shared = Vehicle("AB123CD", owner.Id, owner.Id, other.Id); var kept = Vehicle("AB124CD", owner.Id, owner.Id);
        await vehicles.CrearVehiculo(shared); await vehicles.CrearVehiculo(kept);
        owner.VehiculosIds = new() { shared.Id, kept.Id }; other.VehiculosIds = new() { shared.Id };
        await clients.ActualizarCliente(owner); await clients.ActualizarCliente(other);
        var beforeClients = await clients.ObtenerTotalClientes("");
        var beforeVehicles = await vehicles.ObtenerTotalVehiculos("", new(), new(), new());
        var beforeAudit = (await audit.ObtenerRegistros()).Count;
        var edited = Client(owner.NumeroDocumento); edited.Id = owner.Id; edited.Nombre = "Cambiado";
        var context = Context("Clientes.Modificar", "Vehiculos.Crear"); var controller = Controller(db, context);
        await controller.ActualizarClienteAjax(edited, JsonSerializer.Serialize(new[] { new { id = kept.Id, patente = kept.Patente, color = kept.Color, tipoVehiculo = kept.TipoVehiculo } }));
        Assert.Equal("false", context.Response.Headers["X-Form-Valid"].ToString());
        Assert.Equal("No se pudo guardar. Verifique la patente y la clave; para quitar un vehículo compartido del titular, primero los demás deben desvincularse.", Assert.Single(controller.ModelState.Values.SelectMany(v => v.Errors)).ErrorMessage);
        var actualOwner = (await clients.ObtenerCliente(owner.Id))!; var actualOther = (await clients.ObtenerCliente(other.Id))!;
        Assert.Equal(owner.Nombre, actualOwner.Nombre); Assert.Equal(owner.VehiculosIds, actualOwner.VehiculosIds); Assert.Equal(other.VehiculosIds, actualOther.VehiculosIds);
        foreach (var vehicle in new[] { shared, kept })
        {
            var actual = (await vehicles.ObtenerVehiculo(vehicle.Id))!;
            Assert.Equal(vehicle.ClienteId, actual.ClienteId); Assert.Equal(vehicle.ClientesIds, actual.ClientesIds);
            Assert.Equal(vehicle.Estado, actual.Estado); Assert.Equal(vehicle.ClaveAsociacionHash, actual.ClaveAsociacionHash);
        }
        Assert.Equal(beforeClients, await clients.ObtenerTotalClientes("")); Assert.Equal(beforeVehicles, await vehicles.ObtenerTotalVehiculos("", new(), new(), new()));
        Assert.Equal(beforeAudit, (await audit.ObtenerRegistros()).Count);
    }
}
