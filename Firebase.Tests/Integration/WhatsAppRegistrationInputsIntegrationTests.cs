using System.Reflection;
using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;

namespace Firebase.Tests.Integration;

public class WhatsAppRegistrationInputsIntegrationTests
{
    private static Cliente Client() => new() { Id = "", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez", Telefono = "1234567890", Email = "ana@example.invalid", Estado = "Activo" };
    private static List<ClienteService.VinculoWeb> Vehicle() => new() { new() { Nuevo = new Vehiculo { Id = "", Patente = "ABC123", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo" } } };

    [LocalFirestoreFact]
    public async Task PreallocatedIdentityIsStableAndInputsCopyEachDraft()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-reg-input-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new ClienteService(db);
        var allocate = typeof(ClienteService).GetMethod("AllocateRegistrationIdentity", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(allocate);
        var bind = typeof(ClienteService).GetMethod("BindRegistrationIdentity", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(bind);
        var identity = allocate.Invoke(service, null)!;
        var clientId = (string)identity.GetType().GetProperty("ClientId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(identity)!;
        var vehicleId = (string)identity.GetType().GetProperty("VehicleId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(identity)!;
        var client = Client(); var vehicles = Vehicle();
        var inputs = (ClienteService.RegistrationInputs)bind.Invoke(service, new object[] { identity, client, vehicles })!;
        client.Nombre = "changed"; vehicles[0].Nuevo!.Patente = "DEF456";
        var second = (ClienteService.RegistrationInputs)bind.Invoke(service, new object[] { identity, Client(), Vehicle() })!;
        Assert.Equal(clientId, inputs.ClientId); Assert.Equal(clientId, second.ClientId);
        await db.RunTransactionAsync(async tx => {
            var plan = await service.ReadRegistration(tx, inputs);
            Assert.NotNull(plan); plan.Stage(tx);
            return true;
        });
        var storedClient = await db.Collection("clientes").Document(clientId).GetSnapshotAsync();
        var storedVehicle = await db.Collection("vehiculos").Document(vehicleId).GetSnapshotAsync();
        Assert.True(storedClient.Exists); Assert.True(storedVehicle.Exists);
        Assert.Equal("Ana", storedClient.GetValue<string>("Nombre")); Assert.Equal("ABC123", storedVehicle.GetValue<string>("Patente"));
        Assert.Equal(clientId, storedVehicle.GetValue<string>("ClienteId")); Assert.Contains(vehicleId, storedClient.GetValue<List<string>>("VehiculosIds"));
        Assert.Equal("", client.Id); Assert.Equal("", vehicles[0].Nuevo!.Id);
    }

    [LocalFirestoreFact]
    public async Task LegacyRegistrationStillAllocatesIndependentIdsAndCopiesInputs()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-reg-legacy-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new ClienteService(db); var client = Client(); var vehicles = Vehicle();
        var first = service.CreateRegistrationInputs(client, vehicles, true, false, false)!;
        var second = service.CreateRegistrationInputs(client, vehicles, true, false, false)!;
        Assert.NotEqual(first.ClientId, second.ClientId);
        client.Nombre = "changed"; vehicles[0].Nuevo!.Patente = "DEF456";
        await db.RunTransactionAsync(async tx => { var plan = await service.ReadRegistration(tx, first); Assert.NotNull(plan); plan.Stage(tx); return true; });
        var stored = await db.Collection("clientes").Document(first.ClientId).GetSnapshotAsync();
        var vehicle = Assert.Single((await db.Collection("vehiculos").GetSnapshotAsync()).Documents);
        Assert.Equal("Ana", stored.GetValue<string>("Nombre")); Assert.Equal("ABC123", vehicle.GetValue<string>("Patente"));
        Assert.Equal(first.ClientId, vehicle.GetValue<string>("ClienteId")); Assert.Contains(vehicle.Id, stored.GetValue<List<string>>("VehiculosIds"));
        Assert.Equal("", client.Id); Assert.Equal("", vehicles[0].Nuevo!.Id);
    }
}
