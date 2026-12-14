using System.Net;
using Firebase.Models;
using Firebase.Models.Dtos;
using Firebase.Models.WhatsApp;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Firebase.Tests.Integration;

public class WhatsAppVehicleFirestoreTests
{
    [LocalFirestoreFact]
    public async Task NormalOrphanRegistrationReusesDocumentForNewAndReturningClients()
    {
        foreach (var initial in new[] { false, true })
        {
            var db = NewDatabase();
            const string phone = "543751123456";
            var client = new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez", Telefono = "3751123456", Email = "current@example.invalid", VehiculosIds = new() { "kept" } };
            if (!initial)
            {
                await db.Collection("clientes").Document(client.Id).SetAsync(client);
                await db.Collection("vehiculos").Document("kept").SetAsync(new Vehiculo { Id = "kept", Patente = "AB124CD", Marca = "Ford", Modelo = "Ka", Color = "Rojo", TipoVehiculo = "Automóvil", Estado = "Activo", ClienteId = client.Id, ClientesIds = new() { client.Id }, ClaveAsociacionHash = "keep-key" });
            }
            await db.Collection("vehiculos").Document("orphan").SetAsync(new Vehiculo { Id = "orphan", Patente = "AB123CD", Marca = "Ford", Modelo = "Ka", Color = "Rojo", TipoVehiculo = "Automóvil", Estado = "Inactivo" });
            var session = NewSession(phone);
            session.ClienteId = initial ? "" : client.Id;
            session.CurrentState = WhatsAppFlowStates.VEHICULO_PATENTE;
            session.TemporaryData["RegistroInicial"] = initial ? "true" : "false";
            session.TemporaryData["TipoDocumento"] = "DNI";
            session.TemporaryData["NumeroDocumento"] = "12345678";
            session.TemporaryData["Nombre"] = "Ana";
            session.TemporaryData["Apellido"] = "Perez";
            session.TemporaryData["Email"] = "new@example.invalid";
            await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
            var (flow, outgoing) = CreateFlow(db);
            await flow.ProcessMessage(phone, "AB123CD");
            var prepared = await Session(db, phone);
            Assert.Equal(WhatsAppFlowStates.VEHICULO_MARCA, prepared.CurrentState);
            Assert.Equal("orphan", prepared.TemporaryData["VehiculoHuerfanoEsperadoId"]);
            await flow.ProcessMessage(phone, "1");
            await flow.ProcessMessage(phone, "Modelo Nuevo");
            await flow.ProcessMessage(phone, "usar_modelo_manual");
            await flow.ProcessMessage(phone, "manual_si");
            await flow.ProcessMessage(phone, "Blanco");
            await flow.ProcessMessage(phone, "SI");
            var stored = (await new VehiculoService(db).ObtenerVehiculo("orphan"))!;
            Assert.Equal("Activo", stored.Estado);
            Assert.Equal("Toyota", stored.Marca); Assert.Equal("Modelo Nuevo", stored.Modelo); Assert.Equal("Blanco", stored.Color);
            Assert.Equal(initial ? 1 : 2, (await db.Collection("vehiculos").GetSnapshotAsync()).Count);
            var owner = (await new ClienteService(db).ObtenerCliente(stored.ClienteId))!;
            Assert.Contains("orphan", owner.VehiculosIds);
            if (!initial)
            {
                Assert.Contains("kept", owner.VehiculosIds);
                Assert.Equal(client.Email, owner.Email);
                Assert.Equal("keep-key", (await new VehiculoService(db).ObtenerVehiculo("kept"))!.ClaveAsociacionHash);
            }
            Assert.Single((await db.Collection("clientes").GetSnapshotAsync()).Documents);
            Assert.Equal("orphan", Assert.Single((await db.Collection("vehicleCatalogueProposals").GetSnapshotAsync()).Documents).Id);
            var delivered = System.Text.RegularExpressions.Regex.Match(string.Join("\n", outgoing.Bodies), @"[A-Z0-9]{4}-[A-Z0-9]{4}").Value;
            Assert.NotEmpty(delivered);
            Assert.True(VehiculoService.ValidarClaveAsociacion(delivered, stored.ClaveAsociacionHash!));
            Assert.False((await db.Collection("vehiculos").Document("orphan").GetSnapshotAsync()).ContainsField("ClienteNombreCompleto"));
        }
    }

