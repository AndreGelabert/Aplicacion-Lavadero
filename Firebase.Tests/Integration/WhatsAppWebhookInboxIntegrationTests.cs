using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using System.Security.Cryptography;
using System.Text;

namespace Firebase.Tests.Integration;

public class WhatsAppWebhookInboxIntegrationTests
{
    private static FirestoreDb Setup() => new FirestoreDbBuilder { ProjectId = "demo-inbox-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
    private static DocumentReference Doc(FirestoreDb db, string id) => db.Collection("whatsapp_inbox").Document(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))));

    [LocalFirestoreFact]
    public async Task ScopedClaimedPayloadIsExactAndReadOnlyAcrossLeaseStates()
    {
        var db = Setup();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const string payload = "{ \"unknown\": [ 1, 2 ],\n  \"message\": \"hello\" }";
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", payload);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "{}");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1)))!;

        async Task<string?> Read(string account, string sender, string id, string token, long generation, DateTime at) =>
            await db.RunTransactionAsync(tx => WhatsAppWebhookInbox.ReadScopedClaimedPayload(db, tx, account, sender, id, token, generation, at));
        async Task AssertUnchanged(Func<Task> reads)
        {
            var collections = new[] { "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" };
            var before = new List<DocumentSnapshot>();
            foreach (var name in collections) before.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
            await reads();
            var after = new List<DocumentSnapshot>();
            foreach (var name in collections) after.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
            Assert.Equal(before.Count, after.Count);
            foreach (var snapshot in before)
            {
                var current = Assert.Single(after, x => x.Reference.Path == snapshot.Reference.Path);
                Assert.Equal(snapshot.UpdateTime, current.UpdateTime);
                Assert.Equal(snapshot.ToDictionary(), current.ToDictionary());
            }
        }

        await AssertUnchanged(async () =>
        {
            Assert.Equal(payload, await Read("a", "s", "one", lease.Token, lease.Generation, now));
            Assert.Null(await Read("other", "s", "one", lease.Token, lease.Generation, now));
            Assert.Null(await Read("a", "other", "one", lease.Token, lease.Generation, now));
            Assert.Null(await Read("a", "s", "missing", lease.Token, lease.Generation, now));
            Assert.Null(await Read("a", "s", "one", "wrong", lease.Generation, now));
            Assert.Null(await Read("a", "s", "one", lease.Token, lease.Generation + 1, now));
            Assert.Null(await Read("a", "s", "one", lease.Token, lease.Generation, now.AddMinutes(1)));
            Assert.Null(await Read("a", "s", "two", lease.Token, lease.Generation, now));
        });
        Assert.True(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", lease.Token, lease.Generation, now));
        await AssertUnchanged(async () => Assert.Null(await Read("a", "s", "one", lease.Token, lease.Generation, now)));
    }

    [LocalFirestoreFact]
    public async Task ScopedCompletionComposesSyntheticEffectsAndRollsBack()
    {
        var db = Setup();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1)))!;
        var business = db.Collection("synthetic_business").Document("one");
        var outbox = db.Collection("synthetic_outbox").Document("one");
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx =>
        {
            var fence = await WhatsAppWebhookInbox.ReadScopedCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, now);
            Assert.NotNull(fence);
            await tx.GetSnapshotAsync(business);
            tx.Create(business, new { Count = 1L });
            tx.Create(outbox, new { State = "Pending" });
            WhatsAppWebhookInbox.StageScopedCompletion(tx, fence!);
            throw new InvalidOperationException("rollback");
#pragma warning disable CS0162
            return true;
