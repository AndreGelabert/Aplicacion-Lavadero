using Firebase.Services;
using Firebase.Models.WhatsApp;
using System.Text.Json;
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

    private static WhatsAppInteractiveMessage Interactive(bool buttons) => new()
    {
        To = "recipient",
        Interactive = new WhatsAppInteractive
        {
            Type = buttons ? "button" : "list",
            Body = new WhatsAppInteractiveBody { Text = "body" },
            Action = buttons
                ? new WhatsAppInteractiveAction { Buttons = new() { new WhatsAppButton { Reply = new WhatsAppReply { Id = "id", Title = new string('b', 20) } } } }
                : new WhatsAppInteractiveAction { Button = "choose", Sections = new() { new WhatsAppSection { Title = "section", Rows = new() { new WhatsAppRow { Id = "id", Title = new string('r', 24), Description = new string('d', 72) } } } } }
        }
    };

    private static WhatsAppOutboxPersistence.PreparedInteractivePayload Prepare(WhatsAppInteractiveMessage message, bool buttons) =>
        buttons ? WhatsAppOutboxPersistence.PreparedInteractivePayload.Buttons(message) : WhatsAppOutboxPersistence.PreparedInteractivePayload.List(message);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InteractivePayloadFreezesCompleteBoundaryValues(bool buttons)
    {
        var message = Interactive(buttons);
        if (buttons)
            for (var i = 1; i < 3; i++) message.Interactive.Action!.Buttons!.Add(new WhatsAppButton { Reply = new WhatsAppReply { Id = $"id{i}", Title = new string('b', 20) } });
        else
            for (var i = 1; i < 10; i++) message.Interactive.Action!.Sections![0].Rows.Add(new WhatsAppRow { Id = $"id{i}", Title = new string('r', 24), Description = new string('d', 72) });
        var expected = JsonSerializer.Serialize(message, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var prepared = Prepare(message, buttons);
        message.To = "changed";
        message.Interactive.Body.Text = "changed";
        if (buttons) message.Interactive.Action!.Buttons!.Clear();
        else message.Interactive.Action!.Sections![0].Rows.Clear();
        Assert.Equal(expected, prepared.Json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InteractivePayloadRejectsInvalidFieldsAndExceededLimits(bool buttons)
    {
        void Reject(Action<WhatsAppInteractiveMessage> mutate)
        {
            var message = Interactive(buttons);
            mutate(message);
            Assert.Throws<ArgumentException>(() => Prepare(message, buttons));
        }
        foreach (var invalid in new[] { "", " ", "\ud800" })
        {
            Reject(m => m.To = invalid);
            Reject(m => m.Interactive.Body.Text = invalid);
            if (buttons)
            {
                Reject(m => m.Interactive.Action!.Buttons![0].Reply.Id = invalid);
                Reject(m => m.Interactive.Action!.Buttons![0].Reply.Title = invalid);
            }
            else
            {
                Reject(m => m.Interactive.Action!.Button = invalid);
                Reject(m => m.Interactive.Action!.Sections![0].Rows[0].Id = invalid);
                Reject(m => m.Interactive.Action!.Sections![0].Rows[0].Title = invalid);
                Reject(m => m.Interactive.Action!.Sections![0].Rows[0].Description = invalid);
            }
        }
        Reject(m => m.Interactive.Type = "unsupported");
        Reject(m => m.Interactive.Action = null);
        Reject(m => m.Interactive.Header = new WhatsAppInteractiveHeader { Type = "text", Text = "header" });
        Reject(m => m.Interactive.Footer = new WhatsAppInteractiveFooter { Text = "footer" });
        if (buttons)
        {
            Reject(m => m.Interactive.Action!.Buttons!.Clear());
            Reject(m => m.Interactive.Action!.Buttons![0].Reply.Title = new string('b', 21));
            Reject(m => { while (m.Interactive.Action!.Buttons!.Count < 4) m.Interactive.Action.Buttons.Add(m.Interactive.Action.Buttons[0]); });
        }
        else
        {
            Reject(m => m.Interactive.Action!.Sections!.Clear());
            Reject(m => m.Interactive.Action!.Sections![0].Rows.Clear());
            Reject(m => m.Interactive.Action!.Sections![0].Rows[0].Title = new string('r', 25));
            Reject(m => m.Interactive.Action!.Sections![0].Rows[0].Description = new string('d', 73));
            Reject(m => { while (m.Interactive.Action!.Sections![0].Rows.Count < 11) m.Interactive.Action.Sections[0].Rows.Add(m.Interactive.Action.Sections[0].Rows[0]); });
        }
    }

    [LocalFirestoreFact]
    public async Task InteractivePersistenceFreezesCommitsAndRejectsConflicts()
    {
        foreach (var buttons in new[] { true, false })
        {
            var db = Setup();
            var message = Interactive(buttons);
            var payload = Prepare(message, buttons);
            var json = payload.Json;
            message.To = "changed";
            message.Interactive.Body.Text = "changed";
            if (buttons) message.Interactive.Action!.Buttons!.Clear();
            else message.Interactive.Action!.Sections![0].Rows.Clear();
            async Task Write(string id, string sender, WhatsAppOutboxPersistence.PreparedInteractivePayload value, bool rollback = false) =>
                await db.RunTransactionAsync(async tx =>
                {
                    var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", id, 0, sender, value, Now);
                    WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                    if (rollback) throw new InvalidOperationException("rollback");
                    return true;
                });
            await Assert.ThrowsAsync<InvalidOperationException>(() => Write("event", "sender", payload, true));
            Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
            await Write("event", "sender", payload);
            var before = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
            Assert.Equal("a", before.GetValue<string>("Account"));
            Assert.Equal("event", before.GetValue<string>("EventId"));
            Assert.Equal(0L, before.GetValue<long>("Ordinal"));
            Assert.Equal("sender", before.GetValue<string>("Sender"));
            Assert.Equal("Pending", before.GetValue<string>("State"));
            Assert.Equal(Now, before.GetValue<Timestamp>("CreatedAt").ToDateTime());
            Assert.Equal(json, before.GetValue<string>("InteractivePayloadJson"));
            await Write("event", "sender", Prepare(Interactive(buttons), buttons));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Write("event", "other", payload));
            var other = Interactive(buttons);
            other.Interactive.Body.Text = "other";
            await Assert.ThrowsAsync<InvalidOperationException>(() => Write("event", "sender", Prepare(other, buttons)));
            var after = await before.Reference.GetSnapshotAsync();
            Assert.Equal(before.UpdateTime, after.UpdateTime);
            Assert.Equal(before.ToDictionary(), after.ToDictionary());
            var calls = 0;
            var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
            Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await dispatcher.Dispatch("a", "event", 0));
            Assert.Equal(0, calls);
            after = await before.Reference.GetSnapshotAsync();
            Assert.Equal(before.UpdateTime, after.UpdateTime);
            Assert.Equal(before.ToDictionary(), after.ToDictionary());
            await Create(db, "a", "text", 0, "sender", "reply");
            var text = (await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents.Single(x => x.GetValue<string>("EventId") == "text");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Write("text", "sender", payload));
            after = await text.Reference.GetSnapshotAsync();
            Assert.Equal(text.UpdateTime, after.UpdateTime);
            Assert.Equal(text.ToDictionary(), after.ToDictionary());
        }
    }

    [LocalFirestoreFact]
    public async Task DispatchReadbackCoversInteractiveLifecycleAndRejectsCorruptionWithoutWrites()
    {
        foreach (var buttons in new[] { true, false })
        foreach (var state in new[] { "Pending", "Claimed", "Unknown", "Accepted", "Failed" })
        {
            var db = Setup();
            Assert.Null(await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, "a", "missing", 0));
            var message = Interactive(buttons);
            var payload = Prepare(message, buttons);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "event", 0, "sender", payload, Now);
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                return true;
            });
            message.Interactive.Body.Text = "changed";
            WhatsAppOutboxPersistence.Lease? lease = null;
            if (state != "Pending")
            {
                lease = (await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "event", 0, Now, Now.AddMinutes(1)))!;
                if (state != "Claimed")
                {
                    Assert.True(await WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now));
                    if (state == "Accepted") Assert.True(await WhatsAppOutboxPersistence.MarkAcceptedInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now));
                    if (state == "Failed") Assert.True(await WhatsAppOutboxPersistence.MarkFailedInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
                }
            }
            var doc = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
            var before = await doc.GetSnapshotAsync();
            var result = (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(Setup(db.ProjectId), "a", "event", 0))!;
            Assert.Equal("sender", result.Sender);
            Assert.Equal(payload.Json, result.InteractivePayloadJson);
            Assert.Equal(state, result.State);
            Assert.Equal(lease?.Token, result.Token);
            Assert.Equal(lease?.Generation ?? 0, result.Generation);
            Assert.Equal(lease == null ? (DateTime?)null : Now.AddMinutes(1), result.LeaseExpiry);
            if (state == "Pending") Assert.NotNull(await WhatsAppOutboxPersistence.LoadInteractive(db, "a", "event", 0));
            else await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppOutboxPersistence.LoadInteractive(db, "a", "event", 0));
            var after = await doc.GetSnapshotAsync();
            Assert.Equal(before.UpdateTime, after.UpdateTime);
            Assert.Equal(before.ToDictionary(), after.ToDictionary());
            foreach (var (field, value) in new (string, object)[] { ("InteractivePayloadJson", "not json"), ("State", "invalid"), ("Token", "bad"), ("Generation", 0L), ("LeaseExpiry", "bad") })
            {
                await doc.UpdateAsync(field, value);
                var corrupt = await doc.GetSnapshotAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, "a", "event", 0));
                after = await doc.GetSnapshotAsync();
                Assert.Equal(corrupt.UpdateTime, after.UpdateTime);
                Assert.Equal(corrupt.ToDictionary(), after.ToDictionary());
                await doc.SetAsync(before.ToDictionary());
            }
        }
    }

    [LocalFirestoreFact]
    public async Task LoadInteractiveReadsFrozenPendingRecordsAndRejectsCorruptionWithoutWrites()
    {
        foreach (var buttons in new[] { true, false })
        {
            var db = Setup();
            Assert.Null(await WhatsAppOutboxPersistence.LoadInteractive(db, "a", "missing", 0));
            var message = Interactive(buttons);
            var payload = Prepare(message, buttons);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "event", 0, "sender", payload, Now);
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                return true;
            });
            message.Interactive.Body.Text = "changed";
            var document = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
            var original = (await document.GetSnapshotAsync()).ToDictionary();
            var loaded = (await WhatsAppOutboxPersistence.LoadInteractive(Setup(db.ProjectId), "a", "event", 0))!;
            Assert.Equal("sender", loaded.Sender);
            Assert.Equal(payload.Json, loaded.InteractivePayloadJson);
            var calls = 0;
            var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
            var invalidBody = Interactive(buttons);
            invalidBody.Interactive.Body.Text = " ";
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var corruptions = new List<Action<Dictionary<string, object>>>
            {
                d => { d.Remove("InteractivePayloadJson"); d["Text"] = "text"; },
                d => d["Extra"] = "x",
                d => d.Remove("CreatedAt"),
                d => d["CreatedAt"] = "wrong",
                d => d["Ordinal"] = "0",
                d => d["Account"] = "other",
                d => d["EventId"] = "other",
                d => d["Ordinal"] = 1L,
                d => d["Sender"] = " ",
                d => d["State"] = "Claimed",
                d => d["InteractivePayloadJson"] = 42L,
                d => d["InteractivePayloadJson"] = "not json",
                d => d["InteractivePayloadJson"] = payload.Json + " ",
                d => d["InteractivePayloadJson"] = payload.Json.Insert(1, "\"unknown\":1,"),
                d => d["InteractivePayloadJson"] = payload.Json.Replace("\"interactive\"", "\"text\""),
                d => d["InteractivePayloadJson"] = JsonSerializer.Serialize(invalidBody, options)
            };
            foreach (var corrupt in corruptions)
            {
                var data = new Dictionary<string, object>(original);
                corrupt(data);
                await document.SetAsync(data);
                var before = await document.GetSnapshotAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppOutboxPersistence.LoadInteractive(db, "a", "event", 0));
                var after = await document.GetSnapshotAsync();
                Assert.Equal(before.ToDictionary(), after.ToDictionary());
                Assert.Equal(before.UpdateTime, after.UpdateTime);
                Assert.Equal(0, calls);
            }
            Assert.Equal(payload.Json, loaded.InteractivePayloadJson);
        }
    }

    [LocalFirestoreFact]
    public async Task ClaimInteractiveFencesLeasesAndRejectsCorruptionWithoutWrites()
    {
        foreach (var buttons in new[] { true, false })
        {
            var db = Setup();
            var payload = Prepare(Interactive(buttons), buttons);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "event", 0, "sender", payload, Now);
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                return true;
            });
            var doc = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
            var pending = (await doc.GetSnapshotAsync()).ToDictionary();
            async Task Unchanged(Func<Task> action)
            {
                var before = await doc.GetSnapshotAsync();
                await action();
                var after = await doc.GetSnapshotAsync();
                Assert.Equal(before.ToDictionary(), after.ToDictionary());
                Assert.Equal(before.UpdateTime, after.UpdateTime);
            }
            Task<WhatsAppOutboxPersistence.Lease?> Claim(DateTime now, DateTime expiry) =>
                WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "event", 0, now, expiry);
            foreach (var corrupt in new Action<Dictionary<string, object>>[] {
                d => d["InteractivePayloadJson"] = payload.Json + " ", d => d["Extra"] = "x",
                d => d["InteractivePayloadJson"] = "not json", d => d["State"] = "Unknown" })
            {
                var data = new Dictionary<string, object>(pending); corrupt(data); await doc.SetAsync(data);
                await Unchanged(async () => await Assert.ThrowsAsync<InvalidOperationException>(() => Claim(Now, Now.AddMinutes(1))));
            }
            await doc.SetAsync(pending);
            var first = (await Claim(Now, Now.AddMinutes(1)))!;
            Assert.NotNull(first); Assert.Equal(1, first.Generation);
            var claimed = await doc.GetSnapshotAsync();
            Assert.Equal(payload.Json, claimed.GetValue<string>("InteractivePayloadJson"));
            Assert.Equal("Claimed", claimed.GetValue<string>("State"));
            Assert.Equal(first.Token, claimed.GetValue<string>("Token"));
            Assert.Equal(1L, claimed.GetValue<long>("Generation"));
            Assert.Equal(Now.AddMinutes(1), claimed.GetValue<Timestamp>("LeaseExpiry").ToDateTime());
            await Unchanged(async () => Assert.Null(await Claim(Now, Now.AddMinutes(1))));
            var original = claimed.ToDictionary();
            foreach (var corrupt in new Action<Dictionary<string, object>>[] {
                d => d.Remove("Token"), d => d["Token"] = "bad", d => d["Generation"] = 0L,
                d => d["Generation"] = "wrong", d => d["LeaseExpiry"] = "wrong", d => d["Extra"] = "x" })
            {
                var data = new Dictionary<string, object>(original); corrupt(data); await doc.SetAsync(data);
                await Unchanged(async () => await Assert.ThrowsAsync<InvalidOperationException>(() => Claim(Now.AddMinutes(1), Now.AddMinutes(2))));
            }
            await doc.SetAsync(original);
            var second = (await Claim(Now.AddMinutes(1), Now.AddMinutes(2)))!;
            Assert.NotNull(second); Assert.Equal(2, second.Generation); Assert.NotEqual(first.Token, second.Token);
            var reclaimed = await doc.GetSnapshotAsync();
            Assert.Equal(payload.Json, reclaimed.GetValue<string>("InteractivePayloadJson"));
            Assert.Equal(second.Token, reclaimed.GetValue<string>("Token"));
            Assert.Equal(2L, reclaimed.GetValue<long>("Generation"));
            Assert.Equal(Now.AddMinutes(2), reclaimed.GetValue<Timestamp>("LeaseExpiry").ToDateTime());
            // Fixture models the future Claimed-to-Unknown transition; it does not exercise that transition.
            await doc.UpdateAsync("State", "Unknown");
            await Unchanged(async () => Assert.Null(await Claim(Now.AddMinutes(3), Now.AddMinutes(4))));
        }
    }

    [LocalFirestoreFact]
    public async Task BeginSendInteractiveFencesAndPersistsUnknownWithoutReclaim()
    {
        foreach (var buttons in new[] { true, false })
        {
            var db = Setup();
            var payload = Prepare(Interactive(buttons), buttons);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "event", 0, "sender", payload, Now);
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                return true;
            });
            var lease = (await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "event", 0, Now, Now.AddMinutes(1)))!;
            var doc = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
            async Task Unchanged(Func<Task> action)
            {
                var before = await doc.GetSnapshotAsync();
                await action();
                var after = await doc.GetSnapshotAsync();
                Assert.Equal(before.ToDictionary(), after.ToDictionary());
                Assert.Equal(before.UpdateTime, after.UpdateTime);
            }
            Task<bool> Begin(string token, long generation, DateTime now) =>
                WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "event", 0, token, generation, now);
            await Unchanged(async () => Assert.False(await Begin((lease.Token[0] == 'A' ? "B" : "A") + lease.Token[1..], lease.Generation, Now)));
            await Unchanged(async () => Assert.False(await Begin(lease.Token, lease.Generation + 1, Now)));
            await Unchanged(async () => Assert.False(await Begin(lease.Token, lease.Generation, Now.AddMinutes(1))));
            var original = (await doc.GetSnapshotAsync()).ToDictionary();
            foreach (var corrupt in new Action<Dictionary<string, object>>[] {
                d => d["InteractivePayloadJson"] = "not json", d => d["InteractivePayloadJson"] = payload.Json + " ",
                d => d.Remove("Token"), d => d["Token"] = "bad", d => d["Generation"] = 0L,
                d => d["Generation"] = "wrong", d => d.Remove("LeaseExpiry"), d => d["LeaseExpiry"] = "wrong" })
            {
                var data = new Dictionary<string, object>(original); corrupt(data); await doc.SetAsync(data);
                await Unchanged(async () => await Assert.ThrowsAsync<InvalidOperationException>(() => Begin(lease.Token, lease.Generation, Now)));
            }
            await doc.SetAsync(original);
            Assert.True(await Begin(lease.Token, lease.Generation, Now));
            var unknown = await doc.GetSnapshotAsync();
            original["State"] = "Unknown";
            Assert.Equal(original, unknown.ToDictionary());
            await Unchanged(async () => Assert.Null(await WhatsAppOutboxPersistence.ClaimInteractive(Setup(db.ProjectId), "a", "event", 0, Now.AddMinutes(2), Now.AddMinutes(3))));
            await Unchanged(async () => Assert.False(await Begin(lease.Token, lease.Generation, Now)));
        }
    }

    [LocalFirestoreFact]
    public async Task ConcurrentBeginSendInteractiveHasOneWinner()
    {
        foreach (var buttons in new[] { true, false })
        {
            var db = Setup();
            var payload = Prepare(Interactive(buttons), buttons);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "event", 0, "sender", payload, Now);
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                return true;
            });
            var lease = (await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "event", 0, Now, Now.AddMinutes(1)))!;
            var doc = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
            var expected = (await doc.GetSnapshotAsync()).ToDictionary();
            var results = await Task.WhenAll(
                WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now),
                WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now));
            Assert.Single(results, x => x);
            Assert.Single(results, x => !x);
            expected["State"] = "Unknown";
            var unknown = await doc.GetSnapshotAsync();
            Assert.Equal(expected, unknown.ToDictionary());
            Assert.Null(await WhatsAppOutboxPersistence.ClaimInteractive(Setup(db.ProjectId), "a", "event", 0, Now.AddMinutes(2), Now.AddMinutes(3)));
            var after = await doc.GetSnapshotAsync();
            Assert.Equal(expected, after.ToDictionary());
            Assert.Equal(unknown.UpdateTime, after.UpdateTime);
        }
    }

    [LocalFirestoreFact]
    public async Task InteractiveTerminalTransitionsFenceAndPreserveSnapshots()
    {
        foreach (var buttons in new[] { true, false })
        foreach (var failed in new[] { true, false })
        {
            var db = Setup();
            var payload = Prepare(Interactive(buttons), buttons);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "event", 0, "sender", payload, Now);
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                return true;
            });
            var lease = (await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "event", 0, Now, Now.AddMinutes(1)))!;
            var doc = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
            Task<bool> Mark(string token, long generation, DateTime now) => failed
                ? WhatsAppOutboxPersistence.MarkFailedInteractive(db, "a", "event", 0, token, generation, now, WhatsAppOutboxPersistence.Failure.Temporary)
                : WhatsAppOutboxPersistence.MarkAcceptedInteractive(db, "a", "event", 0, token, generation, now);
            async Task Unchanged(Func<Task> action)
            {
                var before = await doc.GetSnapshotAsync();
                await action();
                var after = await doc.GetSnapshotAsync();
                Assert.Equal(before.ToDictionary(), after.ToDictionary());
                Assert.Equal(before.UpdateTime, after.UpdateTime);
            }
            await Unchanged(async () => Assert.False(await Mark(lease.Token, lease.Generation, Now)));
            Assert.True(await WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now));
            await Unchanged(async () => Assert.False(await Mark((lease.Token[0] == 'A' ? "B" : "A") + lease.Token[1..], lease.Generation, Now)));
            await Unchanged(async () => Assert.False(await Mark(lease.Token, lease.Generation + 1, Now)));
            await Unchanged(async () => Assert.False(await Mark(lease.Token, lease.Generation, Now.AddMinutes(1))));
            var original = (await doc.GetSnapshotAsync()).ToDictionary();
            foreach (var corrupt in new Action<Dictionary<string, object>>[] {
                d => d["InteractivePayloadJson"] = payload.Json + " ", d => d.Remove("Token"), d => d["Token"] = "bad",
                d => d["Generation"] = 0L, d => d["Generation"] = "wrong", d => d.Remove("LeaseExpiry"), d => d["LeaseExpiry"] = "wrong" })
            {
                var data = new Dictionary<string, object>(original); corrupt(data); await doc.SetAsync(data);
                await Unchanged(async () => await Assert.ThrowsAsync<InvalidOperationException>(() => Mark(lease.Token, lease.Generation, Now)));
            }
            await doc.SetAsync(original);
            Assert.True(await Mark(lease.Token, lease.Generation, Now));
            original["State"] = failed ? "Failed" : "Accepted";
            if (failed) original["Failure"] = "Temporary";
            Assert.Equal(original, (await doc.GetSnapshotAsync()).ToDictionary());
            await Unchanged(async () => Assert.False(await Mark(lease.Token, lease.Generation, Now)));
            await Unchanged(async () => Assert.Null(await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "event", 0, Now.AddMinutes(2), Now.AddMinutes(3))));
        }
    }

    [LocalFirestoreFact]
    public async Task ConcurrentInteractiveTerminalTransitionsHaveOneWinner()
    {
        foreach (var buttons in new[] { true, false })
        {
            var db = Setup();
            var payload = Prepare(Interactive(buttons), buttons);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "event", 0, "sender", payload, Now);
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                return true;
            });
            var lease = (await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "event", 0, Now, Now.AddMinutes(1)))!;
            Assert.True(await WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now));
            var doc = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents).Reference;
            var expected = (await doc.GetSnapshotAsync()).ToDictionary();
            var results = await Task.WhenAll(
                WhatsAppOutboxPersistence.MarkAcceptedInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now),
                WhatsAppOutboxPersistence.MarkFailedInteractive(db, "a", "event", 0, lease.Token, lease.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
            Assert.Single(results, x => x); Assert.Single(results, x => !x);
            expected["State"] = results[0] ? "Accepted" : "Failed";
            if (results[1]) expected["Failure"] = "Permanent";
            var terminal = await doc.GetSnapshotAsync();
            Assert.Equal(expected, terminal.ToDictionary());
            Assert.Null(await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "event", 0, Now.AddMinutes(2), Now.AddMinutes(3)));
            var after = await doc.GetSnapshotAsync();
            Assert.Equal(expected, after.ToDictionary()); Assert.Equal(terminal.UpdateTime, after.UpdateTime);
        }
    }

    [LocalFirestoreFact]
    public async Task InteractivePlanIsTransactionBoundAndSingleUseEvenForDuplicates()
    {
        var db = Setup();
        var payload = Prepare(Interactive(true), true);
        foreach (var exists in new[] { false, true })
        {
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "event", 0, "s", payload, Now);
                await db.RunTransactionAsync(inner =>
                {
                    Assert.Throws<ArgumentException>(() => WhatsAppOutboxPersistence.StageInteractive(inner, plan));
                    return Task.FromResult(true);
                });
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                Assert.Throws<InvalidOperationException>(() => WhatsAppOutboxPersistence.StageInteractive(tx, plan));
                return true;
            });
            var snapshot = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
            Assert.Equal(payload.Json, snapshot.GetValue<string>("InteractivePayloadJson"));
        }
    }

    [LocalFirestoreFact]
    public async Task ScopedInteractiveCompletionIsAtomicFencedAndFailsClosed()
    {
        foreach (var buttons in new[] { true, false })
        foreach (var duplicate in new[] { false, true })
        {
            var db = Setup();
            var payload = Prepare(Interactive(buttons), buttons);
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
            var stale = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now.AddMinutes(1), Now.AddMinutes(2)))!;
            var now = Now.AddMinutes(1);
            if (duplicate)
                await db.RunTransactionAsync(async tx =>
                {
                    var intent = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "one", 0, "s", payload, now);
                    WhatsAppOutboxPersistence.StageInteractive(tx, intent);
                    return true;
                });
            async Task<List<DocumentSnapshot>> Snapshots()
            {
                var snapshots = new List<DocumentSnapshot>();
                foreach (var name in new[] { "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox", "whatsapp_sessions" })
                    snapshots.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                return snapshots;
            }
            async Task Unchanged(List<DocumentSnapshot> before)
            {
                var after = await Snapshots();
                Assert.Equal(before.Count, after.Count);
                foreach (var item in before)
                {
                    var current = Assert.Single(after, x => x.Reference.Path == item.Reference.Path);
                    Assert.Equal(item.UpdateTime, current.UpdateTime);
                    Assert.Equal(item.ToDictionary(), current.ToDictionary());
                }
            }
            var before = await Snapshots();
            await db.RunTransactionAsync(async tx =>
            {
                Assert.Null(await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "s", "one", stale.Token, stale.Generation, now, payload));
                Assert.Null(await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "s", "one", new string('0', 64), lease.Generation, now, payload));
                Assert.Null(await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "other", "one", lease.Token, lease.Generation, now, payload));
                return true;
            });
            await Unchanged(before);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync<bool>(async tx =>
            {
                var plan = (await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, now, payload))!;
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, plan);
                throw new InvalidOperationException("rollback");
            }));
            await Unchanged(before);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = (await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, now, payload))!;
                await db.RunTransactionAsync(inner =>
                {
                    Assert.Throws<ArgumentException>(() => WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(inner, plan));
                    return Task.FromResult(true);
                });
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, plan);
                Assert.Throws<InvalidOperationException>(() => WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, plan));
                return true;
            });
            var completed = await Snapshots();
            var outbox = Assert.Single(completed, x => x.Reference.Parent.Id == "whatsapp_outbox");
            Assert.Equal(payload.Json, outbox.GetValue<string>("InteractivePayloadJson"));
            Assert.Equal("Pending", outbox.GetValue<string>("State"));
            var conversation = Assert.Single(completed, x => x.Reference.Parent.Id == "whatsapp_inbox_conversations");
            Assert.Equal("one", conversation.GetValue<string>("Barrier"));
            Assert.Equal(2L, conversation.GetValue<long>("Head"));
            Assert.Equal("Completed", Assert.Single(completed, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped" && x.GetValue<string>("Id") == "one").GetValue<string>("State"));
            Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now, now.AddMinutes(1)));
            var calls = 0;
            var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
            Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await dispatcher.Dispatch("a", "one", 0));
            Assert.Equal(0, calls);
            await Unchanged(completed);
        }
    }

    [LocalFirestoreFact]
    public async Task InteractiveBarrierBlocksUntilAcceptedWithoutChangingFifo()
    {
        foreach (var buttons in new[] { true, false })
        foreach (var state in new[] { "Pending", "Claimed", "Unknown", "Failed", "Accepted" })
        {
            var db = Setup();
            var payload = Prepare(Interactive(buttons), buttons);
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "three", "p3");
            var first = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
            await db.RunTransactionAsync(async tx =>
            {
                var plan = (await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "s", "one", first.Token, first.Generation, Now, payload))!;
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, plan);
                return true;
            });
            if (state != "Pending")
            {
                var outgoing = (await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "one", 0, Now, Now.AddMinutes(1)))!;
                if (state != "Claimed")
                {
                    Assert.True(await WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
                    if (state == "Accepted") Assert.True(await WhatsAppOutboxPersistence.MarkAcceptedInteractive(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
                    if (state == "Failed") Assert.True(await WhatsAppOutboxPersistence.MarkFailedInteractive(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
                }
            }
            async Task<List<DocumentSnapshot>> Snapshots()
            {
                var result = new List<DocumentSnapshot>();
                foreach (var name in new[] { "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" })
                    result.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                return result;
            }
            var before = await Snapshots();
            Assert.Equal(state, Assert.Single(before, x => x.Reference.Parent.Id == "whatsapp_outbox").GetValue<string>("State"));
            Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "three", Now, Now.AddMinutes(1)));
            var next = await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1));
            if (state != "Accepted")
            {
                Assert.Null(next);
                var after = await Snapshots();
                Assert.Equal(before.Count, after.Count);
                foreach (var item in before)
                {
                    var current = Assert.Single(after, x => x.Reference.Path == item.Reference.Path);
                    Assert.Equal(item.UpdateTime, current.UpdateTime);
                    Assert.Equal(item.ToDictionary(), current.ToDictionary());
                }
            }
            else
            {
                Assert.NotNull(next);
                var after = await Snapshots();
                var conversation = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_conversations");
                Assert.False(conversation.ToDictionary().ContainsKey("Barrier"));
                Assert.Equal(2L, conversation.GetValue<long>("Head"));
                var message = Assert.Single(after, x => x.Reference.Parent.Id == "whatsapp_inbox_scoped" && x.GetValue<string>("Id") == "two");
                Assert.Equal("Claimed", message.GetValue<string>("State"));
                Assert.Equal(next!.Token, message.GetValue<string>("Token"));
                Assert.Equal(next.Generation, message.GetValue<long>("Generation"));
                Assert.Equal(Now.AddMinutes(1), message.GetValue<Timestamp>("LeaseExpiry").ToDateTime());
                Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "three", Now, Now.AddMinutes(1)));
            }
        }
    }

    [LocalFirestoreFact]
    public async Task InteractiveDispatcherPersistsUnknownDuringOverlapAndCancellation()
    {
        foreach (var buttons in new[] { true, false })
        foreach (var cancel in new[] { false, true })
        {
            var db = Setup();
            var payload = Prepare(Interactive(buttons), buttons);
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "three", "p3");
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
            await db.RunTransactionAsync(async tx =>
            {
                var plan = (await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, payload))!;
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, plan);
                return true;
            });
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellation = new CancellationTokenSource();
            var calls = 0;
            async Task<bool> Send(string sender, string json, CancellationToken token)
            {
                Interlocked.Increment(ref calls);
                try
                {
                    Assert.Equal("s", sender);
                    Assert.Equal(payload.Json, json);
                    var stored = (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(Setup(db.ProjectId), "a", "one", 0))!;
                    Assert.Equal("Unknown", stored.State);
                    Assert.Equal(payload.Json, stored.InteractivePayloadJson);
                    entered.SetResult(true);
                    return await release.Task.WaitAsync(token);
                }
                catch (Exception ex) { entered.TrySetException(ex); throw; }
            }
            WhatsAppInteractiveOutboxDispatcher Make() => new(Setup(db.ProjectId), "a", Send, TimeSpan.FromMinutes(1));
            var first = Make().Dispatch("a", "one", 0, cancellation.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await Make().Dispatch("a", "one", 0));
            Assert.Equal(1, calls);
            if (cancel)
            {
                cancellation.Cancel();
                Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await first);
                var before = new List<DocumentSnapshot>();
                foreach (var name in new[] { "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" })
                    before.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                Assert.Equal("Unknown", Assert.Single(before, x => x.Reference.Parent.Id == "whatsapp_outbox").GetValue<string>("State"));
                var future = DateTime.UtcNow.AddDays(1);
                Assert.Null(await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "one", 0, future, future.AddMinutes(1)));
                Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await Make().Dispatch("a", "one", 0));
                Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", future, future.AddMinutes(1)));
                Assert.Equal(1, calls);
                var after = new List<DocumentSnapshot>();
                foreach (var name in new[] { "whatsapp_sessions", "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" })
                    after.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                Assert.Equal(before.Count, after.Count);
                foreach (var item in before)
                {
                    var current = Assert.Single(after, x => x.Reference.Path == item.Reference.Path);
                    Assert.Equal(item.UpdateTime, current.UpdateTime);
                    Assert.Equal(item.ToDictionary(), current.ToDictionary());
                }
            }
            else
            {
                release.SetResult(true);
                Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await first);
                Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db, "a", "one", 0))!.State);
                Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "three", Now, Now.AddMinutes(1)));
                Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
                Assert.Equal(1, calls);
            }
        }
    }

    [LocalFirestoreFact]
    public async Task MalformedTextBarrierFailsClosedWithoutWritesOrSend()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
        await db.RunTransactionAsync(async tx =>
        {
            var plan = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, "reply"))!;
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, plan);
            return true;
        });
        var outbox = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        await outbox.Reference.UpdateAsync("Text", 42L);
        var before = new List<DocumentSnapshot>();
        foreach (var name in new[] { "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox" })
            before.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
        var calls = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await dispatcher.Dispatch("a", "one", 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
        Assert.Equal(0, calls);
        foreach (var item in before)
        {
            var current = await item.Reference.GetSnapshotAsync();
            Assert.Equal(item.UpdateTime, current.UpdateTime);
            Assert.Equal(item.ToDictionary(), current.ToDictionary());
        }
    }

    [LocalFirestoreFact]
    public async Task InteractiveFieldNeverDispatchesAsTextOrChangesTheBarrier()
    {
        foreach (var payload in new object?[] { "{\"type\":\"button\"}", "", null, "not json", 42L })
        foreach (var claimed in new[] { false, true })
        {
            var db = Setup();
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
            await db.RunTransactionAsync(async tx =>
            {
                var response = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, "reply"))!;
                WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
                return true;
            });
            if (claimed) Assert.NotNull(await WhatsAppOutboxPersistence.Claim(db, "a", "one", 0, Now, Now.AddMinutes(1)));
            var outbox = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
            await outbox.Reference.UpdateAsync("InteractivePayloadJson", payload);
            outbox = await outbox.Reference.GetSnapshotAsync();
            var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
            var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
            var calls = 0;
            var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
            var result = await dispatcher.Dispatch("a", "one", 0);
            Assert.Equal(0, calls);
            Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, result);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
            foreach (var before in messages.Append(conversation).Append(outbox))
            {
                var after = await before.Reference.GetSnapshotAsync();
                Assert.Equal(before.UpdateTime, after.UpdateTime);
                Assert.Equal(before.ToDictionary(), after.ToDictionary());
            }
        }
    }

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
        await Assert.ThrowsAsync<ArgumentException>(() => Create(db, "a", "event", 1, "sender", "other"));
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppOutboxPersistence.Load(db, "a", "event", 1));
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppOutboxPersistence.Claim(db, "a", "event", 1, Now, Now.AddMinutes(1)));
        await Create(db, "other", "event", 0, "sender", "other");
        Assert.Equal("other", (await WhatsAppOutboxPersistence.Load(db, "other", "event", 0))!.Text);
    }

    [LocalFirestoreFact]
    public async Task ForgedAndCrossTransactionPreparedAreRejectedWithoutWrites()
    {
        var db = Setup();
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync(async tx =>
        {
            var prepared = await WhatsAppOutboxPersistence.Read(db, tx, "a", "event", 0, "s", "reply", Now);
            await db.RunTransactionAsync(inner =>
            {
                Assert.Throws<ArgumentException>(() => WhatsAppOutboxPersistence.Stage(inner, prepared));
                return Task.FromResult(true);
            });
            WhatsAppOutboxPersistence.Stage(tx, prepared);
            Assert.Throws<InvalidOperationException>(() => WhatsAppOutboxPersistence.Stage(tx, prepared));
            throw new InvalidOperationException("rollback");
#pragma warning disable CS0162
            return true;
#pragma warning restore CS0162
        }));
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
    public async Task LinkedCompletionThrowRollsBackSessionInboxOutboxAndBarrier()
    {
        var db = Setup();
        const string phone = "5491112345678";
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        await service.GetOrCreateSession(phone);
        await service.AssociateClienteToSession(phone, "client");
        var expected = await service.GetOrCreateSession(phone);
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", Now, Now.AddMinutes(1)))!;
        var session = await db.Collection("whatsapp_sessions").Document(phone).GetSnapshotAsync();
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        Assert.False(conversation.ContainsField("Barrier"));
        Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.RunTransactionAsync<bool>(async tx =>
        {
            var response = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, Now, "reply"))!;
            var booking = (await service.ReadBookingTransition(tx, phone, expected, "choose", "cap", "draft", 10, new() { ["key"] = "vehicle" }))!;
            service.StageBookingTransition(tx, booking);
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            throw new InvalidOperationException("rollback");
        }));
        Assert.Equal("rollback", error.Message);
        Assert.Equal(expected.Revision, (await service.GetOrCreateSession(phone)).Revision);
        Assert.Equal(session.UpdateTime, (await session.Reference.GetSnapshotAsync()).UpdateTime);
        var after = await conversation.Reference.GetSnapshotAsync();
        Assert.Equal(conversation.UpdateTime, after.UpdateTime);
        Assert.Equal(conversation.ContainsField("Head"), after.ContainsField("Head"));
        Assert.False(after.ContainsField("Barrier"));
        foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        Assert.Null(await WhatsAppOutboxPersistence.Load(db, "a", "one", 0));
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", Now, Now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task CorruptBarrierFailsClosedWithoutMutation()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents).Reference;
        foreach (var barrier in new object[] { 42L, "bad/id", "" })
        {
            await conversation.UpdateAsync("Barrier", barrier);
            var before = await conversation.GetSnapshotAsync();
            var message = Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents);
            var rejected = await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
            Assert.Equal(WhatsAppWebhookInbox.Result.Corrupt, rejected.Result);
            Assert.Null(rejected.Sequence);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)));
            Assert.Equal(before.UpdateTime, (await conversation.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Single((await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents);
            Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        }
    }

    [LocalFirestoreFact]
    public async Task ActiveBarrierSurvivesRegistrationWhileAnotherConversationProgresses()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
        await db.RunTransactionAsync(async tx =>
        {
            var response = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, "reply"))!;
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            return true;
        });
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        Assert.Equal("one", conversation.GetValue<string>("Barrier"));
        var registration = await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
        Assert.Equal(WhatsAppWebhookInbox.Result.Created, registration.Result);
        Assert.Equal  (2L, registration.Sequence);
        var after = await conversation.Reference.GetSnapshotAsync();
        Assert.Equal("one", after.GetValue<string>("Barrier"));
        Assert.Equal(conversation.GetValue<long>("Head"), after.GetValue<long>("Head"));
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
        Assert.Equal(WhatsAppWebhookInbox.Result.Created, (await WhatsAppWebhookInbox.RegisterScoped(db, "a", "other", "other", "p")).Result);
        var other = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "other", "other", Now, Now.AddMinutes(1)))!;
        Assert.NotNull(other);
        Assert.True(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "other", "other", other.Token, other.Generation, Now));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
    }

    [LocalFirestoreFact]
    public async Task LegacyCompletionCannotAdvanceSyntheticClaimPastPendingBarrier()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p2");
        var first = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
        await db.RunTransactionAsync(async tx =>
        {
            var response = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", first.Token, first.Generation, Now, "reply"))!;
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            return true;
        });
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
        var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        var second = Assert.Single(messages, x => x.GetValue<string>("Id") == "two");
        await second.Reference.UpdateAsync(new Dictionary<string, object> { ["State"] = "Claimed", ["Token"] = first.Token, ["Generation"] = 1L, ["LeaseExpiry"] = Timestamp.FromDateTime(Now.AddMinutes(1)) });
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var before = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        var outbox = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        Assert.False(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "two", first.Token, 1, Now));
        Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
        foreach (var message in before) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(outbox.UpdateTime, (await outbox.Reference.GetSnapshotAsync()).UpdateTime);
        var outgoing = (await WhatsAppOutboxPersistence.Claim(db, "a", "one", 0, Now, Now.AddMinutes(1)))!;
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
        Assert.True(await WhatsAppOutboxPersistence.MarkAccepted(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
        var claimed = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now.AddMinutes(1), Now.AddMinutes(2)))!;
        Assert.True(await WhatsAppWebhookInbox.CompleteScoped(db, "a", "s", "two", claimed.Token, claimed.Generation, Now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task InteractiveAdministrativeResolutionClosesWithoutResending()
    {
        foreach (var buttons in new[] { true, false })
        foreach (var failed in new[] { false, true })
        {
            var db = Setup();
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p");
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
            await db.RunTransactionAsync(async tx =>
            {
                var plan = (await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, Prepare(Interactive(buttons), buttons)))!;
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, plan);
                return true;
            });
            var outgoing = (await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "one", 0, Now, Now.AddMinutes(1)))!;
            Assert.True(await WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
            if (failed) Assert.True(await WhatsAppOutboxPersistence.MarkFailedInteractive(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
            var outbox = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
            await db.RunTransactionAsync(async tx =>
            {
                var plan = await WhatsAppOutboxPersistence.ReadInteractive(db, tx, "a", "other", 0, "s", Prepare(Interactive(buttons), buttons), Now);
                WhatsAppOutboxPersistence.StageInteractive(tx, plan);
                return true;
            });
            var other = (await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "other", 0, Now, Now.AddMinutes(1)))!;
            Assert.True(await WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "other", 0, other.Token, other.Generation, Now));
            var collections = new[] { "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox", "whatsapp_outbox_resolutions" };
            async Task<List<DocumentSnapshot>> Snapshots()
            {
                var snapshots = new List<DocumentSnapshot>();
                foreach (var collection in collections) snapshots.AddRange((await db.Collection(collection).GetSnapshotAsync()).Documents);
                return snapshots;
            }
            async Task Unchanged(List<DocumentSnapshot> before)
            {
                var after = await Snapshots();
                Assert.Equal(before.Count, after.Count);
                foreach (var item in before)
                {
                    var current = Assert.Single(after, x => x.Reference.Path == item.Reference.Path);
                    Assert.Equal(item.UpdateTime, current.UpdateTime);
                    Assert.Equal(item.ToDictionary(), current.ToDictionary());
                }
            }
            Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
            var before = await Snapshots();
            Assert.False(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", outgoing.Generation + 1, "admin", "evidence", Now));
            Assert.False(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "other", other.Generation, "admin", "evidence", Now));
            await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", 0, "admin", "evidence", Now));
            await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", outgoing.Generation, "bad\nactor", "evidence", Now));
            await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", outgoing.Generation, "admin", "bad\nevidence", Now));
            await Unchanged(before);
            foreach (var corrupt in new Dictionary<string, object>[] { new() { ["InteractivePayloadJson"] = "invalid" }, new() { ["Text"] = "ambiguous" } })
            {
                await outbox.Reference.UpdateAsync(corrupt);
                before = await Snapshots();
                await Assert.ThrowsAsync<InvalidOperationException>(() => WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", outgoing.Generation, "admin", "evidence", Now));
                await Unchanged(before);
                if (corrupt.ContainsKey("Text")) await outbox.Reference.UpdateAsync("Text", FieldValue.Delete);
                else await outbox.Reference.UpdateAsync("InteractivePayloadJson", outbox.GetValue<string>("InteractivePayloadJson"));
            }
            outbox = await outbox.Reference.GetSnapshotAsync();
            var results = await Task.WhenAll(
                WhatsAppWebhookInbox.ResolveScopedResponse(Setup(db.ProjectId), "a", "s", "one", outgoing.Generation, "admin", "evidence", Now),
                WhatsAppWebhookInbox.ResolveScopedResponse(Setup(db.ProjectId), "a", "s", "one", outgoing.Generation, "admin", "evidence", Now));
            Assert.Single(results, x => x);
            Assert.Single(results, x => !x);
            var audit = Assert.Single((await db.Collection("whatsapp_outbox_resolutions").GetSnapshotAsync()).Documents);
            Assert.Equal("ClosedWithoutResend", audit.GetValue<string>("Disposition"));
            Assert.Equal("a", audit.GetValue<string>("Account"));
            Assert.Equal("one", audit.GetValue<string>("EventId"));
            Assert.Equal(Now, audit.GetValue<Timestamp>("ResolvedAt").ToDateTime());
            Assert.Equal("admin", audit.GetValue<string>("ActorId"));
            Assert.Equal("evidence", audit.GetValue<string>("EvidenceReference"));
            Assert.Equal(outgoing.Generation, audit.GetValue<long>("Generation"));
            Assert.False(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", outgoing.Generation, "admin", "evidence", Now));
            Assert.Equal(audit.UpdateTime, (await audit.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(outbox.UpdateTime, (await outbox.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(failed ? "Failed" : "Unknown", (await outbox.Reference.GetSnapshotAsync()).GetValue<string>("State"));
            Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
        }
    }

    [LocalFirestoreFact]
    public async Task AdministrativeResolutionClosesUnknownOrFailedWithoutResending()
    {
        foreach (var failed in new[] { false, true })
        {
            var db = Setup();
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p");
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
            await db.RunTransactionAsync(async tx =>
            {
                var response = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, "reply"))!;
                WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
                return true;
            });
            var outgoing = (await WhatsAppOutboxPersistence.Claim(db, "a", "one", 0, Now, Now.AddMinutes(1)))!;
            Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
            if (failed) Assert.True(await WhatsAppOutboxPersistence.MarkFailed(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
            var outbox = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
            var calls = 0;
            var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
            Assert.True(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", outgoing.Generation, "admin", "evidence", Now));
            var audit = Assert.Single((await db.Collection("whatsapp_outbox_resolutions").GetSnapshotAsync()).Documents);
            Assert.Equal("a", audit.GetValue<string>("Account"));
            Assert.Equal("one", audit.GetValue<string>("EventId"));
            Assert.Equal(outgoing.Generation, audit.GetValue<long>("Generation"));
            Assert.Equal("admin", audit.GetValue<string>("ActorId"));
            Assert.Equal("evidence", audit.GetValue<string>("EvidenceReference"));
            Assert.Equal(Now, audit.GetValue<Timestamp>("ResolvedAt").ToDateTime());
            Assert.Equal("ClosedWithoutResend", audit.GetValue<string>("Disposition"));
            Assert.Equal(outbox.UpdateTime, (await outbox.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(failed ? "Failed" : "Unknown", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
            Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
            Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await dispatcher.Dispatch("a", "one", 0));
            Assert.Equal(0, calls);
            Assert.False(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", outgoing.Generation, "other", "other", Now));
            Assert.Equal(audit.UpdateTime, (await audit.Reference.GetSnapshotAsync()).UpdateTime);
        }
    }

    [LocalFirestoreFact]
    public async Task ConcurrentAdministrativeResolutionCreatesOneAuditWithoutResending()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
        await db.RunTransactionAsync(async tx =>
        {
            var response = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, "reply"))!;
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            return true;
        });
        var outgoing = (await WhatsAppOutboxPersistence.Claim(db, "a", "one", 0, Now, Now.AddMinutes(1)))!;
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
        var outbox = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        Assert.Equal("one", conversation.GetValue<string>("Barrier"));
        var calls = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { Interlocked.Increment(ref calls); return Task.FromResult(true); }, TimeSpan.FromMinutes(1));
        var first = Setup(db.ProjectId);
        var second = Setup(db.ProjectId);
        var results = await Task.WhenAll(
            WhatsAppWebhookInbox.ResolveScopedResponse(first, "a", "s", "one", outgoing.Generation, "admin", "evidence", Now),
            WhatsAppWebhookInbox.ResolveScopedResponse(second, "a", "s", "one", outgoing.Generation, "admin", "evidence", Now));
        Assert.Single(results, x => x);
        Assert.Single(results, x => !x);
        var audit = Assert.Single((await db.Collection("whatsapp_outbox_resolutions").GetSnapshotAsync()).Documents);
        Assert.Equal("ClosedWithoutResend", audit.GetValue<string>("Disposition"));
        var cleared = await conversation.Reference.GetSnapshotAsync();
        Assert.False(cleared.ContainsField("Barrier"));
        Assert.NotEqual(conversation.UpdateTime, cleared.UpdateTime);
        Assert.Equal("Unknown", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.Equal(outbox.UpdateTime, (await outbox.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await dispatcher.Dispatch("a", "one", 0));
        Assert.Equal(0, calls);
    }

    [LocalFirestoreFact]
    public async Task AdministrativeResolutionRejectsMismatchesAndPendingWithoutWrites()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
        await db.RunTransactionAsync(async tx =>
        {
            var response = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, "reply"))!;
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            return true;
        });
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var outbox = Assert.Single((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
        Assert.False(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", 1, "admin", "evidence", Now));
        Assert.False(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "other", "one", 1, "admin", "evidence", Now));
        Assert.False(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "other", 1, "admin", "evidence", Now));
        var outgoing = (await WhatsAppOutboxPersistence.Claim(db, "a", "one", 0, Now, Now.AddMinutes(1)))!;
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
        outbox = await outbox.Reference.GetSnapshotAsync();
        Assert.False(await WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", outgoing.Generation + 1, "admin", "evidence", Now));
        Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Equal(outbox.UpdateTime, (await outbox.Reference.GetSnapshotAsync()).UpdateTime);
        Assert.Empty((await db.Collection("whatsapp_outbox_resolutions").GetSnapshotAsync()).Documents);
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", 0, "admin", "evidence", Now));
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", 1, "bad\nactor", "evidence", Now));
        await Assert.ThrowsAsync<ArgumentException>(() => WhatsAppWebhookInbox.ResolveScopedResponse(db, "a", "s", "one", 1, "admin", "evidence", DateTime.SpecifyKind(Now, DateTimeKind.Unspecified)));
    }

    [LocalFirestoreFact]
    public async Task LinkedResponseBlocksUntilAcceptedAcrossFreshClient()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
        await db.RunTransactionAsync(async tx =>
        {
            var completion = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, "reply");
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, completion!);
            return true;
        });
        var fresh = Setup(db.ProjectId);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(fresh, "a", "s", "two", Now, Now.AddMinutes(1)));
        var outgoing = (await WhatsAppOutboxPersistence.Claim(db, "a", "one", 0, Now, Now.AddMinutes(1)))!;
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(fresh, "a", "s", "two", Now, Now.AddMinutes(1)));
        Assert.True(await WhatsAppOutboxPersistence.MarkAccepted(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(fresh, "a", "s", "two", Now, Now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task FailedBarrierIsIsolatedAndRegistrationPreservesIt()
    {
        var db = Setup();
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", Now, Now.AddMinutes(1)))!;
        await db.RunTransactionAsync(async tx =>
        {
            var response = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, Now, "reply"))!;
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
            return true;
        });
        var outgoing = (await WhatsAppOutboxPersistence.Claim(db, "a", "one", 0, Now, Now.AddMinutes(1)))!;
        Assert.True(await WhatsAppOutboxPersistence.BeginSend(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now));
        Assert.True(await WhatsAppOutboxPersistence.MarkFailed(db, "a", "one", 0, outgoing.Token, outgoing.Generation, Now, WhatsAppOutboxPersistence.Failure.Permanent));
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "three", "p");
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", Now, Now.AddMinutes(1)));
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", "other", "other", "p");
        Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "other", "other", Now, Now.AddMinutes(1)));
    }

    [LocalFirestoreFact]
    public async Task RealSessionTransitionAndResponseCommitRollbackAndDispatchTogether()
    {
        const string phone = "5491112345678";
        var db = Setup();
        var service = new WhatsAppSessionService(db, NullLogger<WhatsAppSessionService>.Instance);
        var initial = await service.GetOrCreateSession(phone);
        Assert.True(await service.TryTransition(phone, initial.IncarnationId, 0, "INICIO", null, "confirm", "choice"));
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "one", "p1");
        await WhatsAppWebhookInbox.RegisterScoped(db, "a", phone, "two", "p2");
        var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "one", Now, Now.AddMinutes(1)))!;
        var sessionDoc = db.Collection("whatsapp_sessions").Document(phone);
        var sessionBefore = await sessionDoc.GetSnapshotAsync();
        var messages = (await db.Collection("whatsapp_inbox_scoped").GetSnapshotAsync()).Documents;
        var conversation = Assert.Single((await db.Collection("whatsapp_inbox_conversations").GetSnapshotAsync()).Documents);
        var calls = 0;
        var dispatcher = new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) =>
        {
            Assert.Equal(phone, to);
            Assert.Equal("reply", text);
            calls++;
            return Task.FromResult(true);
        }, TimeSpan.FromMinutes(1));

        async Task<bool> Run(string? incarnation, long revision, string state, string? selection, bool rollback) =>
            await db.RunTransactionAsync(async tx =>
            {
                Assert.Equal(0, calls);
                var transition = await service.ReadTransition(tx, phone, incarnation, revision, state, selection, "done", "next-choice");
                var response = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", phone, "one", lease.Token, lease.Generation, Now, "reply");
                if (transition == null || response == null) return false;
                service.StageTransition(tx, transition);
                WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, response);
                if (rollback) throw new InvalidOperationException("rollback");
                return true;
            });

        async Task AssertUnchanged()
        {
            Assert.Equal(sessionBefore.UpdateTime, (await sessionDoc.GetSnapshotAsync()).UpdateTime);
            foreach (var message in messages) Assert.Equal(message.UpdateTime, (await message.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Equal(conversation.UpdateTime, (await conversation.Reference.GetSnapshotAsync()).UpdateTime);
            Assert.Empty((await db.Collection("whatsapp_outbox").GetSnapshotAsync()).Documents);
            Assert.Equal(0, calls);
        }

        Assert.False(await Run(initial.IncarnationId, 1, "confirm", "wrong", false));
        Assert.False(await Run(initial.IncarnationId, 1, "wrong", "choice", false));
        Assert.False(await Run("stale-incarnation", 1, "confirm", "choice", false));
        Assert.False(await Run(initial.IncarnationId, 0, "confirm", "choice", false));
        await AssertUnchanged();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(initial.IncarnationId, 1, "confirm", "choice", true));
        await AssertUnchanged();
        Assert.True(await Run(initial.IncarnationId, 1, "confirm", "choice", false));
        var sessionAfter = await sessionDoc.GetSnapshotAsync();
        Assert.Equal("done", sessionAfter.GetValue<string>("CurrentState"));
        Assert.Equal("next-choice", sessionAfter.GetValue<string>("SelectionId"));
        Assert.Equal(2L, sessionAfter.GetValue<long>("Revision"));
        var completed = await Assert.Single(messages, x => x.GetValue<string>("Id") == "one").Reference.GetSnapshotAsync();
        Assert.Equal("Completed", completed.GetValue<string>("State"));
        Assert.Equal("one", (await conversation.Reference.GetSnapshotAsync()).GetValue<string>("Barrier"));
        Assert.Equal("Pending", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
        Assert.Null(await WhatsAppWebhookInbox.ClaimScoped(db, "a", phone, "two", Now, Now.AddMinutes(1)));
        Assert.Equal(0, calls);
        Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await dispatcher.Dispatch("a", "one", 0));
        Assert.Equal(1, calls);
        Assert.Equal("Accepted", (await WhatsAppOutboxPersistence.Load(db, "a", "one", 0))!.State);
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