    [LocalFirestoreFact]
    public async Task ReturningClientConfirmsManualModelAndCreatesPendingProposal()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var client = new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Juan", Apellido = "Perez", Telefono = "3751123456", Email = "test@example.invalid" };
        await db.Collection("clientes").Document(client.Id).SetAsync(client);
        var session = NewSession(phone);
        session.ClienteId = client.Id;
        session.CurrentState = WhatsAppFlowStates.VEHICULO_MARCA;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, outgoing) = CreateFlow(db);

        await flow.ProcessMessage(phone, "Toytoa");
        Assert.Contains("Toyota", outgoing.LastBody);
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MARCA, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "1");
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MODELO, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "Modelo Nuevo");
        Assert.Contains("usar_modelo_manual", outgoing.LastBody);
        await flow.ProcessMessage(phone, "usar_modelo_manual");
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MODELO_MANUAL, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "manual_si");
        Assert.Equal("true", (await Session(db, phone)).TemporaryData["VehiculoModeloManual"]);
        await flow.ProcessMessage(phone, "Blanco");
        Assert.Equal(WhatsAppFlowStates.VEHICULO_CONFIRMACION, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "SI");

        var vehicles = await db.Collection("vehiculos").GetSnapshotAsync();
        var vehicle = Assert.Single(vehicles.Documents).ConvertTo<Vehiculo>();
        Assert.Equal("Toyota", vehicle.Marca);
        Assert.Equal("Modelo Nuevo", vehicle.Modelo);
        Assert.Equal("Pendiente", (await db.Collection("vehicleCatalogueProposals").Document(vehicle.Id).GetSnapshotAsync()).GetValue<string>("Estado"));
        Assert.Empty((await db.Collection("approvedVehicleModels").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task InitialRegistrationAlsoCreatesVehicleAndPendingProposal()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var session = NewSession(phone);
        session.CurrentState = WhatsAppFlowStates.VEHICULO_CONFIRMACION;
        session.TemporaryData["RegistroInicial"] = "true";
        session.TemporaryData["TipoDocumento"] = "DNI";
        session.TemporaryData["NumeroDocumento"] = "12345678";
        session.TemporaryData["Nombre"] = "Juan";
        session.TemporaryData["Apellido"] = "Perez";
        session.TemporaryData["Email"] = "test@example.invalid";
        session.TemporaryData["VehiculoMarca"] = "Toyota";
        session.TemporaryData["VehiculoMarcaId"] = "1";
        session.TemporaryData["VehiculoModelo"] = "Modelo Nuevo";
        session.TemporaryData["VehiculoModeloManual"] = "true";
        session.TemporaryData["VehiculoColor"] = "Blanco";
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, _) = CreateFlow(db);

        await flow.ProcessMessage(phone, "SI");

        var vehicle = Assert.Single((await db.Collection("vehiculos").GetSnapshotAsync()).Documents).ConvertTo<Vehiculo>();
        Assert.Single((await db.Collection("clientes").GetSnapshotAsync()).Documents);
        Assert.Equal("Pendiente", (await db.Collection("vehicleCatalogueProposals").Document(vehicle.Id).GetSnapshotAsync()).GetValue<string>("Estado"));
        Assert.Empty((await db.Collection("approvedVehicleModels").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task ManualBrandRequiresExplicitConfirmationAndIsNotPublished()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var client = new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Juan", Apellido = "Perez", Telefono = "3751123456", Email = "test@example.invalid" };
        await db.Collection("clientes").Document(client.Id).SetAsync(client);
        var session = NewSession(phone);
        session.ClienteId = client.Id;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, outgoing) = CreateFlow(db);

        await flow.ProcessMessage(phone, "Marca Nueva");
        Assert.Contains("usar_marca_manual", outgoing.LastBody);
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MARCA, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "usar_marca_manual");
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MARCA_MANUAL, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "manual_si");

        var accepted = await Session(db, phone);
        Assert.Equal("Marca Nueva", accepted.TemporaryData["VehiculoMarca"]);
        Assert.Equal("true", accepted.TemporaryData["VehiculoMarcaManual"]);
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MODELO, accepted.CurrentState);
        Assert.Empty((await db.Collection("vehiculos").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("vehicleCatalogueProposals").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("approvedVehicleBrands").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task ConfirmedManualBrandAndModelCreateOnlyPendingProposal()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var client = new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Juan", Apellido = "Perez", Telefono = "3751123456", Email = "test@example.invalid" };
        await db.Collection("clientes").Document(client.Id).SetAsync(client);
        var session = NewSession(phone);
        session.ClienteId = client.Id;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, _) = CreateFlow(db);

        await flow.ProcessMessage(phone, "Marca Nueva");
        await flow.ProcessMessage(phone, "usar_marca_manual");
        await flow.ProcessMessage(phone, "manual_si");
        await flow.ProcessMessage(phone, "Modelo Nuevo");
        await flow.ProcessMessage(phone, "manual_si");
        await flow.ProcessMessage(phone, "Blanco");
        await flow.ProcessMessage(phone, "SI");

        var vehicle = Assert.Single((await db.Collection("vehiculos").GetSnapshotAsync()).Documents).ConvertTo<Vehiculo>();
        Assert.Equal("Marca Nueva", vehicle.Marca);
        Assert.Equal("Modelo Nuevo", vehicle.Modelo);
        var proposal = (await db.Collection("vehicleCatalogueProposals").Document(vehicle.Id).GetSnapshotAsync()).ConvertTo<VehicleCatalogueProposal>();
        Assert.True(proposal.MarcaManual);
        Assert.True(proposal.ModeloManual);
        Assert.Equal("Pendiente", proposal.Estado);
        Assert.Empty((await db.Collection("approvedVehicleBrands").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("approvedVehicleModels").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task RejectingManualBrandAllowsReplacementWithoutPersistingRejectedValue()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var client = new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Juan", Apellido = "Perez", Telefono = "3751123456", Email = "test@example.invalid" };
        await db.Collection("clientes").Document(client.Id).SetAsync(client);
        var session = NewSession(phone);
        session.ClienteId = client.Id;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, outgoing) = CreateFlow(db);

        await flow.ProcessMessage(phone, "Marca Rechazada");
        await flow.ProcessMessage(phone, "usar_marca_manual");
        await flow.ProcessMessage(phone, "manual_no");
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MARCA, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "Marca Aceptada");
        Assert.Equal("Marca Aceptada", (await Session(db, phone)).TemporaryData["MarcaManualCandidata"]);
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MARCA, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "usar_marca_manual");
        await flow.ProcessMessage(phone, "manual_si");
        await flow.ProcessMessage(phone, "Modelo Aceptado");
        await flow.ProcessMessage(phone, "manual_si");
        await flow.ProcessMessage(phone, "Blanco");
        await flow.ProcessMessage(phone, "SI");

        var vehicle = Assert.Single((await db.Collection("vehiculos").GetSnapshotAsync()).Documents).ConvertTo<Vehiculo>();
        Assert.Equal("Marca Aceptada", vehicle.Marca);
        Assert.DoesNotContain("Rechazada", vehicle.Marca);
        var proposal = (await db.Collection("vehicleCatalogueProposals").Document(vehicle.Id).GetSnapshotAsync()).ConvertTo<VehicleCatalogueProposal>();
        Assert.Equal("Marca Aceptada", proposal.Marca);
        Assert.DoesNotContain("Rechazada", proposal.Marca);
        Assert.Empty((await db.Collection("approvedVehicleBrands").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task NumericModelExactChoiceDoesNotSelectAnotherNumericModel()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var session = NewSession(phone);
        session.CurrentState = WhatsAppFlowStates.VEHICULO_MODELO;
        session.TemporaryData["VehiculoMarcaId"] = "1";
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, _) = CreateFlow(db, models: new List<ModeloSimpleDto> { new("Model 3", "1"), new("Model 30", "1") });

        await flow.ProcessMessage(phone, "Model 3");

        var updated = await Session(db, phone);
        Assert.Equal("Model 3", updated.TemporaryData["VehiculoModelo"]);
        Assert.Equal(WhatsAppFlowStates.VEHICULO_COLOR, updated.CurrentState);
    }

    [LocalFirestoreFact]
    public async Task NumericNearMatchOffersOnlySameNumberUntilCustomerSelectsIt()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var session = NewSession(phone);
        session.CurrentState = WhatsAppFlowStates.VEHICULO_MODELO;
        session.TemporaryData["VehiculoMarcaId"] = "1";
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, outgoing) = CreateFlow(db, models: new List<ModeloSimpleDto> { new("Model 3", "1"), new("Model 30", "1") });

        await flow.ProcessMessage(phone, "Modle 3");

        var awaitingChoice = await Session(db, phone);
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MODELO, awaitingChoice.CurrentState);
        Assert.False(awaitingChoice.TemporaryData.ContainsKey("VehiculoModelo"));
        Assert.Contains("model_3", outgoing.LastBody);
        Assert.DoesNotContain("model_30", outgoing.LastBody);

        await flow.ProcessMessage(phone, "model_3");

        var selected = await Session(db, phone);
        Assert.Equal("Model 3", selected.TemporaryData["VehiculoModelo"]);
        Assert.Equal(WhatsAppFlowStates.VEHICULO_COLOR, selected.CurrentState);
    }

    [LocalFirestoreFact]
    public async Task ManualConfirmationFromResetSessionCannotCreateVehicle()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var session = NewSession(phone);
        session.CurrentState = WhatsAppFlowStates.VEHICULO_MARCA_MANUAL;
        session.TemporaryData["MarcaManualCandidata"] = "Stale Brand";
        session.TemporaryData["VehiculoModelo"] = "Stale Model";
        session.TemporaryData["VehiculoModeloManual"] = "true";
        session.TemporaryData["VehiculoPatente"] = "AB123CD";
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, _) = CreateFlow(db);

        await new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance)
            .UpdateSessionState(phone, WhatsAppFlowStates.INICIO);
        await flow.ProcessMessage(phone, "manual_si");

        Assert.Empty((await db.Collection("vehiculos").GetSnapshotAsync()).Documents);
        Assert.Empty((await db.Collection("vehicleCatalogueProposals").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task IncomingMessageBodyIsNotWrittenToLogs()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        const string secretMessage = "private-association-key-73fbc1";
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(NewSession(phone));
        var logger = new RecordingLogger<WhatsAppFlowService>();
        var (flow, _) = CreateFlow(db, logger: logger);

        await flow.ProcessMessage(phone, secretMessage);

        Assert.DoesNotContain(logger.Messages, message => message.Contains(secretMessage, StringComparison.Ordinal));
    }

    [LocalFirestoreFact]
    public async Task UnlinkLastOwnerDeactivatesButSharedVehicleRemainsActive()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var client = new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez", Telefono = "3751123456", Email = "test@example.invalid", VehiculosIds = new() { "car", "shared" } };
        await db.Collection("clientes").Document(client.Id).SetAsync(client);
        var vehicle = new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Automóvil", Estado = "Activo", ClienteId = client.Id, ClientesIds = new() { client.Id }, ClaveAsociacionHash = "old" };
        var shared = new Vehiculo { Id = "shared", Patente = "AB124CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Automóvil", Estado = "Activo", ClienteId = "other", ClientesIds = new() { "other", client.Id }, ClaveAsociacionHash = "shared-key" };
        await db.Collection("vehiculos").Document(vehicle.Id).SetAsync(vehicle);
        await db.Collection("vehiculos").Document(shared.Id).SetAsync(shared);
        var session = NewSession(phone);
        session.ClienteId = client.Id;
        session.CurrentState = WhatsAppFlowStates.CONFIRMAR_ELIMINAR_VEHICULO;
        session.TemporaryData["vehiculo_modificar_id"] = "car";
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, _) = CreateFlow(db);
        await flow.ProcessMessage(phone, "SI");
        var service = new VehiculoService(db);
        var removed = await service.ObtenerVehiculo("car");
        Assert.Equal("Inactivo", removed!.Estado);
        Assert.Empty(removed.ClientesIds);
        Assert.Null(removed.ClaveAsociacionHash);
        var unchanged = await service.ObtenerVehiculo("shared");
        Assert.Equal("Activo", unchanged!.Estado);
        Assert.Equal("shared-key", unchanged.ClaveAsociacionHash);
    }

    [LocalFirestoreFact]
    public async Task OwnerlessVehicleCanBeClaimedWithoutAssociationKey()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var client = new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Ana", Apellido = "Perez", Telefono = "3751123456", Email = "test@example.invalid" };
        await db.Collection("clientes").Document(client.Id).SetAsync(client);
        var vehicle = new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Automóvil", Estado = "Inactivo" };
        await db.Collection("vehiculos").Document(vehicle.Id).SetAsync(vehicle);
        var session = NewSession(phone);
        session.ClienteId = client.Id;
        session.CurrentState = WhatsAppFlowStates.ASOCIAR_VEHICULO_PATENTE;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, outgoing) = CreateFlow(db);
        await flow.ProcessMessage(phone, "AB123CD");
        Assert.Equal(WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION, (await Session(db, phone)).CurrentState);
        await flow.ProcessMessage(phone, "SI");
        var result = await new VehiculoService(db).ObtenerVehiculo(vehicle.Id);
        Assert.Equal("Activo", result!.Estado);
        Assert.Equal(client.Id, result.ClienteId);
        Assert.Contains(client.Id, result.ClientesIds);
        Assert.False(string.IsNullOrEmpty(result.ClaveAsociacionHash));
        var delivered = System.Text.RegularExpressions.Regex.Match(string.Join("\n", outgoing.Bodies), @"[A-Z0-9]{4}-[A-Z0-9]{4}").Value;
        Assert.NotEmpty(delivered);
        Assert.True(VehiculoService.ValidarClaveAsociacion(delivered, result.ClaveAsociacionHash!));
    }

    [LocalFirestoreFact]
    public async Task RotatedKeyCannotBeConfirmedAndLeavesOwnershipUnchanged()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var client = new Cliente { Id = "client", Nombre = "Ana", Apellido = "Perez", TipoDocumento = "DNI", NumeroDocumento = "12345678", Telefono = "1234567890", Email = "test@example.invalid" };
        await db.Collection("clientes").Document(client.Id).SetAsync(client);
        var vehicle = new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Automóvil", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner" }, ClaveAsociacionHash = VehiculoService.HashClaveAsociacion("ABCD-2345") };
        await db.Collection("vehiculos").Document(vehicle.Id).SetAsync(vehicle);
        var session = NewSession(phone);
        session.ClienteId = client.Id;
        session.CurrentState = WhatsAppFlowStates.ASOCIAR_VEHICULO_PATENTE;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, outgoing) = CreateFlow(db);
        await flow.ProcessMessage(phone, "AB123CD");
        await flow.ProcessMessage(phone, "ABCD-2345");
        await db.Collection("vehiculos").Document(vehicle.Id).UpdateAsync("ClaveAsociacionHash", VehiculoService.HashClaveAsociacion("WXYZ-6789"));
        await flow.ProcessMessage(phone, "SI");
        var stored = await new VehiculoService(db).ObtenerVehiculo("car");
        Assert.Equal(new[] { "owner" }, stored!.ClientesIds);
        Assert.Empty((await new ClienteService(db).ObtenerCliente("client"))!.VehiculosIds);
        Assert.Contains("Error", outgoing.LastBody);
    }

    [LocalFirestoreFact]
    public async Task UnlinkPrimaryWithOtherOwnerIsRejectedWithoutChanges()
    {
        var db = NewDatabase();
        var primary = new Cliente { Id = "primary", Nombre = "Ana", Apellido = "Perez", TipoDocumento = "DNI", NumeroDocumento = "12345678", Telefono = "1234567890", Email = "test@example.invalid", VehiculosIds = new() { "car" } };
        var other = new Cliente { Id = "other", Nombre = "Juan", Apellido = "Perez", TipoDocumento = "DNI", NumeroDocumento = "87654321", Telefono = "1234567890", Email = "test@example.invalid", VehiculosIds = new() { "car" } };
        await db.Collection("clientes").Document(primary.Id).SetAsync(primary);
        await db.Collection("clientes").Document(other.Id).SetAsync(other);
        await db.Collection("vehiculos").Document("car").SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Automóvil", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo", ClienteId = primary.Id, ClientesIds = new() { primary.Id, other.Id } });
        Assert.False(await new VehiculoService(db).DesvincularClienteDeVehiculo("car", primary.Id));
        var stored = await new VehiculoService(db).ObtenerVehiculo("car");
        Assert.Equal(primary.Id, stored!.ClienteId);
        Assert.Equal("Activo", stored.Estado);
        Assert.Equal(new[] { primary.Id, other.Id }, stored.ClientesIds);
        Assert.Equal(new[] { "car" }, (await new ClienteService(db).ObtenerCliente(primary.Id))!.VehiculosIds);
    }

    [LocalFirestoreFact]
    public async Task DuplicatePlateDuringRegistrationSuggestsAssociationOrOwnerlessClaim()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var vehicle = new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Automóvil", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner" }, ClaveAsociacionHash = VehiculoService.HashClaveAsociacion("ABCD-2345") };
        await db.Collection("vehiculos").Document(vehicle.Id).SetAsync(vehicle);
        var session = NewSession(phone);
        session.ClienteId = "client";
        session.CurrentState = WhatsAppFlowStates.VEHICULO_PATENTE;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, outgoing) = CreateFlow(db);
        await flow.ProcessMessage(phone, "AB123CD");
        Assert.Equal(WhatsAppFlowStates.ASOCIAR_VEHICULO_CLAVE, (await Session(db, phone)).CurrentState);
        Assert.Contains("clave", outgoing.LastBody, StringComparison.OrdinalIgnoreCase);
        Assert.Single((await db.Collection("vehiculos").GetSnapshotAsync()).Documents);
        vehicle.ClienteId = "";
        vehicle.ClientesIds.Clear();
        vehicle.Estado = "Inactivo";
        vehicle.ClaveAsociacionHash = null;
        await db.Collection("vehiculos").Document(vehicle.Id).SetAsync(vehicle);
        session.CurrentState = WhatsAppFlowStates.VEHICULO_PATENTE;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        await flow.ProcessMessage(phone, "AB123CD");
        Assert.Equal(WhatsAppFlowStates.VEHICULO_MARCA, (await Session(db, phone)).CurrentState);
        Assert.Single((await db.Collection("vehiculos").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task SharedPrimaryWithOnlyVehicleReceivesWarningWithoutConfirmation()
    {
        var db = NewDatabase();
        const string phone = "543751123456";
        var client = new Cliente { Id = "primary", Nombre = "Ana", Apellido = "Perez", TipoDocumento = "DNI", NumeroDocumento = "12345678", Telefono = "1234567890", Email = "test@example.invalid", VehiculosIds = new() { "car" } };
        var vehicle = new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Automóvil", Estado = "Activo", ClienteId = client.Id, ClientesIds = new() { client.Id, "other" }, ClaveAsociacionHash = "old" };
        await db.Collection("clientes").Document(client.Id).SetAsync(client);
        await db.Collection("vehiculos").Document(vehicle.Id).SetAsync(vehicle);
        var session = NewSession(phone);
        session.ClienteId = client.Id;
        session.CurrentState = WhatsAppFlowStates.MODIFICAR_VEHICULO_MENU;
        session.TemporaryData["vehiculo_modificar_id"] = vehicle.Id;
        await db.Collection("whatsapp_sessions").Document(phone).SetAsync(session);
        var (flow, outgoing) = CreateFlow(db);
        await flow.ProcessMessage(phone, "desvincular_vehiculo");
        Assert.Contains("primero los demás deben desvincularse", System.Text.Json.JsonDocument.Parse(outgoing.LastBody).RootElement.GetProperty("text").GetProperty("body").GetString());
        var after = await Session(db, phone);
        Assert.Equal(WhatsAppFlowStates.MODIFICAR_VEHICULO_MENU, after.CurrentState);
        Assert.Equal(vehicle.Id, after.TemporaryData["vehiculo_modificar_id"]);
        var stored = await new VehiculoService(db).ObtenerVehiculo(vehicle.Id);
        Assert.Equal(client.Id, stored!.ClienteId);
        Assert.Equal(vehicle.ClientesIds, stored.ClientesIds);
        Assert.Equal("Activo", stored.Estado);
        Assert.Equal("old", stored.ClaveAsociacionHash);
        Assert.Equal(new[] { "car" }, (await new ClienteService(db).ObtenerCliente(client.Id))!.VehiculosIds);
    }

    [LocalFirestoreFact]
    public async Task PublicVehicleUpdatePreservesOtherFieldsAndMissingDocumentDoesNotWrite()
    {
        var db = NewDatabase(); var service = new VehiculoService(db);
        var reference = db.Collection("vehiculos").Document("car");
        await reference.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "old", Color = "white", ClienteId = "owner", ClientesIds = new() { "owner", "other" }, ClaveAsociacionHash = "key", Estado = "Inactivo" });
        await reference.UpdateAsync("UnknownField", "keep");
        var before = (await reference.GetSnapshotAsync()).ToDictionary();
        var input = new Vehiculo { Id = "car", Patente = "ZZ999ZZ", TipoVehiculo = "SUV", Marca = "Ford", Modelo = "new", Color = "red", ClienteId = "different", ClientesIds = new() { "different" }, ClaveAsociacionHash = "different", Estado = "Activo" };
        await service.ActualizarDatosVehiculo(input);
        var after = (await reference.GetSnapshotAsync()).ToDictionary();
        Assert.Equal(before.Keys.OrderBy(x => x), after.Keys.OrderBy(x => x));
        Assert.Equal("new", after["Modelo"]); Assert.Equal("red", after["Color"]);
        foreach (var field in before.Keys.Where(x => x != "Modelo" && x != "Color"))
            Assert.Equal(before[field], after[field]);
        input.Id = "missing";
        await Assert.ThrowsAnyAsync<Exception>(() => service.ActualizarDatosVehiculo(input));
        Assert.False((await db.Collection("vehiculos").Document("missing").GetSnapshotAsync()).Exists);
        var unchanged = (await reference.GetSnapshotAsync()).ToDictionary();
        Assert.Equal(after.Keys.OrderBy(x => x), unchanged.Keys.OrderBy(x => x));
        foreach (var field in after.Keys) Assert.Equal(after[field], unchanged[field]);
    }

    [LocalFirestoreFact]
    public async Task PreparedVehicleUnlinkIsAtomicAndBoundToTransaction()
    {
        var db = NewDatabase(); var service = new VehiculoService(db);
        var car = db.Collection("vehiculos").Document("car"); var client = db.Collection("clientes").Document("client"); var marker = db.Collection("markers").Document("unlink");
        await car.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Auto", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner", "client" }, ClaveAsociacionHash = "key" });
        await client.SetAsync(new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid", VehiculosIds = new() { "car" } });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var plan = await service.ReadVehicleUnlink(tx, "car", "client"); Assert.NotNull(plan);
            await db.RunTransactionAsync(inner => { Assert.Throws<InvalidOperationException>(() => service.StageVehicleUnlink(inner, plan!)); return Task.FromResult(true); });
            service.StageVehicleUnlink(tx, plan!); Assert.Throws<InvalidOperationException>(() => service.StageVehicleUnlink(tx, plan!));
            tx.Set(marker, new { Value = 1 }); throw new InvalidOperationException("abort");
#pragma warning disable CS0162
            return true;
#pragma warning restore CS0162
        }));
        Assert.Equal(new[] { "owner", "client" }, (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds);
        Assert.Equal(new[] { "car" }, (await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds); Assert.False((await marker.GetSnapshotAsync()).Exists);
        await db.RunTransactionAsync(async tx => { var plan = await service.ReadVehicleUnlink(tx, "car", "client"); Assert.NotNull(plan); service.StageVehicleUnlink(tx, plan!); tx.Set(marker, new { Value = 1 }); return true; });
        Assert.Equal(new[] { "owner" }, (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds);
        Assert.Empty((await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds); Assert.True((await marker.GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task VehicleUnlinkWrapperPreservesGuardsAndOwnerTransitions()
    {
        var db = NewDatabase(); var service = new VehiculoService(db);
        var car = db.Collection("vehiculos").Document("car"); var owner = db.Collection("clientes").Document("owner"); var other = db.Collection("clientes").Document("other");
        await car.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Auto", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner", "other" }, ClaveAsociacionHash = "key" });
        await owner.SetAsync(new Cliente { Id = "owner", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid", VehiculosIds = new() { "car" } });
        await other.SetAsync(new Cliente { Id = "other", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid", VehiculosIds = new() { "car" } });
        Assert.False(await service.DesvincularClienteDeVehiculo(" ", "owner"));
        Assert.False(await service.DesvincularClienteDeVehiculo("missing", "owner"));
        Assert.False(await service.DesvincularClienteDeVehiculo("car", "missing"));
        Assert.False(await service.DesvincularClienteDeVehiculo("car", "owner"));
        var unchanged = (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>();
        Assert.Equal(new[] { "owner", "other" }, unchanged.ClientesIds); Assert.Equal("key", unchanged.ClaveAsociacionHash); Assert.Equal("Activo", unchanged.Estado);
        Assert.Equal(new[] { "car" }, (await owner.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds);
        Assert.True(await service.DesvincularClienteDeVehiculo("car", "other"));
        var linked = (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>();
        Assert.Equal("owner", linked.ClienteId); Assert.Equal(new[] { "owner" }, linked.ClientesIds); Assert.Equal("key", linked.ClaveAsociacionHash); Assert.Equal("Activo", linked.Estado);
        Assert.Empty((await other.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds);
        Assert.True(await service.DesvincularClienteDeVehiculo("car", "owner"));
        var orphan = (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>();
        Assert.Equal("", orphan.ClienteId); Assert.Null(orphan.ClienteNombreCompleto); Assert.Empty(orphan.ClientesIds); Assert.Equal("Inactivo", orphan.Estado); Assert.True(string.IsNullOrEmpty(orphan.ClaveAsociacionHash));
        Assert.Empty((await owner.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds);
    }

    [LocalFirestoreFact]
    public async Task PreparedKeyRotationIsAtomicAndBoundToTransaction()
    {
        var db = NewDatabase(); var service = new VehiculoService(db);
        var car = db.Collection("vehiculos").Document("car"); var marker = db.Collection("markers").Document("one");
        await car.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Auto", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner" }, ClaveAsociacionHash = "old" });
        await car.UpdateAsync("UnknownField", "keep"); var before = (await car.GetSnapshotAsync()).ToDictionary();
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var plan = await service.ReadKeyRotation(tx, "car", "owner", "new-hash"); Assert.NotNull(plan);
            await db.RunTransactionAsync(inner => { Assert.Throws<InvalidOperationException>(() => service.StageKeyRotation(inner, plan!)); return Task.FromResult(true); });
            service.StageKeyRotation(tx, plan!); Assert.Throws<InvalidOperationException>(() => service.StageKeyRotation(tx, plan!));
            tx.Set(marker, new { Value = 1 }); throw new InvalidOperationException("abort");
#pragma warning disable CS0162
            return true;
#pragma warning restore CS0162
        }));
        var rolledBack = (await car.GetSnapshotAsync()).ToDictionary();
        Assert.Equal(before.Keys.OrderBy(x => x), rolledBack.Keys.OrderBy(x => x));
        foreach (var field in before.Keys) Assert.Equal(before[field], rolledBack[field]);
        Assert.False((await marker.GetSnapshotAsync()).Exists);
        await db.RunTransactionAsync(async tx => { var plan = await service.ReadKeyRotation(tx, "car", "owner", "new-hash"); Assert.NotNull(plan); service.StageKeyRotation(tx, plan!); tx.Set(marker, new { Value = 1 }); return true; });
        var after = (await car.GetSnapshotAsync()).ToDictionary();
        Assert.Equal(before.Keys.OrderBy(x => x), after.Keys.OrderBy(x => x)); Assert.Equal("new-hash", after["ClaveAsociacionHash"]);
        foreach (var field in before.Keys.Where(x => x != "ClaveAsociacionHash")) Assert.Equal(before[field], after[field]);
        Assert.DoesNotContain(after.Values, value => Equals(value, "plaintext-key")); Assert.True((await marker.GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task KeyRotationWrapperPreservesGuardsAndOnlyUpdatesHash()
    {
        var db = NewDatabase(); var service = new VehiculoService(db); var car = db.Collection("vehiculos").Document("car");
        await car.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", TipoVehiculo = "Auto", Estado = "Inactivo", ClienteId = "owner", ClientesIds = new() { "owner" }, ClaveAsociacionHash = "old" });
        await car.UpdateAsync("UnknownField", "keep"); var before = (await car.GetSnapshotAsync()).ToDictionary();
        Assert.False(await service.RotarClave(" ", "owner", "new-hash")); Assert.False(await service.RotarClave("car", " ", "new-hash"));
        Assert.False(await service.RotarClave("missing", "owner", "new-hash")); Assert.False(await service.RotarClave("car", "other", "new-hash"));
        var unchanged = (await car.GetSnapshotAsync()).ToDictionary(); Assert.Equal(before.Keys.OrderBy(x => x), unchanged.Keys.OrderBy(x => x));
        foreach (var field in before.Keys) Assert.Equal(before[field], unchanged[field]);
        Assert.True(await service.RotarClave("car", "owner", "")); var after = (await car.GetSnapshotAsync()).ToDictionary();
        Assert.Equal(before.Keys.OrderBy(x => x), after.Keys.OrderBy(x => x)); Assert.Equal("", after["ClaveAsociacionHash"]);
        foreach (var field in before.Keys.Where(x => x != "ClaveAsociacionHash")) Assert.Equal(before[field], after[field]);
        Assert.DoesNotContain(after.Values, value => Equals(value, "plaintext-key"));
    }

    [LocalFirestoreFact]
    public async Task PreparedVehicleLinkIsAtomicAndBoundToTransaction()
    {
        var db = NewDatabase(); var service = new VehiculoService(db);
        var car = db.Collection("vehiculos").Document("car"); var client = db.Collection("clientes").Document("client"); var marker = db.Collection("markers").Document("one");
        await car.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner" }, ClaveAsociacionHash = "ABC" });
        await client.SetAsync(new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx => {
            var plan = await service.ReadVehicleLink(tx, "car", "client", "abc", false);
            Assert.NotNull(plan);
            await db.RunTransactionAsync(inner => { Assert.Throws<InvalidOperationException>(() => service.StageVehicleLink(inner, plan!)); return Task.FromResult(true); });
            service.StageVehicleLink(tx, plan!); Assert.Throws<InvalidOperationException>(() => service.StageVehicleLink(tx, plan!));
            tx.Set(marker, new { Value = 1 }); throw new InvalidOperationException("abort");
#pragma warning disable CS0162
            return true;
#pragma warning restore CS0162
        }));
        Assert.Equal(new[] { "owner" }, (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds);
        Assert.Empty((await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds); Assert.False((await marker.GetSnapshotAsync()).Exists);
        await db.RunTransactionAsync(async tx => { var plan = await service.ReadVehicleLink(tx, "car", "client", "abc", false); Assert.NotNull(plan); service.StageVehicleLink(tx, plan!); tx.Set(marker, new { Value = 1 }); return true; });
        Assert.Equal(new[] { "owner", "client" }, (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds);
        Assert.Equal(new[] { "car" }, (await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds); Assert.True((await marker.GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task VehicleLinkWrappersPreserveGuardsAndUnion()
    {
        var db = NewDatabase(); var service = new VehiculoService(db);
        var car = db.Collection("vehiculos").Document("car"); var client = db.Collection("clientes").Document("client");
        await client.SetAsync(new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid" });
        var vehicle = new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner" }, ClaveAsociacionHash = "ABC" };
        await car.SetAsync(vehicle);
        Assert.False(await service.AsociarClienteConHash("", "client", "abc")); Assert.False(await service.AsociarClienteConHash("car", "", "abc"));
        Assert.False(await service.AsociarClienteConHash("missing", "client", "abc")); Assert.False(await service.AsociarClienteConHash("car", "missing", "abc"));
        Assert.False(await service.AsociarClienteConHash("car", "client", "")); Assert.False(await service.AsociarClienteConHash("car", "client", "wrong"));
        Assert.False(await service.ReclamarVehiculoSinDueno("car", new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid" }, "key"));
        Assert.Equal(new[] { "owner" }, (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds); Assert.Empty((await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds);
        Assert.True(await service.AsociarClienteConHash("car", "client", "abc")); Assert.True(await service.AsociarClienteConHash("car", "client", "ABC"));
        Assert.Equal(new[] { "owner", "client" }, (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>().ClientesIds); Assert.Equal(new[] { "car" }, (await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds);
        vehicle.Estado = "Inactivo"; vehicle.ClienteId = ""; vehicle.ClientesIds = new(); vehicle.ClaveAsociacionHash = ""; await car.SetAsync(vehicle);
        Assert.False(await service.AsociarClienteConHash("car", "client", "ABC")); Assert.False(await service.ReclamarVehiculoSinDueno("car", new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid" }, " "));
        Assert.True(await service.ReclamarVehiculoSinDueno("car", new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid" }, "new-key"));
        var linked = (await car.GetSnapshotAsync()).ConvertTo<Vehiculo>();
        Assert.Equal("Activo", linked.Estado); Assert.Equal("client", linked.ClienteId); Assert.Equal(new[] { "client" }, linked.ClientesIds); Assert.Equal(VehiculoService.HashClaveAsociacion("new-key"), linked.ClaveAsociacionHash);
        Assert.Equal(new[] { "car" }, (await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds);
    }

    [LocalFirestoreFact]
    public async Task PreparedVehicleUpdateIsAtomicAndSnapshotsInput()
    {
        var db = NewDatabase(); var service = new VehiculoService(db);
        var reference = db.Collection("vehiculos").Document("car"); var marker = db.Collection("markers").Document("one");
        await reference.SetAsync(new Dictionary<string, object> { ["Modelo"] = "old", ["Color"] = "white", ["Other"] = "preserved" });
        var input = new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", TipoVehiculo = "Auto", Modelo = "new", Color = "red" };
        var inputs = service.CreateVehicleUpdateInputs(input);
        input.Id = "other"; input.Modelo = "changed"; input.Color = "changed";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(tx => {
            service.StageVehicleUpdate(tx, service.BindVehicleUpdate(tx, inputs));
            tx.Set(marker, new { Value = 1 }); throw new InvalidOperationException("abort");
#pragma warning disable CS0162
            return Task.FromResult(true);
#pragma warning restore CS0162
        }));
        Assert.Equal("old", (await reference.GetSnapshotAsync()).GetValue<string>("Modelo"));
        Assert.False((await marker.GetSnapshotAsync()).Exists);
        await db.RunTransactionAsync(tx => { service.StageVehicleUpdate(tx, service.BindVehicleUpdate(tx, inputs)); tx.Set(marker, new { Value = 1 }); return Task.FromResult(true); });
        var stored = await reference.GetSnapshotAsync();
        Assert.Equal("new", stored.GetValue<string>("Modelo")); Assert.Equal("red", stored.GetValue<string>("Color"));
        Assert.Equal("preserved", stored.GetValue<string>("Other")); Assert.True((await marker.GetSnapshotAsync()).Exists);
        Assert.False((await db.Collection("vehiculos").Document("other").GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task PreparedVehicleUpdateRejectsForeignTransactionAndReuseBeforeWrites()
    {
        var db = NewDatabase(); var service = new VehiculoService(db);
        var reference = db.Collection("vehiculos").Document("car");
        await reference.SetAsync(new { Modelo = "old", Color = "white" });
        var inputs = service.CreateVehicleUpdateInputs(new Vehiculo { Id = "car", Patente = "AB123CD", Marca = "Toyota", TipoVehiculo = "Auto", Modelo = "new", Color = "red" });
        await db.RunTransactionAsync(async outer => {
            var plan = service.BindVehicleUpdate(outer, inputs);
            await db.RunTransactionAsync(inner => { Assert.Throws<InvalidOperationException>(() => service.StageVehicleUpdate(inner, plan)); return Task.FromResult(true); });
            service.StageVehicleUpdate(outer, plan);
            Assert.Throws<InvalidOperationException>(() => service.StageVehicleUpdate(outer, plan));
            throw new InvalidOperationException("abort");
#pragma warning disable CS0162
            return true;
#pragma warning restore CS0162
        }).ContinueWith(t => Assert.IsType<InvalidOperationException>(t.Exception!.InnerException));
        var stored = await reference.GetSnapshotAsync();
        Assert.Equal("old", stored.GetValue<string>("Modelo")); Assert.Equal("white", stored.GetValue<string>("Color"));
    }

    [LocalFirestoreFact]
    public async Task VehicleUpdateMissingDocumentFailsWithoutCowrite()
    {
        var db = NewDatabase(); var service = new VehiculoService(db); var marker = db.Collection("markers").Document("one");
        var vehicle = new Vehiculo { Id = "missing", Patente = "AB123CD", Marca = "Toyota", TipoVehiculo = "Auto", Modelo = "new", Color = "red" };
        var inputs = service.CreateVehicleUpdateInputs(vehicle);
        await Assert.ThrowsAnyAsync<Exception>(() => db.RunTransactionAsync(tx => { service.StageVehicleUpdate(tx, service.BindVehicleUpdate(tx, inputs)); tx.Set(marker, new { Value = 1 }); return Task.FromResult(true); }));
        Assert.False((await marker.GetSnapshotAsync()).Exists);
        await Assert.ThrowsAnyAsync<Exception>(() => service.ActualizarDatosVehiculo(vehicle));
        Assert.False((await db.Collection("vehiculos").Document("missing").GetSnapshotAsync()).Exists);
    }

    [LocalFirestoreFact]
    public async Task VehicleUpdateSessionAndResponseShareTransaction()
    {
        const string phone = "5491112345678";
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var db = NewDatabase(); var vehicles = new VehiculoService(db);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var vehicle = db.Collection("vehiculos").Document("car");
        await vehicle.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "old", Color = "white", ClienteId = "owner", ClientesIds = new() { "owner", "other" }, ClaveAsociacionHash = "key", Estado = "Activo" });
        await vehicle.UpdateAsync("UnknownField", "keep");
        var inputs = vehicles.CreateVehicleUpdateInputs(new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "new", Color = "red" });
        var initial = await sessions.GetOrCreateSession(phone);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", now, now.AddMinutes(1)))!;
        var session = db.Collection("whatsapp_sessions").Document(phone);
        var beforeVehicle = await vehicle.GetSnapshotAsync(); var beforeSession = await session.GetSnapshotAsync();
        var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var calls = 0; var stages = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        async Task<bool> Run(long revision, bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var transition = await sessions.ReadStateUpdate(tx, phone, initial.IncarnationId, revision, "edited");
            var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, now, "reply");
            if (transition == null || response == null) return false;
            var plan = vehicles.BindVehicleUpdate(tx, inputs);
            stages++; vehicles.StageVehicleUpdate(tx, plan);
            sessions.StageStateUpdate(tx, transition);
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            if (abort) throw new InvalidOperationException("abort");
            return true;
        });
        async Task Unchanged()
        {
            Assert.Equal(beforeVehicle.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(beforeSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
            foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents); Assert.Equal(0, calls);
        }
        Assert.False(await Run(1, false)); Assert.Equal(0, stages); await Unchanged();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(0, true)); Assert.Equal(1, stages); await Unchanged();
        Assert.True(await Run(0, false)); Assert.Equal(2, stages);
        var before = beforeVehicle.ToDictionary(); var after = (await vehicle.GetSnapshotAsync()).ToDictionary();
        Assert.Equal(before.Keys.OrderBy(x => x), after.Keys.OrderBy(x => x));
        Assert.Equal("new", after["Modelo"]); Assert.Equal("red", after["Color"]);
        foreach (var field in before.Keys.Where(x => x != "Modelo" && x != "Color")) Assert.Equal(before[field], after[field]);
        var afterSession = await session.GetSnapshotAsync(); Assert.Equal("edited", afterSession.GetValue<string>("CurrentState")); Assert.Equal(1L, afterSession.GetValue<long>("Revision"));
        Assert.Equal("Completed", (await Assert.Single(messages, x => x.GetValue<string>("Id") == "one").Reference.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        var committed = await vehicle.GetSnapshotAsync();
        Assert.False(await Run(1, false)); Assert.Equal(2, stages);
        Assert.Equal(committed.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
        Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task VehicleLinkSessionAndResponseShareTransaction()
    {
        foreach (var claim in new[] { false, true })
        {
            const string phone = "5491112345678";
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var db = NewDatabase(); var vehicles = new VehiculoService(db);
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var vehicle = db.Collection("vehiculos").Document("car"); var client = db.Collection("clientes").Document("client");
            var hash = VehiculoService.HashClaveAsociacion("new-key");
            await vehicle.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = claim ? "Inactivo" : "Activo", ClienteId = claim ? "" : "owner", ClientesIds = claim ? new() : new() { "owner" }, ClaveAsociacionHash = claim ? "" : hash });
            await client.SetAsync(new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid", VehiculosIds = new() { "other" } });
            var initial = await sessions.GetOrCreateSession(phone);
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", now, now.AddMinutes(1)))!;
            var session = db.Collection("whatsapp_sessions").Document(phone);
            var beforeVehicle = await vehicle.GetSnapshotAsync(); var beforeClient = await client.GetSnapshotAsync(); var beforeSession = await session.GetSnapshotAsync();
            var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
            var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
            var calls = 0; var stages = 0;
            var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
            async Task<bool> Run(long revision, bool abort) => await db.RunTransactionAsync(async tx =>
            {
                var plan = await vehicles.ReadVehicleLink(tx, "car", "client", hash, claim);
                var transition = await sessions.ReadStateUpdate(tx, phone, initial.IncarnationId, revision, "linked");
                var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, now, "reply");
                if (plan == null || transition == null || response == null) return false;
                stages++; vehicles.StageVehicleLink(tx, plan); sessions.StageStateUpdate(tx, transition);
                WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
                if (abort) throw new InvalidOperationException("abort");
                return true;
            });
            async Task Unchanged()
            {
                Assert.Equal(beforeVehicle.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime);
                Assert.Equal(beforeClient.UpdateTime, (await client.GetSnapshotAsync()).UpdateTime);
                Assert.Equal(beforeSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
                foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
                Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
                Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents); Assert.Equal(0, calls);
            }
            Assert.False(await Run(1, false)); Assert.Equal(0, stages); await Unchanged();
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(0, true)); Assert.Equal(1, stages); await Unchanged();
            Assert.True(await Run(0, false)); Assert.Equal(2, stages);
            var linked = (await vehicle.GetSnapshotAsync()).ConvertTo<Vehiculo>();
            Assert.Equal(claim ? "client" : "owner", linked.ClienteId); Assert.Equal(claim ? new[] { "client" } : new[] { "owner", "client" }, linked.ClientesIds);
            Assert.Equal("Activo", linked.Estado); Assert.Equal(hash, linked.ClaveAsociacionHash);
            Assert.Equal(new[] { "other", "car" }, (await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds);
            var afterSession = await session.GetSnapshotAsync(); Assert.Equal("linked", afterSession.GetValue<string>("CurrentState")); Assert.Equal(1L, afterSession.GetValue<long>("Revision"));
            Assert.Equal("Completed", (await Assert.Single(messages, x => x.GetValue<string>("Id") == "one").Reference.GetSnapshotAsync()).GetValue<string>("State"));
            Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
            Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
            var committedVehicle = await vehicle.GetSnapshotAsync(); var committedClient = await client.GetSnapshotAsync(); var committedSession = await session.GetSnapshotAsync();
            Assert.False(await Run(1, false)); Assert.Equal(2, stages);
            Assert.Equal(committedVehicle.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime); Assert.Equal(committedClient.UpdateTime, (await client.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(committedSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
            Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
            Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
            Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
            Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
        }
    }

    [LocalFirestoreFact]
    public async Task VehicleUnlinkSessionAndResponseShareTransaction()
    {
        foreach (var lastPrimary in new[] { false, true })
        {
            const string phone = "5491112345678";
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var db = NewDatabase(); var vehicles = new VehiculoService(db);
            var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
            var vehicle = db.Collection("vehiculos").Document("car"); var client = db.Collection("clientes").Document("client");
            await vehicle.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo", ClienteId = lastPrimary ? "client" : "owner", ClienteNombreCompleto = "Owner", ClientesIds = lastPrimary ? new() { "client" } : new() { "owner", "client" }, ClaveAsociacionHash = "key" });
            await client.SetAsync(new Cliente { Id = "client", TipoDocumento = "DNI", NumeroDocumento = "12345678", Nombre = "Test", Apellido = "Cliente", Telefono = "1234567890", Email = "test@example.invalid", VehiculosIds = new() { "other", "car" } });
            var initial = await sessions.GetOrCreateSession(phone);
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1"); await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", now, now.AddMinutes(1)))!;
            var session = db.Collection("whatsapp_sessions").Document(phone);
            var beforeVehicle = await vehicle.GetSnapshotAsync(); var beforeClient = await client.GetSnapshotAsync(); var beforeSession = await session.GetSnapshotAsync();
            var before = beforeVehicle.ToDictionary(); Assert.DoesNotContain(nameof(Vehiculo.ClienteNombreCompleto), before.Keys); Assert.Null(beforeVehicle.ConvertTo<Vehiculo>().ClienteNombreCompleto);
            var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
            var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
            var calls = 0; var stages = 0;
            var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
            async Task<bool> Run(long revision, bool abort) => await db.RunTransactionAsync(async tx =>
            {
                var plan = await vehicles.ReadVehicleUnlink(tx, "car", "client");
                var transition = await sessions.ReadStateUpdate(tx, phone, initial.IncarnationId, revision, "unlinked");
                var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, now, "reply");
                if (stages == 2) { Assert.NotNull(transition); Assert.Null(response); }
                if (plan == null || transition == null || response == null) return false;
                stages++; vehicles.StageVehicleUnlink(tx, plan); sessions.StageStateUpdate(tx, transition);
                WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
                if (abort) throw new InvalidOperationException("abort");
                return true;
            });
            async Task Unchanged()
            {
                Assert.Equal(beforeVehicle.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime);
                Assert.Equal(beforeClient.UpdateTime, (await client.GetSnapshotAsync()).UpdateTime);
                Assert.Equal(beforeSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
                foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
                Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
                Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents); Assert.Equal(0, calls);
            }
            Assert.False(await Run(1, false)); Assert.Equal(0, stages); await Unchanged();
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(0, true)); Assert.Equal(1, stages); await Unchanged();
            var rolledBack = (await vehicle.GetSnapshotAsync()).ToDictionary(); Assert.Equal(before.Keys.OrderBy(x => x), rolledBack.Keys.OrderBy(x => x));
            foreach (var field in before.Keys) Assert.Equal(before[field], rolledBack[field]);
            Assert.True(await Run(0, false)); Assert.Equal(2, stages);
            var snapshot = await vehicle.GetSnapshotAsync(); var unlinked = snapshot.ConvertTo<Vehiculo>(); var after = snapshot.ToDictionary();
            Assert.Equal(before.Keys.OrderBy(x => x), after.Keys.OrderBy(x => x)); Assert.DoesNotContain(nameof(Vehiculo.ClienteNombreCompleto), after.Keys); Assert.Null(unlinked.ClienteNombreCompleto);
            foreach (var field in before.Keys.Where(x => x != "ClientesIds" && (!lastPrimary || (x != "ClienteId" && x != "Estado" && x != "ClaveAsociacionHash")))) Assert.Equal(before[field], after[field]);
            Assert.Equal(lastPrimary ? "" : "owner", unlinked.ClienteId); Assert.Equal(lastPrimary ? Array.Empty<string>() : new[] { "owner" }, unlinked.ClientesIds);
            Assert.Equal(lastPrimary ? "Inactivo" : "Activo", unlinked.Estado);
            if (lastPrimary) Assert.Null(unlinked.ClaveAsociacionHash);
            else Assert.Equal("key", unlinked.ClaveAsociacionHash);
            Assert.Equal(new[] { "other" }, (await client.GetSnapshotAsync()).ConvertTo<Cliente>().VehiculosIds);
            var afterSession = await session.GetSnapshotAsync(); Assert.Equal("unlinked", afterSession.GetValue<string>("CurrentState")); Assert.Equal(1L, afterSession.GetValue<long>("Revision"));
            Assert.Equal("Completed", (await Assert.Single(messages, x => x.GetValue<string>("Id") == "one").Reference.GetSnapshotAsync()).GetValue<string>("State"));
            Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier")); Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
            var committedVehicle = await vehicle.GetSnapshotAsync(); var committedClient = await client.GetSnapshotAsync(); var committedSession = await session.GetSnapshotAsync();
            Assert.False(await Run(1, false)); Assert.Equal(2, stages);
            Assert.Equal(committedVehicle.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime); Assert.Equal(committedClient.UpdateTime, (await client.GetSnapshotAsync()).UpdateTime); Assert.Equal(committedSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
            Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
            Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
            Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State); Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
        }
    }

    [LocalFirestoreFact]
    public async Task KeyRotationSessionAndResponseShareTransaction()
    {
        const string phone = "5491112345678"; const string plaintext = "plaintext-key";
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var db = NewDatabase(); var vehicles = new VehiculoService(db);
        var sessions = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var vehicle = db.Collection("vehiculos").Document("car");
        await vehicle.SetAsync(new Vehiculo { Id = "car", Patente = "AB123CD", TipoVehiculo = "Auto", Marca = "Toyota", Modelo = "Corolla", Color = "Blanco", Estado = "Activo", ClienteId = "owner", ClientesIds = new() { "owner", "other" }, ClaveAsociacionHash = "old" });
        await vehicle.UpdateAsync("UnknownField", "keep"); var hash = VehiculoService.HashClaveAsociacion(plaintext);
        var initial = await sessions.GetOrCreateSession(phone);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1"); await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", now, now.AddMinutes(1)))!;
        var session = db.Collection("whatsapp_sessions").Document(phone);
        var beforeVehicle = await vehicle.GetSnapshotAsync(); var beforeSession = await session.GetSnapshotAsync(); var before = beforeVehicle.ToDictionary();
        var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var calls = 0; var stages = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Assert.Equal(phone, to); Assert.Equal("reply", text); calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        async Task<bool> Run(long revision, string owner, bool abort) => await db.RunTransactionAsync(async tx =>
        {
            var plan = await vehicles.ReadKeyRotation(tx, "car", owner, hash);
            var transition = await sessions.ReadStateUpdate(tx, phone, initial.IncarnationId, revision, "rotated");
            var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, now, "reply");
            if (stages == 2) { Assert.NotNull(plan); Assert.NotNull(transition); Assert.Null(response); }
            if (plan == null || transition == null || response == null) return false;
            stages++; vehicles.StageKeyRotation(tx, plan); sessions.StageStateUpdate(tx, transition);
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            if (abort) throw new InvalidOperationException("abort");
            return true;
        });
        async Task Unchanged()
        {
            Assert.Equal(beforeVehicle.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(beforeSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
            foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents); Assert.Equal(0, calls);
        }
        Assert.False(await Run(1, "owner", false)); Assert.Equal(0, stages); await Unchanged();
        Assert.False(await Run(0, "other", false)); Assert.Equal(0, stages); await Unchanged();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(0, "owner", true)); Assert.Equal(1, stages); await Unchanged();
        var rolledBack = (await vehicle.GetSnapshotAsync()).ToDictionary(); Assert.Equal(before.Keys.OrderBy(x => x), rolledBack.Keys.OrderBy(x => x));
        foreach (var field in before.Keys) Assert.Equal(before[field], rolledBack[field]);
        Assert.True(await Run(0, "owner", false)); Assert.Equal(2, stages);
        var committedVehicle = await vehicle.GetSnapshotAsync(); var after = committedVehicle.ToDictionary();
        Assert.Equal(before.Keys.OrderBy(x => x), after.Keys.OrderBy(x => x)); Assert.Equal(hash, after["ClaveAsociacionHash"]);
        foreach (var field in before.Keys.Where(x => x != "ClaveAsociacionHash")) Assert.Equal(before[field], after[field]);
        Assert.DoesNotContain(after.Values, value => Equals(value, plaintext));
        var committedSession = await session.GetSnapshotAsync(); Assert.Equal("rotated", committedSession.GetValue<string>("CurrentState")); Assert.Equal(1L, committedSession.GetValue<long>("Revision"));
        Assert.Equal("Completed", (await Assert.Single(messages, x => x.GetValue<string>("Id") == "one").Reference.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier")); Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.False(await Run(1, "owner", false)); Assert.Equal(2, stages);
        Assert.Equal(committedVehicle.UpdateTime, (await vehicle.GetSnapshotAsync()).UpdateTime); Assert.Equal(committedSession.UpdateTime, (await session.GetSnapshotAsync()).UpdateTime);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
        Assert.Equal(0, calls); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0)); Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State); Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", now, now.AddMinutes(1)));
    }

    private static FirestoreDb NewDatabase() => new FirestoreDbBuilder
    {
        ProjectId = "demo-lava-" + Guid.NewGuid().ToString("N")[..16],
        EmulatorDetection = EmulatorDetection.EmulatorOnly
    }.Build();

    private static WhatsAppSession NewSession(string phone) => new()
    {
        Id = phone, CurrentState = WhatsAppFlowStates.VEHICULO_MARCA, CreatedAt = DateTime.UtcNow, LastInteraction = DateTime.UtcNow,
        TemporaryData = new Dictionary<string, string> { ["VehiculoTipo"] = "Automóvil", ["VehiculoPatente"] = "AB123CD" }
    };

    private static async Task<WhatsAppSession> Session(FirestoreDb db, string phone) =>
        (await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync()).ConvertTo<WhatsAppSession>();

    private static (WhatsAppFlowService flow, CapturingHandler outgoing) CreateFlow(
        FirestoreDb db, List<ModeloSimpleDto>? models = null, ILogger<WhatsAppFlowService>? logger = null)
    {
        var outgoing = new CapturingHandler();
        var whatsapp = new MetaWhatsAppService(new HttpClient(outgoing), Options.Create(new WhatsAppSettings
        {
            AccessToken = "test", PhoneNumberId = "test", VerifyToken = "test"
        }), NullLogger<MetaWhatsAppService>.Instance);
        var catalogue = new Mock<ICarQueryService>();
        catalogue.Setup(c => c.GetMarcasPorTipoAsync("Automóvil")).ReturnsAsync(new List<MarcaSimpleDto> { new("1", "Toyota") });
        catalogue.Setup(c => c.GetModelosAsync("1", null)).ReturnsAsync(models ?? new List<ModeloSimpleDto> { new("Corolla", "1") });
        catalogue.Setup(c => c.GetColoresComunes()).ReturnsAsync(new List<string> { "Blanco" });
        var flow = new WhatsAppFlowService(new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance), whatsapp,
            new ClienteService(db), new VehiculoService(db), new TipoDocumentoService(db), new TipoVehiculoService(db),
            new LavaderoInfoService(new ConfiguracionService(db, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new TipoServicioService(db), NullLogger<LavaderoInfoService>.Instance), catalogue.Object, logger ?? NullLogger<WhatsAppFlowService>.Instance);
        return (flow, outgoing);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string LastBody { get; private set; } = "";
        public List<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(LastBody);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