#pragma warning restore CS0162
        }));
        Assert.False((await business.GetSnapshotAsync()).Exists);
        Assert.False((await outbox.GetSnapshotAsync()).Exists);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now, now.AddMinutes(1)));
        Assert.True(await db.RunTransactionAsync(async tx =>
        {
            var fence = await WhatsAppWebhookInbox.ReadScopedCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, now);
            Assert.NotNull(fence);
            Assert.False((await tx.GetSnapshotAsync(business)).Exists);
            tx.Create(business, new { Count = 1L });
            tx.Create(outbox, new { State = "Pending" });
            WhatsAppWebhookInbox.StageScopedCompletion(tx, fence!);
            return true;
        }));
        Assert.Equal(1L, (await business.GetSnapshotAsync()).GetValue<long>("Count"));
        Assert.Equal("Pending", (await outbox.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now, now.AddMinutes(1)));
        Assert.False(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", lease.Token, lease.Generation, now));
    }

    [LocalFirestoreFact]
    public async Task ScopedStaleFenceDoesNotStageSyntheticEffects()
    {
        var db = Setup();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
        var stale = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1)))!;
        var current = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now.AddMinutes(1), now.AddMinutes(2)))!;
        var business = db.Collection("synthetic_business").Document("one");
        var outbox = db.Collection("synthetic_outbox").Document("one");
        Assert.False(await db.RunTransactionAsync(async tx =>
        {
            var fence = await WhatsAppWebhookInbox.ReadScopedCompletion(db, tx, "a", "s", "one", stale.Token, stale.Generation, now.AddMinutes(1));
            if (fence == null) return false;
            tx.Create(business, new { Count = 1L });
            tx.Create(outbox, new { State = "Pending" });
            WhatsAppWebhookInbox.StageScopedCompletion(tx, fence);
            return true;
        }));
        Assert.False((await business.GetSnapshotAsync()).Exists);
        Assert.False((await outbox.GetSnapshotAsync()).Exists);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now.AddMinutes(1), now.AddMinutes(2)));
        Assert.True(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", current.Token, current.Generation, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task ScopedConflictRetryCommitsSyntheticEffectsOnce()
    {
        var db = Setup();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1)))!;
        var business = db.Collection("synthetic_business").Document("one");
        var outbox = db.Collection("synthetic_outbox").Document("one");
        await business.SetAsync(new { Count = 0L });
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var readers = 0;
        async Task<bool> Run() => await db.RunTransactionAsync(async tx =>
        {
            Interlocked.Increment(ref attempts);
            var fence = await WhatsAppWebhookInbox.ReadScopedCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, now);
            if (fence == null) return false;
            var count = (await tx.GetSnapshotAsync(business)).GetValue<long>("Count");
            if (Interlocked.Increment(ref readers) == 2) bothRead.TrySetResult();
            await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(15));
            tx.Update(business, "Count", count + 1);
            tx.Create(outbox, new { State = "Pending" });
            WhatsAppWebhookInbox.StageScopedCompletion(tx, fence);
            return true;
        });
        var results = await Task.WhenAll(Run(), Run());
        Assert.Single(results.Where(x => x));
        Assert.Single(results.Where(x => !x));
        Assert.True(attempts >= 3);
        Assert.Equal(1L, (await business.GetSnapshotAsync()).GetValue<long>("Count"));
        Assert.Equal("Pending", (await outbox.GetSnapshotAsync()).GetValue<string>("State"));
        Assert.Single((await db.Collection("synthetic_outbox").GetSnapshotAsync()).Documents);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task ScopedHeadClaimsRecoverAndFenceCompletion()
    {
        var db = Setup();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "other", "three", "p3");
        await WhatsAppWebhookInbox.RegisterScoped(db, "b", "s", "four", "p4");
        var claims = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1))));
        var first = Assert.Single(claims.Where(x => x != null))!;
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now, now.AddMinutes(1)));
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "other", "three", now, now.AddMinutes(1)));
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "b", "s", "four", now, now.AddMinutes(1)));
        Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, (await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1")).Result);
        var restarted = new FirestoreDbBuilder { ProjectId = db.ProjectId, EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        var second = await WhatsAppWebhookInbox.ClaimScoped(restarted, "a", "s", "one", now.AddMinutes(1), now.AddMinutes(2));
        Assert.NotNull(second);
        Assert.True(second!.Generation > first.Generation);
        Assert.NotEqual(first.Token, second.Token);
        Assert.False(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", first.Token, first.Generation, now.AddMinutes(1)));
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now.AddMinutes(1), now.AddMinutes(2)));
        Assert.True(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", second.Token, second.Generation, now.AddMinutes(1)));
        Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, (await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1")).Result);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(restarted, "a", "s", "two", now.AddMinutes(1), now.AddMinutes(2)));
        Assert.Equal(3L, (await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "five", "p5")).Sequence);
    }

    [LocalFirestoreFact]
    public async Task ScopedRegistrationPreservesHeadAndRestartedSequence()
    {
        var db = Setup();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        var lease = await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1));
        Assert.NotNull(lease);
        Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, (await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1")).Result);
        Assert.Equal(2L, (await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2")).Sequence);
        var restarted = new FirestoreDbBuilder { ProjectId = db.ProjectId, EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(restarted, "a", "s", "two", now, now.AddMinutes(1)));
        Assert.True(await WhatsAppWebhookInbox.CompleteScoped(restarted, "a", "s", "one", lease!.Token, lease.Generation, now));
        Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, (await WhatsAppWebhookInbox.RegisterScoped(restarted, "a", "s", "one", "p1")).Result);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(restarted, "a", "s", "one", now.AddMinutes(2), now.AddMinutes(3)));
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(restarted, "a", "s", "two", now, now.AddMinutes(1)));
        Assert.Equal(3L, (await WhatsAppWebhookInbox.RegisterScoped(restarted, "a", "s", "three", "p3")).Sequence);
    }

    [LocalFirestoreFact]
    public async Task ScopedInvalidClaimsAndCompletionsLeaveStateUntouched()
    {
        var db = Setup();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
        var lease = await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1));
        Assert.NotNull(lease);
        var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        var counter = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now));
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", "", 1, now));
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now, now.AddMinutes(1)));
        Assert.False(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", "wrong", lease!.Generation, now));
        Assert.False(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", lease.Token, lease.Generation + 1, now));
        Assert.False(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", lease.Token, lease.Generation, now.AddMinutes(1)));
        foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(counter.UpdateTime, (await counter.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.True(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", lease.Token, lease.Generation, now));
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now, now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task ScopedCorruptHeadFailsClosedForRegistrationClaimAndCompletion()
    {
        var db = Setup();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        var lease = await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1));
        var counter = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents).Reference;
        await counter.UpdateAsync("Head", 3L);
        var before = await counter.GetSnapshotAsync();
        Assert.Equal(WhatsAppWebhookInbox.Result.Corrupt, (await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2")).Result);
        await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "one", lease!.Token, lease.Generation, now));
        Assert.Equal(before.UpdateTime, (await counter.GetSnapshotAsync()).UpdateTime);
        Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task ScopedRegistrationSequencesAreAtomicAndIsolated()
    {
        var db = Setup();
        var duplicate = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id", "payload")));
        Assert.Single(duplicate.Where(x => x.Result == WhatsAppWebhookInbox.Result.Created));
        Assert.Single(duplicate.Where(x => x.Result == WhatsAppWebhookInbox.Result.Duplicate));
        Assert.All(duplicate, x => Assert.Equal  (1L, x.Sequence));
        var pair = await Task.WhenAll(WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id2", "p2"), WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id3", "p3"));
        Assert.All(pair, x => Assert.Equal(WhatsAppWebhookInbox.Result.Created, x.Result));
        Assert.Equal(new long?[] { 2, 3 }, pair.Select(x => x.Sequence).OrderBy(x => x));
        var other = await WhatsAppWebhookInbox.RegisterScoped(db, "other", "sender", "id", "different");
        Assert.Equal(WhatsAppWebhookInbox.Result.Created, other.Result); Assert.Equal(1L, other.Sequence);
        Assert.Equal(WhatsAppWebhookInbox.Result.Conflict, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "other", "id", "payload")).Result);
        Assert.Equal(WhatsAppWebhookInbox.Result.Conflict, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id", "Payload")).Result);
        foreach (var input in new[] { ("", "sender", "id", "p"), ("account", "", "id", "p"), ("account", "sender", "a/b", "p"), ("account", "sender", "id", "") })
            await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.RegisterScoped(db, input.Item1, input.Item2, input.Item3, input.Item4));
        var next = await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id4", "p4");
        Assert.Equal(WhatsAppWebhookInbox.Result.Created, next.Result); Assert.Equal(4L, next.Sequence);
        var otherSender = await WhatsAppWebhookInbox.RegisterScoped(db, "account", "other", "id5", "p5");
        Assert.Equal(1L, otherSender.Sequence);
    }

    [LocalFirestoreFact]
    public async Task MissingConversationCounterFailsClosed()
    {
        var db = Setup();
        Assert.Equal(1L, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id1", "p1")).Sequence);
        Assert.Equal(2L, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id2", "p2")).Sequence);
        var counter = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents).Reference;
        await counter.DeleteAsync();
        var rejected = await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id3", "p3");
        Assert.Equal(WhatsAppWebhookInbox.Result.Corrupt, rejected.Result); Assert.Null(rejected.Sequence);
        Assert.Equal(1L, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id1", "p1")).Sequence);
        Assert.Equal(2L, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id2", "p2")).Sequence);
        await counter.SetAsync(new Dictionary<string, object> { ["Account"] = "account", ["Sender"] = "sender", ["Sequence"] = 2L });
        var next = await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id3", "p3");
        Assert.Equal(WhatsAppWebhookInbox.Result.Created, next.Result); Assert.Equal(3L, next.Sequence);
    }

    [LocalFirestoreFact]
    public async Task StaleConversationCounterFailsClosed()
    {
        var db = Setup();
        Assert.Equal(1L, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id1", "p1")).Sequence);
        Assert.Equal(2L, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id2", "p2")).Sequence);
        var counter = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents).Reference;
        await counter.UpdateAsync("Sequence", 1L);
        var rejected = await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id3", "p3");
        Assert.Equal(WhatsAppWebhookInbox.Result.Corrupt, rejected.Result); Assert.Null(rejected.Sequence);
        Assert.Equal(1L, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id1", "p1")).Sequence);
        Assert.Equal(2L, (await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id2", "p2")).Sequence);
        await counter.UpdateAsync("Sequence", 2L);
        var next = await WhatsAppWebhookInbox.RegisterScoped(db, "account", "sender", "id3", "p3");
        Assert.Equal(WhatsAppWebhookInbox.Result.Created, next.Result); Assert.Equal(3L, next.Sequence);
    }

    [LocalFirestoreFact]
    public async Task DuplicateAndConflictLeaveOriginalUntouched()
    {
        var db = Setup(); var doc = Doc(db, "wamid.test=");
        Assert.Equal(WhatsAppWebhookInbox.Result.Created, await WhatsAppWebhookInbox.Register(db, "wamid.test=", "payload"));
        var before = await doc.GetSnapshotAsync();
        Assert.Equal("Pending", before.GetValue<string>("State"));
        Assert.Equal("payload", before.GetValue<string>("Payload"));
        Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, await WhatsAppWebhookInbox.Register(db, "wamid.test=", "payload"));
        Assert.Equal(WhatsAppWebhookInbox.Result.Conflict, await WhatsAppWebhookInbox.Register(db, "wamid.test=", "other"));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Single((await db.Collection("whatsapp_inbox").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task ClaimsAreFencedAndRegistrationRemainsIdempotent()
    {
        var db = Setup(); const string id = "wamid.claim"; var doc = Doc(db, id);
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WhatsAppWebhookInbox.Register(db, id, "payload");
        var claims = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => WhatsAppWebhookInbox.Claim(db, id, now, now.AddMinutes(1))));
        var first = Assert.Single(claims.Where(x => x != null))!;
        Assert.Null(await WhatsAppWebhookInbox.Claim(db, id, now, now.AddMinutes(1)));
        var before = await doc.GetSnapshotAsync();
        Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, await WhatsAppWebhookInbox.Register(db, id, "payload"));
        Assert.Equal(WhatsAppWebhookInbox.Result.Conflict, await WhatsAppWebhookInbox.Register(db, id, "other"));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        var second = await WhatsAppWebhookInbox.Claim(db, id, now.AddMinutes(1), now.AddMinutes(2));
        Assert.NotNull(second); Assert.True(second!.Generation > first.Generation); Assert.NotEqual(first.Token, second.Token);
        before = await doc.GetSnapshotAsync();
        Assert.False(await WhatsAppWebhookInbox.Complete(db, id, first.Token, first.Generation, now.AddMinutes(1)));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.True(await WhatsAppWebhookInbox.Complete(db, id, second.Token, second.Generation, now.AddMinutes(1)));
        before = await doc.GetSnapshotAsync();
        Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, await WhatsAppWebhookInbox.Register(db, id, "payload"));
        Assert.Equal(WhatsAppWebhookInbox.Result.Conflict, await WhatsAppWebhookInbox.Register(db, id, "other"));
        Assert.Null(await WhatsAppWebhookInbox.Claim(db, id, now.AddMinutes(3), now.AddMinutes(4)));
        Assert.False(await WhatsAppWebhookInbox.Complete(db, id, second.Token, second.Generation, now.AddMinutes(1)));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task LegacyPendingAndCompletionExpiryBoundary()
    {
        var db = Setup(); const string id = "wamid.legacy"; var doc = Doc(db, id);
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // Exact three-field record created by the previous Register implementation.
        await doc.SetAsync(new Dictionary<string, object> { ["Id"] = id, ["Payload"] = "payload", ["State"] = "Pending" });
        var before = await doc.GetSnapshotAsync();
        Assert.Equal(WhatsAppWebhookInbox.Result.Duplicate, await WhatsAppWebhookInbox.Register(db, id, "payload"));
        Assert.Equal(WhatsAppWebhookInbox.Result.Conflict, await WhatsAppWebhookInbox.Register(db, id, "other"));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        var first = await WhatsAppWebhookInbox.Claim(db, id, now, now.AddMinutes(1));
        Assert.NotNull(first);
        before = await doc.GetSnapshotAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.Complete(db, id, first!.Token, first.Generation, DateTime.SpecifyKind(now, DateTimeKind.Unspecified)));
        Assert.False(await WhatsAppWebhookInbox.Complete(db, id, first!.Token, first.Generation, now.AddMinutes(1)));
        Assert.False(await WhatsAppWebhookInbox.Complete(db, id, first.Token, first.Generation, now.AddMinutes(2)));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        var second = await WhatsAppWebhookInbox.Claim(db, id, now.AddMinutes(1), now.AddMinutes(2));
        Assert.NotNull(second);
        before = await doc.GetSnapshotAsync();
        Assert.False(await WhatsAppWebhookInbox.Complete(db, id, first.Token, first.Generation, now.AddMinutes(1)));
        Assert.False(await WhatsAppWebhookInbox.Complete(db, id, second!.Token, first.Generation, now.AddMinutes(1)));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.True(await WhatsAppWebhookInbox.Complete(db, id, second.Token, second.Generation, now.AddMinutes(2).AddTicks(-10)));
    }

    [LocalFirestoreFact]
    public async Task MalformedLifecycleNeverWrites()
    {
        var db = Setup(); const string id = "wamid.badclaim"; var doc = Doc(db, id);
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await doc.SetAsync(new Dictionary<string, object> { ["Id"] = id, ["Payload"] = "payload", ["State"] = "Claimed", ["Generation"] = 1L });
        var before = await doc.GetSnapshotAsync();
        Assert.Equal(WhatsAppWebhookInbox.Result.Corrupt, await WhatsAppWebhookInbox.Register(db, id, "payload"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppWebhookInbox.Claim(db, id, now, now.AddMinutes(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppWebhookInbox.Complete(db, id, "bad", 1, now));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.Claim(db, id, now, now));
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.Claim(db, id, DateTime.SpecifyKind(now, DateTimeKind.Unspecified), now.AddMinutes(1)));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task ConcurrentRegistrationCreatesOneRecord()
    {
        var db = Setup();
        var results = await Task.WhenAll(WhatsAppWebhookInbox.Register(db, "wamid.concurrent", "payload"), WhatsAppWebhookInbox.Register(db, "wamid.concurrent", "payload"));
        Assert.Single(results.Where(x => x == WhatsAppWebhookInbox.Result.Created));
        Assert.Single(results.Where(x => x == WhatsAppWebhookInbox.Result.Duplicate));
        Assert.Single((await db.Collection("whatsapp_inbox").GetSnapshotAsync()).Documents);
    }

    [LocalFirestoreFact]
    public async Task InvalidInputAndCorruptionDoNotWrite()
    {
        var db = Setup();
        foreach (var id in new[] { "", "a/b", "a b", new string('a', 513), "ñ" })
            await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.Register(db, id, "payload"));
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.Register(db, "ok", ""));
        Assert.Empty((await db.Collection("whatsapp_inbox").GetSnapshotAsync()).Documents);
        var doc = Doc(db, "wamid.corrupt");
        foreach (var data in new[] {
            new Dictionary<string, object> { ["State"] = "Pending" },
            new Dictionary<string, object> { ["State"] = "Pending", ["Id"] = "wrong", ["Payload"] = "payload" },
            new Dictionary<string, object> { ["State"] = "Done", ["Id"] = "wamid.corrupt", ["Payload"] = "payload" },
            new Dictionary<string, object> { ["State"] = "Pending", ["Id"] = "wamid.corrupt", ["Payload"] = 42L }
        })
        {
            await doc.SetAsync(data); var before = await doc.GetSnapshotAsync();
            Assert.Equal(WhatsAppWebhookInbox.Result.Corrupt, await WhatsAppWebhookInbox.Register(db, "wamid.corrupt", "payload"));
            Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        }
    }
}
