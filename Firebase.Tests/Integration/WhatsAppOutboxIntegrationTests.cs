using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;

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
    public async Task DispatchersCompeteAndAcceptedNeverResendsAcrossFreshInstances()
    {
        var db = Setup();
        await Create(db, "a", "event", 0, "recipient", "reply");
        var calls = 0;
        Task<bool> Send(string to, string text, CancellationToken ct)
        {
            Assert.Equal("recipient", to);
            Assert.Equal("reply", text);
            Interlocked.Increment(ref calls);
            return Task.FromResult(true);
        }
        WhatsAppOutboxDispatcher Make() => new(Setup(db.ProjectId), "a", Send, TimeSpan.FromMinutes(2));
        Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await Make().Dispatch("other", "event", 0));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "event", 0))!.State);
        Assert.Equal(0, calls);
        var first = Make();
        var second = Make();
        var results = await Task.WhenAll(first.Dispatch("a", "event", 0), second.Dispatch("a", "event", 0));
        Assert.Single(results, x => x == WhatsAppOutboxDispatcher.Result.Accepted);
        Assert.Single(results, x => x == WhatsAppOutboxDispatcher.Result.PendingNotClaimed);
        Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(Setup(db.ProjectId), "a", "event", 0))!.State);
        for (var i = 0; i < 3; i++)
            Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await Make().Dispatch("a", "event", 0));
        Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(Setup(db.ProjectId), "a", "event", 0))!.State);
    }

    [LocalFirestoreFact]
    public async Task AmbiguousDispatchRemainsUnknownAcrossFreshInstances()
    {
        var db = Setup();
        foreach (var throws in new[] { false, true })
        {
            var id = throws ? "throws" : "false";
            await Create(db, "a", id, 0, "recipient", "reply");
            var calls = 0;
            Task<bool> Send(string to, string text, CancellationToken ct)
            {
                Assert.Equal("recipient", to);
                Assert.Equal("reply", text);
                Interlocked.Increment(ref calls);
                if (throws) throw new InvalidOperationException("uncertain");
                return Task.FromResult(false);
            }
            WhatsAppOutboxDispatcher Make() => new(Setup(db.ProjectId), "a", Send, TimeSpan.FromMinutes(2));
            Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await Make().Dispatch("a", id, 0));
            Assert.Equal(1, calls);
            Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.Load(Setup(db.ProjectId), "a", id, 0))!.State);
            for (var i = 0; i < 3; i++)
                Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await Make().Dispatch("a", id, 0));
            Assert.Equal(1, calls);
            Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.Load(Setup(db.ProjectId), "a", id, 0))!.State);
        }
    }

    [LocalFirestoreFact]
    public async Task ExpiredClaimReclaimsWithHigherGenerationAndRejectsStaleTransitions()
    {
        var db = Setup();
        await Create(db, "a", "expired", 0, "s", "reply");
        var stale = (await WhatsAppOutboxPersistence.Claim(db, "a", "expired", 0, Now, Now.AddMinutes(1)))!;
        var current = (await WhatsAppOutboxPersistence.Claim(db, "a", "expired", 0, Now.AddMinutes(1), Now.AddMinutes(2)))!;
        Assert.True(current.Generation > stale.Generation);
        var doc = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
        var before = await doc.GetSnapshotAsync();
        Assert.False(await WhatsAppOutboxPersistence.BeginSend(db, "a", "expired", 0, stale.Token, stale.Generation, Now.AddMinutes(1)));
        Assert.False(await WhatsAppOutboxPersistence.MarkAccepted(db, "a", "expired", 0, stale.Token, stale.Generation, Now.AddMinutes(1)));
        Assert.False(await WhatsAppOutboxPersistence.MarkFailed(db, "a", "expired", 0, stale.Token, stale.Generation, Now.AddMinutes(1), WhatsAppOutboxPersistence.Failure.Permanent));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "expired", 0, current.Token, current.Generation, Now.AddMinutes(1)));
        before = await doc.GetSnapshotAsync();
        Assert.False(await WhatsAppOutboxPersistence.MarkAccepted(db, "a", "expired", 0, stale.Token, stale.Generation, Now.AddMinutes(1)));
        Assert.False(await WhatsAppOutboxPersistence.MarkFailed(db, "a", "expired", 0, stale.Token, stale.Generation, Now.AddMinutes(1), WhatsAppOutboxPersistence.Failure.Temporary));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
    }

    [LocalFirestoreFact]
    public async Task UnknownNeverReclaimsAcrossFreshClientAndRejectsWrongToken()
    {
        var db = Setup();
        await Create(db, "a", "unknown", 0, "s", "reply");
        var lease = (await WhatsAppOutboxPersistence.Claim(db, "a", "unknown", 0, Now, Now.AddMinutes(1)))!;
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "unknown", 0, lease.Token, lease.Generation, Now));
        var fresh = Setup(db.ProjectId);
        var doc = Assert.Single((await fresh.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
        var before = await doc.GetSnapshotAsync();
        Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.Load(fresh, "a", "unknown", 0))!.State);
        Assert.Null(await WhatsAppOutboxPersistence.Claim(fresh, "a", "unknown", 0, Now.AddDays(1), Now.AddDays(2)));
        Assert.False(await WhatsAppOutboxPersistence.MarkAccepted(fresh, "a", "unknown", 0, new string('0', 64), lease.Generation, Now));
        Assert.False(await WhatsAppOutboxPersistence.MarkFailed(fresh, "a", "unknown", 0, new string('0', 64), lease.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
        Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.Load(fresh, "a", "unknown", 0))!.State);
    }

    [LocalFirestoreFact]
    public async Task MalformedLifecycleMetadataFailsClosedWithoutWrites()
    {
        var db = Setup();
        foreach (var (id, field, value) in new (string, string, object)[] {
            ("token", "Token", "bad"), ("generation", "Generation", 0L),
            ("expiry", "LeaseExpiry", "not a timestamp"), ("missing", "Token", FieldValue.Delete),
            ("state", "State", "unexpected") })
        {
            await Create(db, "a", id, 0, "s", "reply");
            var lease = (await WhatsAppOutboxPersistence.Claim(db, "a", id, 0, Now, Now.AddMinutes(1)))!;
            var doc = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents, x => x.GetValue<string>("EventId") == id).Reference;
            await doc.UpdateAsync(field, value);
            var before = await doc.GetSnapshotAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppOutboxPersistence.Load(db, "a", id, 0));
            await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppOutboxPersistence.Claim(db, "a", id, 0, Now.AddMinutes(1), Now.AddMinutes(2)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppOutboxPersistence.BeginSend(db, "a", id, 0, lease.Token, lease.Generation, Now));
            await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppOutboxPersistence.MarkAccepted(db, "a", id, 0, lease.Token, lease.Generation, Now));
            await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppOutboxPersistence.MarkFailed(db, "a", id, 0, lease.Token, lease.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
            Assert.Equal(before.UpdateTime, (await doc.GetSnapshotAsync()).UpdateTime);
        }
    }

    [LocalFirestoreFact]
    public async Task LifecycleFencesClaimsAndPreservesUnknownAndTerminalIntents()
    {
        var db = Setup();
        await Create(db, "a", "event", 0, "s", "reply");
        var claims = await Task.WhenAll(WhatsAppOutboxPersistence.Claim(db, "a", "event", 0, Now, Now.AddMinutes(1)), WhatsAppOutboxPersistence.Claim(db, "a", "event", 0, Now, Now.AddMinutes(1)));
        var stale = Assert.Single(claims.Where(x => x != null))!;
        var current = (await WhatsAppOutboxPersistence.Claim(db, "a", "event", 0, Now.AddMinutes(1), Now.AddMinutes(2)))!;
        Assert.NotEqual(stale.Generation, current.Generation);
        Assert.False(await WhatsAppOutboxPersistence.BeginSend(db, "a", "event", 0, stale.Token, stale.Generation, Now.AddMinutes(1)));
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "event", 0, current.Token, current.Generation, Now.AddMinutes(1)));
        var fresh = Setup(db.ProjectId);
        Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.Load(fresh, "a", "event", 0))!.State);
        Assert.Null(await WhatsAppOutboxPersistence.Claim(fresh, "a", "event", 0, Now.AddDays(1), Now.AddDays(2)));
        Assert.False(await WhatsAppOutboxPersistence.BeginSend(fresh, "a", "event", 0, current.Token, current.Generation, Now.AddMinutes(1)));
        Assert.False(await WhatsAppOutboxPersistence.MarkAccepted(fresh, "a", "event", 0, stale.Token, stale.Generation, Now.AddMinutes(1)));
        Assert.True(await WhatsAppOutboxPersistence.MarkAccepted(fresh, "a", "event", 0, current.Token, current.Generation, Now.AddMinutes(1)));
        await Create(db, "a", "event", 0, "s", "reply");
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(fresh, "a", "event", 0))!.State);
        await Create(db, "a", "failure", 0, "s", "reply");
        var failure = (await WhatsAppOutboxPersistence.Claim(db, "a", "failure", 0, Now, Now.AddMinutes(1)))!;
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "failure", 0, failure.Token, failure.Generation, Now));
        Assert.False(await WhatsAppOutboxPersistence.MarkFailed(db, "a", "failure", 0, stale.Token, stale.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
        Assert.True(await WhatsAppOutboxPersistence.MarkFailed(db, "a", "failure", 0, failure.Token, failure.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
        Assert.Equal("Failed", (await WhatsAppOutboxPersistence.Load(fresh, "a", "failure", 0))!.State);
    }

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
    public async Task RealBookingSessionComposesWithInboxAndOutboxAcrossRollbackStaleAndRetry()
    {
        var db = Setup();
        const string phone = "5491112345678";
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await service.GetOrCreateSession(phone);
        await service.AssociateClienteToSession(phone, "client");
        var expected = await service.GetOrCreateSession(phone);
        var sessionDoc = db.Collection("whatsapp_sessions").Document(phone);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", Now, Now.AddMinutes(1)))!;
        var before = await sessionDoc.GetSnapshotAsync();
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var readers = 0;
        async Task<bool> Run(Firebase.Models.WhatsApp.WhatsAppSession snapshot, bool fail = false, bool race = false) => await db.RunTransactionAsync(async tx =>
        {
            if (race) Interlocked.Increment(ref attempts);
            var fence = await WhatsAppWebhookInbox.ReadScopedCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, Now);
            if (fence == null) return false;
            var booking = await service.ReadBookingTransition(tx, phone, snapshot, "choose", "cap", "draft", 10, new() { ["key"] = "vehicle" });
            if (booking == null) return false;
            var intent = await WhatsAppOutboxPersistence.Read(db, tx, "a", "one", 0, phone, "reply", Now);
            if (race)
            {
                if (Interlocked.Increment(ref readers) == 2) bothRead.TrySetResult();
                await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            service.StageBookingTransition(tx, booking);
            WhatsAppOutboxPersistence.Stage(tx, intent);
            WhatsAppWebhookInbox.StageScopedCompletion(tx, fence);
            if (fail) throw new InvalidOperationException("rollback");
            return true;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(expected, fail: true));
        Assert.Equal(before.UpdateTime, (await sessionDoc.GetSnapshotAsync()).UpdateTime);
        Assert.Null(await WhatsAppOutboxPersistence.Load(db, "a", "one", 0));
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", Now, Now.AddMinutes(1)));
        foreach (var field in new[] { "revision", "client", "incarnation" })
        {
            var stale = await service.GetOrCreateSession(phone);
            if (field == "revision") stale.Revision++;
            if (field == "client") stale.ClienteId = "other";
            if (field == "incarnation") stale.IncarnationId = "other";
            Assert.False(await Run(stale));
            Assert.Equal(before.UpdateTime, (await sessionDoc.GetSnapshotAsync()).UpdateTime);
            Assert.Null(await WhatsAppOutboxPersistence.Load(db, "a", "one", 0));
            Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", Now, Now.AddMinutes(1)));
        }
        var results = await Task.WhenAll(Run(expected, race: true), Run(expected, race: true));
        Assert.Single(results, x => x);
        Assert.Single(results, x => !x);
        Assert.True(attempts >= 3);
        var current = await service.GetOrCreateSession(phone);
        Assert.Equal(expected.Revision + 1, current.Revision);
        Assert.Equal("choose", current.CurrentState);
        Assert.Equal("cap", current.SelectionId);
        Assert.Equal("draft", current.BookingRequest);
        Assert.Equal(10, current.BookingTolerance);
        Assert.Equal("vehicle", current.BookingChoices!["key"]);
        Assert.Equal("reply", (await WhatsAppOutboxPersistence.Load(Setup(db.ProjectId), "a", "one", 0))!.Text);
        Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", Now, Now.AddMinutes(1)));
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
