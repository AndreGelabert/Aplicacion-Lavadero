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
        var owner = Client("11111111"); var other = Client("22222222");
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
