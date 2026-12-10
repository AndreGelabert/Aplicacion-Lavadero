using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;

namespace Firebase.Tests.Integration;

public class WhatsAppOutboxIntegrationTests
{
    private static FirestoreDb Setup(string? project = null) => new FirestoreDbBuilder { ProjectId = project ?? "demo-outbox-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static async Task Create(FirestoreDb db, string account, string id, int ordinal, string sender, string text) =>
        await db.RunTransactionAsync(async tx =>
        {
            var intent = await WhatsAppOutboxPersistence.Read(db, tx, account, id, ordinal, sender, text, Now);
            WhatsAppOutboxPersistence.Stage(tx, intent);
            return true;
        });

    [LocalFirestoreFact]
    public async Task IntentIsImmutableAndSurvivesFreshClient()
    {
        var db = Setup();
        await Create(db, "a", "event", 0, "sender", " text ");
        var before = await WhatsAppOutboxPersistence.Load(db, "a", "event", 0);
        Assert.NotNull(before);
        Assert.Equal(" text ", before!.Text);
        Assert.Equal("Pending", before.State);
        Assert.Equal(Now, before.CreatedAt);
        await Create(db, "a", "event", 0, "sender", " text ");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(db, "a", "event", 0, "other", " text "));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(db, "a", "event", 0, "sender", "different"));
        Assert.Equal(before, await WhatsAppOutboxPersistence.Load(Setup(db.ProjectId), "a", "event", 0));
        await Create(db, "a", "event", 1, "sender", "other");
        await Create(db, "other", "event", 0, "sender", "other");
        Assert.Equal("other", (await WhatsAppOutboxPersistence.Load(db, "a", "event", 1))!.Text);
        Assert.Equal("other", (await WhatsAppOutboxPersistence.Load(db, "other", "event", 0))!.Text);
    }

    [LocalFirestoreFact]
    public async Task ForgedAndCrossTransactionPreparedAreRejectedWithoutWrites()
    {
        var db = Setup();
        await db.RunTransactionAsync(async tx =>
        {
            var prepared = await WhatsAppOutboxPersistence.Read(db, tx, "a", "event", 0, "s", "reply", Now);
            var forged = prepared with { Document = db.Collection("whatsapp_outbox").Document("wrong") };
            Assert.Throws<ArgumentException>(() => WhatsAppOutboxPersistence.Stage(tx, forged));
            await db.RunTransactionAsync(inner =>
            {
                Assert.Throws<ArgumentException>(() => WhatsAppOutboxPersistence.Stage(inner, prepared));
                return Task.FromResult(true);
            });
            return true;
        });
        Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        Assert.Null(await WhatsAppOutboxPersistence.Load(db, "a", "event", 0));
    }

    [LocalFirestoreFact]
    public async Task ConcurrentCreationsRemainImmutable()
    {
        var db = Setup();
        await Task.WhenAll(Create(db, "a", "same", 0, "s", "same"), Create(db, "a", "same", 0, "s", "same"));
        var same = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        var fresh = Setup(db.ProjectId);
        Assert.Equal("same", (await WhatsAppOutboxPersistence.Load(fresh, "a", "same", 0))!.Text);
        await Create(db, "a", "same", 0, "s", "same");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(db, "a", "same", 0, "s", "different"));
        Assert.Equal(same.UpdateTime, (await same.Reference.GetSnapshotAsync()).UpdateTime);

        async Task<bool> TryCreate(string text)
        {
            try { await Create(db, "a", "conflict", 0, "s", text); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var results = await Task.WhenAll(TryCreate("first"), TryCreate("second"));
        Assert.Single(results, x => x);
        Assert.Single(results, x => !x);
        var winner = results[0] ? "first" : "second";
        var loser = results[0] ? "second" : "first";
        Assert.Equal(winner, (await WhatsAppOutboxPersistence.Load(fresh, "a", "conflict", 0))!.Text);
        var snapshots = await db.Collection("whatsapp_outbox").GetSnapshotAsync();
        Assert.Equal(2, snapshots.Count);
        var conflict = Assert.Single(snapshots.Documents, x => x.GetValue<string>("EventId") == "conflict");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(db, "a", "conflict", 0, "s", loser));
        Assert.Equal(conflict.UpdateTime, (await conflict.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(winner, (await WhatsAppOutboxPersistence.Load(fresh, "a", "conflict", 0))!.Text);
    }

    [LocalFirestoreFact]
    public async Task BoundariesAndInvalidValuesNeverWrite()
    {
        var db = Setup();
        await Create(db, "a", "ascii", 0, "s", new string('x', 4096));
        await Create(db, "a", "emoji", 0, "s", new string('x', 4094) + "😀");
        foreach (var (a, id, n, sender, text) in new[] {
            ("", "e", 0, "s", "x"), ("a", "", 0, "s", "x"), ("a", "e", -1, "s", "x"),
            ("a", "e", 0, " ", "x"), ("a", "e", 0, "s", " "), ("a", "e", 0, "s", new string('x', 4097)),
            ("a", "e", 0, "s", new string('x', 4095) + "😀"), ("a", "e", 0, "s", "\ud800") })
            await Assert.ThrowsAsync<ArgumentException>(() => Create(db, a, id, n, sender, text));
        Assert.Null(await WhatsAppOutboxPersistence.Load(db, "a", "e", 0));
        Assert.Equal(new string('x', 4096), (await WhatsAppOutboxPersistence.Load(db, "a", "ascii", 0))!.Text);
        Assert.Equal(new string('x', 4094) + "😀", (await WhatsAppOutboxPersistence.Load(db, "a", "emoji", 0))!.Text);
    }

    [LocalFirestoreFact]
    public async Task ComposesWithInboxFenceAndSyntheticSessionAndRollsBack()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p");
        var stale = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
        var current = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now.AddMinutes(1), Now.AddMinutes(2)))!;
        var session = db.Collection("synthetic_session").Document("one");
        async Task<bool> Run(WhatsAppWebhookInbox.Lease lease, bool fail) => await db.RunTransactionAsync(async tx =>
        {
            var fence = await WhatsAppWebhookInbox.ReadScopedCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now.AddMinutes(1));
            if (fence == null) return false;
            var intent = await WhatsAppOutboxPersistence.Read(db, tx, "a", "one", 0, "s", "reply", Now);
            Assert.False((await tx.GetSnapshotAsync(session)).Exists);
            WhatsAppOutboxPersistence.Stage(tx, intent);
            tx.Create(session, new { Count = 1L });
            WhatsAppWebhookInbox.StageScopedCompletion(tx, fence);
            if (fail) throw new InvalidOperationException("rollback");
            return true;
        });
        Assert.False(await Run(stale, false));
        Assert.Null(await WhatsAppOutboxPersistence.Load(db, "a", "one", 0));
        Assert.False((await session.GetSnapshotAsync()).Exists);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(current, true));
        Assert.Null(await WhatsAppOutboxPersistence.Load(db, "a", "one", 0));
        Assert.False((await session.GetSnapshotAsync()).Exists);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now.AddMinutes(1), Now.AddMinutes(2)));
        Assert.True(await Run(current, false));
        Assert.Equal(1L, (await session.GetSnapshotAsync()).GetValue<long>("Count"));
        Assert.Equal("reply", (await WhatsAppOutboxPersistence.Load(Setup(db.ProjectId), "a", "one", 0))!.Text);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now.AddMinutes(1), Now.AddMinutes(2)));
    }
}
