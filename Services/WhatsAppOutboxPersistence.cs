using Google.Cloud.Firestore;
using Firebase.Models.WhatsApp;
using System.Text.Json;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Firebase.Services;

internal static class WhatsAppOutboxPersistence
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal sealed class PreparedInteractivePayload
    {
        internal string Json { get; }
        private PreparedInteractivePayload(string json) => Json = json;
        internal static PreparedInteractivePayload Buttons(WhatsAppInteractiveMessage message) => Prepare(message, true);
        internal static PreparedInteractivePayload List(WhatsAppInteractiveMessage message) => Prepare(message, false);

        private static void Field(string? value, int max = int.MaxValue)
        {
            if (!Valid(value, max)) throw new ArgumentException("Invalid interactive payload.");
            try { Utf8.GetByteCount(value!); }
            catch (EncoderFallbackException) { throw new ArgumentException("Invalid interactive payload."); }
        }

        private static PreparedInteractivePayload Prepare(WhatsAppInteractiveMessage message, bool buttons)
        {
            if (message == null || message.MessagingProduct != "whatsapp" || message.Type != "interactive" ||
                message.Interactive == null || message.Interactive.Type != (buttons ? "button" : "list") ||
                message.Interactive.Header != null || message.Interactive.Footer != null ||
                message.Interactive.Body == null || message.Interactive.Action == null)
                throw new ArgumentException("Invalid interactive payload.");
            Field(message.To, 512);
            Field(message.Interactive.Body.Text, 4096);
            var action = message.Interactive.Action;
            if (buttons)
            {
                if (action.Button != null || action.Sections != null || action.Buttons == null || action.Buttons.Count is < 1 or > 3)
                    throw new ArgumentException("Invalid interactive payload.");
                foreach (var button in action.Buttons)
                {
                    if (button == null || button.Type != "reply" || button.Reply == null) throw new ArgumentException("Invalid interactive payload.");
                    Field(button.Reply.Id);
                    Field(button.Reply.Title, 20);
                }
            }
            else
            {
                if (action.Buttons != null || action.Sections == null || action.Sections.Count == 0) throw new ArgumentException("Invalid interactive payload.");
                Field(action.Button);
                var count = 0;
                foreach (var section in action.Sections)
                {
                    if (section == null || section.Rows == null || section.Rows.Count == 0) throw new ArgumentException("Invalid interactive payload.");
                    Field(section.Title);
                    count += section.Rows.Count;
                    if (count > 10) throw new ArgumentException("Invalid interactive payload.");
                    foreach (var row in section.Rows)
                    {
                        if (row == null) throw new ArgumentException("Invalid interactive payload.");
                        Field(row.Id);
                        Field(row.Title, 24);
                        if (row.Description != null) Field(row.Description, 72);
                    }
                }
            }
            return new PreparedInteractivePayload(JsonSerializer.Serialize(message, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }
    }
    internal sealed record Intent(string Account, string EventId, int Ordinal, string Sender, string Text, string State, DateTime CreatedAt);
    internal sealed class Prepared
    {
        private readonly Transaction transaction;
        private readonly DocumentReference document;
        private readonly Intent intent;
        private readonly bool exists;
        private bool staged;
        private Prepared(Transaction tx, DocumentReference doc, Intent value, bool exists) =>
            (transaction, document, intent, this.exists) = (tx, doc, value, exists);

        internal static async Task<Prepared> Read(FirestoreDb db, Transaction tx, string account, string eventId, int ordinal, string sender, string text, DateTime createdAt)
        {
            ArgumentNullException.ThrowIfNull(db);
            ArgumentNullException.ThrowIfNull(tx);
            Validate(sender, text, createdAt);
            var doc = Document(db, account, eventId, ordinal);
            var snapshot = await tx.GetSnapshotAsync(doc);
            var requested = new Intent(account, eventId, ordinal, sender, text, "Pending", createdAt);
            if (!snapshot.Exists) return new Prepared(tx, doc, requested, false);
            var existing = Parse(snapshot);
            if (existing.Account != account || existing.EventId != eventId || existing.Ordinal != ordinal || existing.Sender != sender || existing.Text != text)
                throw new InvalidOperationException("Conflicting outbox intent.");
            return new Prepared(tx, doc, existing, true);
        }

        internal void Stage(Transaction tx)
        {
            ArgumentNullException.ThrowIfNull(tx);
            if (!ReferenceEquals(tx, transaction)) throw new ArgumentException("Intent belongs to another transaction.");
            if (staged) throw new InvalidOperationException("Intent already staged.");
            staged = true;
            if (exists) return;
            tx.Create(document, new Dictionary<string, object> { ["Account"] = intent.Account, ["EventId"] = intent.EventId,
                ["Ordinal"] = intent.Ordinal, ["Sender"] = intent.Sender, ["Text"] = intent.Text, ["State"] = intent.State, ["CreatedAt"] = Timestamp.FromDateTime(intent.CreatedAt) });
        }
    }
    internal sealed class InteractivePlan
    {
        private readonly Transaction transaction;
        private readonly DocumentReference document;
        private readonly Dictionary<string, object> data;
        private readonly bool exists;
        private bool staged;
        private InteractivePlan(Transaction tx, DocumentReference doc, Dictionary<string, object> data, bool exists) =>
            (transaction, document, this.data, this.exists) = (tx, doc, data, exists);

        internal static async Task<InteractivePlan> Read(FirestoreDb db, Transaction tx, string account, string eventId, int ordinal, string sender, PreparedInteractivePayload payload, DateTime createdAt)
        {
            ArgumentNullException.ThrowIfNull(db);
            ArgumentNullException.ThrowIfNull(tx);
            ArgumentNullException.ThrowIfNull(payload);
            Validate(sender, "x", createdAt);
            var doc = Document(db, account, eventId, ordinal);
            var snapshot = await tx.GetSnapshotAsync(doc);
            var data = new Dictionary<string, object> { ["Account"] = account, ["EventId"] = eventId, ["Ordinal"] = ordinal,
                ["Sender"] = sender, ["InteractivePayloadJson"] = payload.Json, ["State"] = "Pending", ["CreatedAt"] = Timestamp.FromDateTime(createdAt) };
            if (snapshot.Exists)
            {
                var existing = snapshot.ToDictionary();
                if (existing.Count != 7 || !existing.TryGetValue("Account", out var a) || !Equals(a, account) ||
                    !existing.TryGetValue("EventId", out var e) || !Equals(e, eventId) ||
                    !existing.TryGetValue("Ordinal", out var o) || !Equals(o, (long)ordinal) ||
                    !existing.TryGetValue("Sender", out var s) || !Equals(s, sender) ||
                    !existing.TryGetValue("InteractivePayloadJson", out var p) || !Equals(p, payload.Json) ||
                    !existing.TryGetValue("State", out var state) || !Equals(state, "Pending") ||
                    !existing.TryGetValue("CreatedAt", out var time) || time is not Timestamp)
                    throw new InvalidOperationException("Conflicting outbox intent.");
            }
            return new InteractivePlan(tx, doc, data, snapshot.Exists);
        }

        internal void Stage(Transaction tx)
        {
            ArgumentNullException.ThrowIfNull(tx);
            if (!ReferenceEquals(tx, transaction)) throw new ArgumentException("Intent belongs to another transaction.");
            if (staged) throw new InvalidOperationException("Intent already staged.");
            staged = true;
            if (!exists) tx.Create(document, data);
        }
    }

    internal static Task<InteractivePlan> ReadInteractive(FirestoreDb db, Transaction tx, string account, string eventId, int ordinal, string sender, PreparedInteractivePayload payload, DateTime createdAt) =>
        InteractivePlan.Read(db, tx, account, eventId, ordinal, sender, payload, createdAt);

    internal static void StageInteractive(Transaction tx, InteractivePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        plan.Stage(tx);
    }

    internal sealed record InteractiveReadback(string Sender, string InteractivePayloadJson);

    internal static async Task<InteractiveReadback?> LoadInteractive(FirestoreDb db, string account, string eventId, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(db);
        var snapshot = await Document(db, account, eventId, ordinal).GetSnapshotAsync();
        if (!snapshot.Exists) return null;
        var data = snapshot.ToDictionary();
        if (data.Count != 7 || !data.TryGetValue("Account", out var a) || !Equals(a, account) ||
            !data.TryGetValue("EventId", out var e) || !Equals(e, eventId) ||
            !data.TryGetValue("Ordinal", out var o) || !Equals(o, (long)ordinal) ||
            !data.TryGetValue("Sender", out var s) || s is not string sender ||
            !data.TryGetValue("InteractivePayloadJson", out var p) || p is not string json ||
            !data.TryGetValue("State", out var state) || !Equals(state, "Pending") ||
            !data.TryGetValue("CreatedAt", out var time) || time is not Timestamp timestamp)
            throw new InvalidOperationException("Corrupt outbox intent.");
        try
        {
            Validate(sender, "x", timestamp.ToDateTime());
            var message = JsonSerializer.Deserialize<WhatsAppInteractiveMessage>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var prepared = message?.Interactive?.Type switch
            {
                "button" => PreparedInteractivePayload.Buttons(message),
                "list" => PreparedInteractivePayload.List(message),
                _ => throw new InvalidOperationException("Corrupt outbox intent.")
            };
            if (prepared.Json != json) throw new InvalidOperationException("Corrupt outbox intent.");
            return new InteractiveReadback(sender, json);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        { throw new InvalidOperationException("Corrupt outbox intent."); }
    }

    internal sealed record InteractiveDispatchReadback(string Sender, string InteractivePayloadJson, string State, string? Token, long Generation, DateTime? LeaseExpiry);

    internal static async Task<InteractiveDispatchReadback?> LoadInteractiveForDispatch(FirestoreDb db, string account, string eventId, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(db);
        var snapshot = await Document(db, account, eventId, ordinal).GetSnapshotAsync();
        if (!snapshot.Exists) return null;
        var intent = ParseInteractiveClaim(snapshot, account, eventId, ordinal);
        return new(intent.Sender, intent.Json, intent.State, intent.Token, intent.Generation, intent.State == "Pending" ? null : intent.Expiry);
    }

    private static (string Sender, string Json, string State, string? Token, long Generation, DateTime Expiry) ParseInteractiveClaim(DocumentSnapshot snapshot, string account, string eventId, int ordinal)
    {
        var data = snapshot.ToDictionary();
        try
        {
            if (!Equals(data["Account"], account) || !Equals(data["EventId"], eventId) || !Equals(data["Ordinal"], (long)ordinal) ||
                data["Sender"] is not string sender || data["InteractivePayloadJson"] is not string json ||
                data["CreatedAt"] is not Timestamp created || data["State"] is not string state)
                throw new InvalidOperationException();
            Validate(sender, "x", created.ToDateTime());
            var message = JsonSerializer.Deserialize<WhatsAppInteractiveMessage>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var payload = message?.Interactive?.Type switch
            {
                "button" => PreparedInteractivePayload.Buttons(message),
                "list" => PreparedInteractivePayload.List(message),
                _ => throw new InvalidOperationException()
            };
            if (payload.Json != json) throw new InvalidOperationException();
            if (state == "Pending")
            {
                if (data.Count != 7) throw new InvalidOperationException();
                return (sender, json, state, null, 0, default);
            }
            if (state is not ("Claimed" or "Unknown" or "Accepted" or "Failed") || data.Count != (state == "Failed" ? 11 : 10) ||
                data["Token"] is not string token || token.Length != 64 || !token.All(Uri.IsHexDigit) ||
                data["Generation"] is not long generation || generation <= 0 || data["LeaseExpiry"] is not Timestamp expiry ||
                (state == "Failed" && (data["Failure"] is not string failure || failure is not ("Temporary" or "Permanent"))))
                throw new InvalidOperationException();
            return (sender, json, state, token, generation, expiry.ToDateTime());
        }
        catch (Exception ex) when (ex is KeyNotFoundException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
        { throw new InvalidOperationException("Corrupt outbox intent."); }
    }

    internal static Task<Lease?> ClaimInteractive(FirestoreDb db, string account, string eventId, int ordinal, DateTime now, DateTime expiry)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (now.Kind != DateTimeKind.Utc || expiry.Kind != DateTimeKind.Utc || expiry <= now) throw new ArgumentException("Invalid outbox claim.");
        var doc = Document(db, account, eventId, ordinal);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return db.RunTransactionAsync<Lease?>(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(doc);
            if (!snapshot.Exists) return null;
            var intent = ParseInteractiveClaim(snapshot, account, eventId, ordinal);
            if (intent.State != "Pending" && (intent.State != "Claimed" || intent.Expiry > now)) return null;
            var generation = checked(intent.Generation + 1);
            tx.Update(doc, new Dictionary<string, object> { ["State"] = "Claimed", ["Token"] = token, ["Generation"] = generation, ["LeaseExpiry"] = Timestamp.FromDateTime(expiry) });
            return new Lease(token, generation);
        });
    }

    internal static Task<bool> BeginSendInteractive(FirestoreDb db, string account, string eventId, int ordinal, string token, long generation, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (string.IsNullOrEmpty(token) || generation <= 0 || now.Kind != DateTimeKind.Utc) throw new ArgumentException("Invalid outbox transition.");
        var doc = Document(db, account, eventId, ordinal);
        return db.RunTransactionAsync(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(doc);
            if (!snapshot.Exists) return false;
            var intent = ParseInteractiveClaim(snapshot, account, eventId, ordinal);
            if (intent.State != "Claimed" || intent.Token != token || intent.Generation != generation || intent.Expiry <= now) return false;
            tx.Update(doc, new Dictionary<string, object> { ["State"] = "Unknown" });
            return true;
        });
    }

    internal static Task<bool> MarkAcceptedInteractive(FirestoreDb db, string account, string eventId, int ordinal, string token, long generation, DateTime now) =>
        InteractiveTerminalTransition(db, account, eventId, ordinal, token, generation, now, null);

    internal static Task<bool> MarkFailedInteractive(FirestoreDb db, string account, string eventId, int ordinal, string token, long generation, DateTime now, Failure failure) =>
        InteractiveTerminalTransition(db, account, eventId, ordinal, token, generation, now, failure);

    private static Task<bool> InteractiveTerminalTransition(FirestoreDb db, string account, string eventId, int ordinal, string token, long generation, DateTime now, Failure? failure)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (string.IsNullOrEmpty(token) || generation <= 0 || now.Kind != DateTimeKind.Utc || (failure.HasValue && !Enum.IsDefined(failure.Value))) throw new ArgumentException("Invalid outbox transition.");
        var doc = Document(db, account, eventId, ordinal);
        return db.RunTransactionAsync(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(doc);
            if (!snapshot.Exists) return false;
            var intent = ParseInteractiveClaim(snapshot, account, eventId, ordinal);
            if (intent.State != "Unknown" || intent.Token != token || intent.Generation != generation || intent.Expiry <= now) return false;
            var update = new Dictionary<string, object> { ["State"] = failure.HasValue ? "Failed" : "Accepted" };
            if (failure.HasValue) update["Failure"] = failure.Value.ToString();
            tx.Update(doc, update);
            return true;
        });
    }

    internal sealed record Lease(string Token, long Generation);
    internal enum Failure { Temporary, Permanent }


    private static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max;

    private static DocumentReference Document(FirestoreDb db, string account, string eventId, int ordinal)
    {
        if (!Valid(account, 512) || !Valid(eventId, 512) || ordinal != 0) throw new ArgumentException("Invalid outbox identity.");
        try
        {
            var key = $"{account.Length}:{account}{eventId.Length}:{eventId}{ordinal.ToString(CultureInfo.InvariantCulture)}";
            return db.Collection("whatsapp_outbox").Document(Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(key))));
        }
        catch (EncoderFallbackException) { throw new ArgumentException("Invalid outbox identity."); }
    }

    private static void Validate(string sender, string text, DateTime createdAt)
    {
        // Conservative local UTF-16 limit; verify existing replies or split explicitly before activation.
        if (!Valid(sender, 512) || !Valid(text, 4096) || createdAt.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Invalid outbox intent.");
        try { Utf8.GetByteCount(sender); Utf8.GetByteCount(text); }
        catch (EncoderFallbackException) { throw new ArgumentException("Invalid outbox intent."); }
    }

    private static Intent Parse(DocumentSnapshot snapshot)
    {
        try
        {
            var data = snapshot.ToDictionary();
            var ordinal = (long)data["Ordinal"];
            var result = new Intent((string)data["Account"], (string)data["EventId"], checked((int)ordinal),
                (string)data["Sender"], (string)data["Text"], (string)data["State"], ((Timestamp)data["CreatedAt"]).ToDateTime());
            Validate(result.Sender, result.Text, result.CreatedAt);
            if (result.Ordinal < 0 || !Valid(result.Account, 512) || !Valid(result.EventId, 512)) throw new InvalidOperationException();
            _ = Document(snapshot.Reference.Database, result.Account, result.EventId, result.Ordinal);
            if (result.State == "Pending") { if (data.Count != 7) throw new InvalidOperationException(); }
            else
            {
                if (result.State is not ("Claimed" or "Unknown" or "Accepted" or "Failed") || data.Count != (result.State == "Failed" ? 11 : 10) ||
                    data["Token"] is not string token || token.Length != 64 || !token.All(Uri.IsHexDigit) ||
                    data["Generation"] is not long generation || generation <= 0 || data["LeaseExpiry"] is not Timestamp ||
                    (result.State == "Failed" && (data["Failure"] is not string failure || failure is not ("Temporary" or "Permanent"))))
                    throw new InvalidOperationException();
            }
            return result;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidCastException or OverflowException or ArgumentException or InvalidOperationException)
        { throw new InvalidOperationException("Corrupt outbox intent."); }
    }

    internal static Task<Prepared> Read(FirestoreDb db, Transaction tx, string account, string eventId, int ordinal, string sender, string text, DateTime createdAt) =>
        Prepared.Read(db, tx, account, eventId, ordinal, sender, text, createdAt);

    internal static void Stage(Transaction tx, Prepared prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        prepared.Stage(tx);
    }

    internal static Task<Lease?> Claim(FirestoreDb db, string account, string eventId, int ordinal, DateTime now, DateTime expiry)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (now.Kind != DateTimeKind.Utc || expiry.Kind != DateTimeKind.Utc || expiry <= now) throw new ArgumentException("Invalid outbox claim.");
        var doc = Document(db, account, eventId, ordinal);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return db.RunTransactionAsync<Lease?>(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(doc);
            if (!snapshot.Exists) return null;
            var intent = Parse(snapshot);
            if (intent.Account != account || intent.EventId != eventId || intent.Ordinal != ordinal) throw new InvalidOperationException("Corrupt outbox intent.");
            var data = snapshot.ToDictionary();
            if (intent.State != "Pending" && (intent.State != "Claimed" || ((Timestamp)data["LeaseExpiry"]).ToDateTime() > now)) return null;
            var generation = intent.State == "Pending" ? 1 : checked((long)data["Generation"] + 1);
            tx.Update(doc, new Dictionary<string, object> { ["State"] = "Claimed", ["Token"] = token, ["Generation"] = generation, ["LeaseExpiry"] = Timestamp.FromDateTime(expiry) });
            return new Lease(token, generation);
        });
    }

    private static Task<bool> Transition(FirestoreDb db, string account, string eventId, int ordinal, string token, long generation, DateTime now, string from, string to, Failure? failure = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (string.IsNullOrEmpty(token) || generation <= 0 || now.Kind != DateTimeKind.Utc || (failure.HasValue && !Enum.IsDefined(failure.Value))) throw new ArgumentException("Invalid outbox transition.");
        var doc = Document(db, account, eventId, ordinal);
        return db.RunTransactionAsync(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(doc);
            if (!snapshot.Exists) return false;
            var intent = Parse(snapshot);
            if (intent.Account != account || intent.EventId != eventId || intent.Ordinal != ordinal) throw new InvalidOperationException("Corrupt outbox intent.");
            var data = snapshot.ToDictionary();
            if (intent.State != from || (string)data["Token"] != token || (long)data["Generation"] != generation || ((Timestamp)data["LeaseExpiry"]).ToDateTime() <= now) return false;
            var update = new Dictionary<string, object> { ["State"] = to };
            if (failure.HasValue) update["Failure"] = failure.Value.ToString();
            tx.Update(doc, update);
            return true;
        });
    }

    internal static Task<bool> BeginSend(FirestoreDb db, string account, string eventId, int ordinal, string token, long generation, DateTime now) => Transition(db, account, eventId, ordinal, token, generation, now, "Claimed", "Unknown");
    internal static Task<bool> MarkAccepted(FirestoreDb db, string account, string eventId, int ordinal, string token, long generation, DateTime now) => Transition(db, account, eventId, ordinal, token, generation, now, "Unknown", "Accepted");
    internal static Task<bool> MarkFailed(FirestoreDb db, string account, string eventId, int ordinal, string token, long generation, DateTime now, Failure failure) => Transition(db, account, eventId, ordinal, token, generation, now, "Unknown", "Failed", failure);

    internal static async Task<(Intent Intent, long Generation)?> TransactionLoadWithGeneration(FirestoreDb db, Transaction tx, string account, string eventId, int ordinal)
    {
        var snapshot = await tx.GetSnapshotAsync(Document(db, account, eventId, ordinal));
        if (!snapshot.Exists) return null;
        var intent = Parse(snapshot);
        if (intent.Account != account || intent.EventId != eventId || intent.Ordinal != ordinal) return null;
        return (intent, intent.State == "Pending" ? 0 : snapshot.GetValue<long>("Generation"));
    }

    internal static async Task<(string Sender, string State, long Generation)?> TransactionLoadResolutionState(FirestoreDb db, Transaction tx, string account, string eventId, int ordinal)
    {
        var snapshot = await tx.GetSnapshotAsync(Document(db, account, eventId, ordinal));
        if (!snapshot.Exists) return null;
        var data = snapshot.ToDictionary();
        if (data.ContainsKey("Text") && data.ContainsKey("InteractivePayloadJson")) throw new InvalidOperationException("Corrupt outbox intent.");
        if (data.ContainsKey("InteractivePayloadJson"))
        {
            var interactive = ParseInteractiveClaim(snapshot, account, eventId, ordinal);
            return (interactive.Sender, interactive.State, interactive.Generation);
        }
        var intent = Parse(snapshot);
        if (intent.Account != account || intent.EventId != eventId || intent.Ordinal != ordinal) return null;
        return (intent.Sender, intent.State, intent.State == "Pending" ? 0 : snapshot.GetValue<long>("Generation"));
    }

    internal static async Task<(string Sender, string State)?> TransactionLoadBarrierState(FirestoreDb db, Transaction tx, string account, string eventId, int ordinal)
    {
        var snapshot = await tx.GetSnapshotAsync(Document(db, account, eventId, ordinal));
        if (!snapshot.Exists) return null;
        var data = snapshot.ToDictionary();
        if (data.ContainsKey("Text") && data.ContainsKey("InteractivePayloadJson")) throw new InvalidOperationException("Corrupt outbox intent.");
        if (data.ContainsKey("InteractivePayloadJson"))
        {
            var interactive = ParseInteractiveClaim(snapshot, account, eventId, ordinal);
            return ((string)data["Sender"], interactive.State);
        }
        var intent = Parse(snapshot);
        if (intent.Account != account || intent.EventId != eventId || intent.Ordinal != ordinal) throw new InvalidOperationException("Corrupt outbox intent.");
        return (intent.Sender, intent.State);
    }

    internal static async Task<Intent?> TransactionLoad(FirestoreDb db, Transaction tx, string account, string eventId, int ordinal)
    {
        var snapshot = await tx.GetSnapshotAsync(Document(db, account, eventId, ordinal));
        if (!snapshot.Exists) return null;
        var intent = Parse(snapshot);
        if (intent.Account != account || intent.EventId != eventId || intent.Ordinal != ordinal) throw new InvalidOperationException("Corrupt outbox intent.");
        return intent;
    }

    internal static async Task<Intent?> Load(FirestoreDb db, string account, string eventId, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(db);
        var snapshot = await Document(db, account, eventId, ordinal).GetSnapshotAsync();
        if (!snapshot.Exists) return null;
        var result = Parse(snapshot);
        if (result.Account != account || result.EventId != eventId || result.Ordinal != ordinal) throw new InvalidOperationException("Corrupt outbox intent.");
        return result;
    }
}
