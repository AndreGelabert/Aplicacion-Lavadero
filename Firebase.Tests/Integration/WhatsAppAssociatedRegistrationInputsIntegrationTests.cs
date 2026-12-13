using System.Reflection;
using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;

namespace Firebase.Tests.Integration;

public class WhatsAppAssociatedRegistrationInputsIntegrationTests
{
    private static Cliente Client() => new() { Id = "", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez", Telefono = "1234567890", Email = "ana@example.invalid", Estado = "Activo" };

    [LocalFirestoreFact]
    public async Task PreallocatedIdentityBindsCopiedDraftAndKeepsLegacyAllocation()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-assoc-input-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var service = new ClienteService(db);
        var identity = service.AllocateRegistrationIdentity();
        var client = Client();
        var bind = typeof(ClienteService).GetMethod("BindAssociatedRegistrationIdentity", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(bind);
        ClienteService.AssociatedRegistrationInputs Bind() => (ClienteService.AssociatedRegistrationInputs)bind.Invoke(service, new object[] { identity, client, "car", "KEY", false })!;
        var first = Bind(); var second = Bind();
        Assert.Equal(identity.ClientId, first.ClientId); Assert.Equal(first.ClientId, second.ClientId);
        var legacy = service.CreateAssociatedRegistrationInputs(client, "car", "KEY", false)!;
        var another = service.CreateAssociatedRegistrationInputs(client, "car", "KEY", false)!;
        Assert.NotEqual(legacy.ClientId, another.ClientId); Assert.NotEqual(identity.ClientId, legacy.ClientId);
        await db.Collection("vehiculos").Document("car").SetAsync(new Vehiculo { Id = "car", Patente = "ABC123", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner" }, ClaveAsociacionHash = "KEY" });
        client.Nombre = "Changed";
        await db.RunTransactionAsync(async tx => {
            var plan = await service.ReadAssociatedRegistration(tx, first);
            Assert.NotNull(plan); service.StageAssociatedRegistration(tx, plan);
            return true;
        });
        var saved = await db.Collection("clientes").Document(identity.ClientId).GetSnapshotAsync();
        var vehicle = await db.Collection("vehiculos").Document("car").GetSnapshotAsync();
        Assert.Equal("Ana", saved.GetValue<string>("Nombre")); Assert.Contains("car", saved.GetValue<List<string>>("VehiculosIds"));
        Assert.Equal("owner", vehicle.GetValue<string>("ClienteId")); Assert.Contains(identity.ClientId, vehicle.GetValue<List<string>>("ClientesIds"));
        Assert.Equal("", client.Id);
    }
}
