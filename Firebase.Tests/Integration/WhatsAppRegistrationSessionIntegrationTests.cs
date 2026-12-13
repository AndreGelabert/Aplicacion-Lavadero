using System.Reflection;
using Firebase.Models.WhatsApp;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Firebase.Tests.Integration;

public class WhatsAppRegistrationSessionIntegrationTests
{
    [LocalFirestoreFact]
    public async Task RegistrationAssociationUsesGuardedDraftAndCleansOnlyRegistrationData()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-reg-session-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        const string phone = "5491112345678";
        var now = new DateTime(2030, 1, 8, 12, 1, 0, DateTimeKind.Utc);
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var initial = await service.GetOrCreateSession(phone);
        var reference = db.Collection("whatsapp_sessions").Document(phone);
        await reference.UpdateAsync(new Dictionary<string, object> {
            ["CurrentState"] = WhatsAppFlowStates.VEHICULO_CONFIRMACION,
            ["TemporaryData"] = new Dictionary<string, string> { ["Nombre"] = "Ana", ["VehiculoPatente"] = "ABC123", ["RegistroInicial"] = "true", ["unrelated"] = "keep" }
        });
        var before = await reference.GetSnapshotAsync();
        var read = typeof(WhatsAppSessionService).GetMethod("ReadRegistrationAssociation", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(read);
        var stage = typeof(WhatsAppSessionService).GetMethod("StageRegistrationAssociation", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(stage);
        async Task<object?> Read(Transaction tx, string incarnation, long revision)
        {
            var task = (Task)read.Invoke(service, new object[] { tx, phone, incarnation, revision, "client", now })!;
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task);
        }
        foreach (var (incarnation, revision) in new[] { ("old", initial.Revision), (initial.IncarnationId!, initial.Revision + 1) })
            Assert.Null(await db.RunTransactionAsync(tx => Read(tx, incarnation, revision)));
        Assert.Equal(before.UpdateTime, (await reference.GetSnapshotAsync()).UpdateTime);
        await db.RunTransactionAsync(async tx => {
            var plan = await Read(tx, initial.IncarnationId!, initial.Revision);
            Assert.NotNull(plan);
            var draft = (IReadOnlyDictionary<string, string>)plan.GetType().GetProperty("Draft", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plan)!;
            Assert.Equal("Ana", draft["Nombre"]); Assert.Equal("ABC123", draft["VehiculoPatente"]);
            stage.Invoke(service, new[] { tx, plan });
            return true;
        });
        var saved = await reference.GetSnapshotAsync();
        Assert.Equal("client", saved.GetValue<string>("ClienteId"));
        Assert.Equal(WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, saved.GetValue<string>("CurrentState"));
        Assert.Equal(initial.Revision + 1, saved.GetValue<long>("Revision")); Assert.Equal(now, saved.GetValue<DateTime>("LastInteraction"));
        var temp = saved.GetValue<Dictionary<string, object>>("TemporaryData");
        Assert.Equal("keep", temp["unrelated"]); Assert.False(temp.ContainsKey("Nombre")); Assert.False(temp.ContainsKey("VehiculoPatente")); Assert.False(temp.ContainsKey("RegistroInicial"));
    }
}
