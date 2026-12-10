using Google.Cloud.Firestore;
using System.Security.Cryptography;
using System.Text;

namespace Firebase.Services;

/// <summary>Stores caller-validated messages; does not authenticate, process or deliver them.
/// Payload identity is exact ordinal text. Claims do not guarantee exactly-once processing:
/// effects must be idempotent because a worker can crash after applying them.</summary>
internal static class WhatsAppWebhookInbox
{
    internal enum Result { Created, Duplicate, Conflict, Corrupt }
    internal sealed record Lease(string Token, long Generation);
    private const int MaxPayloadBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 512 } &&
        id.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.' or '=');

    private static bool ValidPayload(string? payload)
    {
        if (string.IsNullOrEmpty(payload)) return false;
        try { return Utf8.GetByteCount(payload) <= MaxPayloadBytes; }
        catch (EncoderFallbackException) { return false; }
    }

    private static DocumentReference Document(FirestoreDb db, string id) =>
        db.Collection("whatsapp_inbox").Document(Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(id))));

    private static bool ValidRecord(Dictionary<string, object> data, string id)
    {
        if (!data.TryGetValue("Id", out var storedId) || storedId is not string existingId || existingId != id ||
            !data.TryGetValue("Payload", out var payload) || payload is not string text || !ValidPayload(text) ||
            !data.TryGetValue("State", out var state) || state is not string status) return false;
        if (status == "Pending") return data.Count == 3;
        return (status == "Claimed" || status == "Completed") && data.Count == 6 &&
            data.TryGetValue("Token", out var token) && token is string t && t.Length == 64 && t.All(Uri.IsHexDigit) &&
            data.TryGetValue("Generation", out var generation) && generation is long g && g > 0 &&
            data.TryGetValue("LeaseExpiry", out var expiry) && expiry is Timestamp;
    }

    internal sealed record Registration(Result Result, long? Sequence);

    private static string ScopedKey(string first, string second) =>
        Convert.ToHexString(SHA256.HashData(Utf8.GetBytes($"{first.Length}:{first}{second.Length}:{second}")));

    internal static Task<Registration> RegisterScoped(FirestoreDb db, string account, string sender, string messageId, string payload)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!ValidId(account) || !ValidId(sender) || !ValidId(messageId) || !ValidPayload(payload))
            throw new ArgumentException("Invalid inbox message.");
        var message = db.Collection("whatsapp_inbox_scoped").Document(ScopedKey(account, messageId));
        var conversation = db.Collection("whatsapp_inbox_conversations").Document(ScopedKey(account, sender));
        return db.RunTransactionAsync(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(message);
            if (snapshot.Exists)
            {
                var data = snapshot.ToDictionary();
                if (!ValidScopedLifecycle(data) || !data.TryGetValue("Account", out var a) || a is not string storedAccount || storedAccount != account ||
                    !data.TryGetValue("Id", out var id) || id is not string storedId || storedId != messageId ||
                    !data.TryGetValue("Sender", out var s) || s is not string storedSender || !ValidId(storedSender) ||
                    !data.TryGetValue("Payload", out var p) || p is not string storedPayload || !ValidPayload(storedPayload) ||
                    !data.TryGetValue("Sequence", out var seq) || seq is not long sequence || sequence <= 0)
                    return new Registration(Result.Corrupt, null);
                return storedSender == sender && storedPayload == payload
                    ? new Registration(Result.Duplicate, sequence) : new Registration(Result.Conflict, null);
            }
            var counter = await tx.GetSnapshotAsync(conversation);
            long previous = 0;
            if (counter.Exists)
            {
                var data = counter.ToDictionary();
                if ((data.Count != 3 && data.Count != 4) || !data.TryGetValue("Account", out var a) || a is not string storedAccount || storedAccount != account ||
                    !data.TryGetValue("Sender", out var s) || s is not string storedSender || storedSender != sender ||
                    !data.TryGetValue("Sequence", out var seq) || seq is not long value || value <= 0 ||
                    (data.Count == 4 && (!data.TryGetValue("Head", out var h) || h is not long head || head <= 0 || head - 1 > value)))
                    return new Registration(Result.Corrupt, null);
                previous = value;
            }
            var latest = await tx.GetSnapshotAsync(db.Collection("whatsapp_inbox_scoped")
                .WhereEqualTo("Account", account).WhereEqualTo("Sender", sender).OrderByDescending("Sequence").Limit(1));
            if (latest.Count == 0 ? counter.Exists :
                !counter.Exists || !latest.Documents[0].TryGetValue<long>("Sequence", out var highest) || highest != previous)
                return new Registration(Result.Corrupt, null);
            var next = checked(previous + 1);
            tx.Create(message, new Dictionary<string, object> { ["Account"] = account, ["Sender"] = sender, ["Id"] = messageId, ["Payload"] = payload, ["State"] = "Pending", ["Sequence"] = next });
            if (counter.Exists) tx.Update(conversation, new Dictionary<string, object> { ["Sequence"] = next });
            else tx.Create(conversation, new Dictionary<string, object> { ["Account"] = account, ["Sender"] = sender, ["Sequence"] = next });
            return new Registration(Result.Created, next);
        });
    }

    private static bool ValidScopedLifecycle(Dictionary<string, object> data)
    {
        if (!data.TryGetValue("State", out var value) || value is not string state) return false;
        if (state == "Pending") return data.Count == 6;
        return (state == "Claimed" || state == "Completed") && data.Count == 9 &&
            data.TryGetValue("Token", out var t) && t is string token && token.Length == 64 && token.All(Uri.IsHexDigit) &&
            data.TryGetValue("Generation", out var g) && g is long generation && generation > 0 &&
            data.TryGetValue("LeaseExpiry", out var e) && e is Timestamp;
    }

    internal static Task<Lease?> ClaimScoped(FirestoreDb db, string account, string sender, string id, DateTime now, DateTime expiry)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!ValidId(account) || !ValidId(sender) || !ValidId(id) || now.Kind != DateTimeKind.Utc || expiry.Kind != DateTimeKind.Utc || expiry <= now)
            throw new ArgumentException("Invalid inbox claim.");
        var message = db.Collection("whatsapp_inbox_scoped").Document(ScopedKey(account, id));
        var conversation = db.Collection("whatsapp_inbox_conversations").Document(ScopedKey(account, sender));
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return db.RunTransactionAsync<Lease?>(async tx =>
        {
            var counter = await tx.GetSnapshotAsync(conversation);
            var snapshot = await tx.GetSnapshotAsync(message);
            if (!counter.Exists || !snapshot.Exists) return null;
            var data = snapshot.ToDictionary();
            if (!ValidScopedLifecycle(data) || !data.TryGetValue("Account", out var a) || !Equals(a, account) ||
                !data.TryGetValue("Sender", out var s) || !Equals(s, sender) || !data.TryGetValue("Id", out var i) || !Equals(i, id) ||
                !data.TryGetValue("Sequence", out var q) || q is not long sequence || sequence <= 0 ||
                !data.TryGetValue("Payload", out var p) || p is not string payload || !ValidPayload(payload))
                throw new InvalidOperationException("Corrupt inbox message.");
            var c = counter.ToDictionary();
            if (!c.TryGetValue("Account", out var ca) || !Equals(ca, account) || !c.TryGetValue("Sender", out var cs) || !Equals(cs, sender) ||
                !c.TryGetValue("Sequence", out var max) || max is not long highest || highest < sequence ||
                (c.Count != 3 && c.Count != 4) || (c.Count == 4 && (!c.TryGetValue("Head", out var h) || h is not long n || n <= 0 || n - 1 > highest)))
                throw new InvalidOperationException("Corrupt inbox conversation.");
            var head = c.Count == 3 ? 1L : (long)c["Head"];
            if (sequence != head) return null;
            var state = (string)data["State"];
            if (state == "Completed" || (state == "Claimed" && ((Timestamp)data["LeaseExpiry"]).ToDateTime() > now)) return null;
            var generation = state == "Pending" ? 1 : checked((long)data["Generation"] + 1);
            tx.Update(message, new Dictionary<string, object> { ["State"] = "Claimed", ["Token"] = token, ["Generation"] = generation, ["LeaseExpiry"] = Timestamp.FromDateTime(expiry) });
            return new Lease(token, generation);
        });
    }

    internal static Task<bool> CompleteScoped(FirestoreDb db, string account, string sender, string id, string token, long generation, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!ValidId(account) || !ValidId(sender) || !ValidId(id) || string.IsNullOrEmpty(token) || generation <= 0 || now.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Invalid inbox completion.");
        return db.RunTransactionAsync(async tx =>
        {
            var completion = await ReadScopedCompletion(db, tx, account, sender, id, token, generation, now);
            if (completion == null) return false;
            StageScopedCompletion(tx, completion);
            return true;
        });
    }

    internal sealed class ScopedCompletion
    {
        internal readonly Transaction Transaction;
        internal readonly DocumentReference Message, Conversation;
        internal readonly long NextHead;
        internal ScopedCompletion(Transaction transaction, DocumentReference message, DocumentReference conversation, long nextHead) =>
            (Transaction, Message, Conversation, NextHead) = (transaction, message, conversation, nextHead);
    }

    // Read before any transaction writes; stage only in this same callback and transaction.
    internal static async Task<ScopedCompletion?> ReadScopedCompletion(FirestoreDb db, Transaction tx, string account, string sender, string id, string token, long generation, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tx);
        if (!ValidId(account) || !ValidId(sender) || !ValidId(id) || string.IsNullOrEmpty(token) || generation <= 0 || now.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Invalid inbox completion.");
        var message = db.Collection("whatsapp_inbox_scoped").Document(ScopedKey(account, id));
        var conversation = db.Collection("whatsapp_inbox_conversations").Document(ScopedKey(account, sender));
            var counter = await tx.GetSnapshotAsync(conversation);
            var snapshot = await tx.GetSnapshotAsync(message);
            if (!counter.Exists || !snapshot.Exists) return null;
            var data = snapshot.ToDictionary();
            var c = counter.ToDictionary();
            if (!ValidScopedLifecycle(data) || !data.TryGetValue("Account", out var a) || !Equals(a, account) ||
                !data.TryGetValue("Sender", out var s) || !Equals(s, sender) || !data.TryGetValue("Id", out var i) || !Equals(i, id) ||
                !data.TryGetValue("Payload", out var p) || p is not string payload || !ValidPayload(payload) ||
                !data.TryGetValue("Sequence", out var q) || q is not long sequence || sequence <= 0 ||
                !c.TryGetValue("Account", out var ca) || !Equals(ca, account) || !c.TryGetValue("Sender", out var cs) || !Equals(cs, sender) ||
                !c.TryGetValue("Sequence", out var max) || max is not long highest || highest < sequence ||
                (c.Count != 3 && c.Count != 4) || (c.Count == 4 && (!c.TryGetValue("Head", out var h) || h is not long n || n <= 0 || n - 1 > highest)))
                throw new InvalidOperationException("Corrupt inbox conversation or message.");
            var head = c.Count == 3 ? 1L : (long)c["Head"];
            if (sequence != head || (string)data["State"] != "Claimed" || (string)data["Token"] != token || (long)data["Generation"] != generation ||
                ((Timestamp)data["LeaseExpiry"]).ToDateTime() <= now) return null;
            return new ScopedCompletion(tx, message, conversation, checked(head + 1));
    }

    internal static void StageScopedCompletion(Transaction tx, ScopedCompletion completion)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(completion);
        if (!ReferenceEquals(tx, completion.Transaction)) throw new ArgumentException("Completion belongs to another transaction.");
        tx.Update(completion.Message, new Dictionary<string, object> { ["State"] = "Completed" });
        tx.Update(completion.Conversation, new Dictionary<string, object> { ["Head"] = completion.NextHead });
    }

    internal static Task<Result> Register(FirestoreDb db, string id, string payload)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!ValidId(id) || !ValidPayload(payload)) throw new ArgumentException("Invalid inbox message.");
        var doc = Document(db, id);
        return db.RunTransactionAsync(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(doc);
            if (!snapshot.Exists)
            {
                tx.Create(doc, new Dictionary<string, object> { ["Id"] = id, ["Payload"] = payload, ["State"] = "Pending" });
                return Result.Created;
            }
            var data = snapshot.ToDictionary();
            if (!ValidRecord(data, id)) return Result.Corrupt;
            return (string)data["Payload"] == payload ? Result.Duplicate : Result.Conflict;
        });
    }

    internal static Task<Lease?> Claim(FirestoreDb db, string id, DateTime now, DateTime expiry)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!ValidId(id) || now.Kind != DateTimeKind.Utc || expiry.Kind != DateTimeKind.Utc || expiry <= now)
            throw new ArgumentException("Invalid inbox claim.");
        var doc = Document(db, id);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return db.RunTransactionAsync<Lease?>(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(doc);
            if (!snapshot.Exists) return null;
            var data = snapshot.ToDictionary();
            if (!ValidRecord(data, id)) throw new InvalidOperationException("Corrupt inbox message.");
            var state = (string)data["State"];
            if (state == "Completed" || (state == "Claimed" && ((Timestamp)data["LeaseExpiry"]).ToDateTime() > now)) return null;
            var generation = state == "Pending" ? 1 : checked((long)data["Generation"] + 1);
            tx.Update(doc, new Dictionary<string, object> { ["State"] = "Claimed", ["Token"] = token, ["Generation"] = generation, ["LeaseExpiry"] = Timestamp.FromDateTime(expiry) });
            return new Lease(token, generation);
        });
    }

    internal static Task<bool> Complete(FirestoreDb db, string id, string token, long generation, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!ValidId(id) || string.IsNullOrEmpty(token) || generation <= 0 || now.Kind != DateTimeKind.Utc) throw new ArgumentException("Invalid inbox completion.");
        var doc = Document(db, id);
        return db.RunTransactionAsync(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(doc);
            if (!snapshot.Exists) return false;
            var data = snapshot.ToDictionary();
            if (!ValidRecord(data, id)) throw new InvalidOperationException("Corrupt inbox message.");
            if ((string)data["State"] != "Claimed" || (string)data["Token"] != token || (long)data["Generation"] != generation ||
                ((Timestamp)data["LeaseExpiry"]).ToDateTime() <= now) return false;
            tx.Update(doc, new Dictionary<string, object> { ["State"] = "Completed" });
            return true;
        });
    }
}
