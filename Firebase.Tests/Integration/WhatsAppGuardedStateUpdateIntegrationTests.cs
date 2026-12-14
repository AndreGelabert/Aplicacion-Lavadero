using System.Reflection;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Firebase.Tests.Integration;

public class WhatsAppGuardedStateUpdateIntegrationTests
{
    [LocalFirestoreFact]
    public async Task GuardedStateUsesImmutableSnapshotAndFrozenTimeWhileLegacyUsesWallClock()
    {
        var db = new FirestoreDbBuilder { ProjectId = "demo-state-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        const string phone = "5491112345678";
        var now = new DateTime(2030, 1, 8, 12, 1, 0, DateTimeKind.Utc);
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var initial = await service.GetOrCreateSession(phone);
        var reference = db.Collection("whatsapp_sessions").Document(phone);
        await reference.UpdateAsync(new Dictionary<string, object> { ["ClienteId"] = "owner", ["CurrentState"] = "confirm",
            ["TemporaryData"] = new Dictionary<string, string> { ["vehiculo_modificar_id"] = "car", ["unrelated"] = "keep" } });
        var before = await reference.GetSnapshotAsync();
        var read = typeof(WhatsAppSessionService).GetMethod("ReadGuardedStateUpdate", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(read);
        async Task<WhatsAppSessionService.StateUpdate?> Read(Transaction tx, string incarnation, long revision)
        {
            var task = (Task<WhatsAppSessionService.StateUpdate?>)read.Invoke(service, new object[] { tx, phone, incarnation, revision, "next", now })!;
            return await task;
        }
        foreach (var (incarnation, revision) in new[] { ("old", initial.Revision), (initial.IncarnationId!, initial.Revision + 1) })
            Assert.Null(await db.RunTransactionAsync(tx => Read(tx, incarnation, revision)));
        Assert.Equal(before.UpdateTime, (await reference.GetSnapshotAsync()).UpdateTime);
        await db.RunTransactionAsync(async tx => {
            var plan = await Read(tx, initial.IncarnationId!, initial.Revision);
            Assert.NotNull(plan); Assert.Equal("confirm", plan.OriginalState);
            var owner = plan.GetType().GetProperty("OriginalClientId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plan);
            var draft = (IReadOnlyDictionary<string, string>)plan.GetType().GetProperty("Draft", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plan)!;
            Assert.Equal("owner", owner); Assert.Equal("car", draft["vehiculo_modificar_id"]);
            Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)draft)["vehiculo_modificar_id"] = "other");
            service.StageStateUpdate(tx, plan);
            Assert.Throws<InvalidOperationException>(() => service.StageStateUpdate(tx, plan));
            return true;
        });
        var saved = await reference.GetSnapshotAsync();
        Assert.Equal("owner", saved.GetValue<string>("ClienteId")); Assert.Equal("next", saved.GetValue<string>("CurrentState"));
        Assert.Equal(initial.Revision + 1, saved.GetValue<long>("Revision")); Assert.Equal(now, saved.GetValue<DateTime>("LastInteraction"));
        Assert.Equal(before.GetValue<Dictionary<string, object>>("TemporaryData"), saved.GetValue<Dictionary<string, object>>("TemporaryData"));
        var lower = DateTime.UtcNow.AddSeconds(-1);
        Assert.True(await service.TryUpdateState(phone, initial.IncarnationId!, initial.Revision + 1, "legacy"));
        var legacy = await reference.GetSnapshotAsync();
        Assert.InRange(legacy.GetValue<DateTime>("LastInteraction"), lower, DateTime.UtcNow.AddSeconds(1));
        Assert.Equal("owner", legacy.GetValue<string>("ClienteId")); Assert.Equal(initial.Revision + 2, legacy.GetValue<long>("Revision"));
    }
}
