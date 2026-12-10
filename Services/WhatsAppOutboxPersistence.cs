using Google.Cloud.Firestore;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Firebase.Services;

internal static class WhatsAppOutboxPersistence
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal sealed record Intent(string Account, string EventId, int Ordinal, string Sender, string Text, string State, DateTime CreatedAt);
    internal sealed record Prepared(Transaction Transaction, DocumentReference Document, Intent Intent, bool Exists);

    private static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max;

    private static DocumentReference Document(FirestoreDb db, string account, string eventId, int ordinal)
    {
        if (!Valid(account, 512) || !Valid(eventId, 512) || ordinal < 0) throw new ArgumentException("Invalid outbox identity.");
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
            if (result.Ordinal < 0 || result.State != "Pending" || data.Count != 7) throw new InvalidOperationException();
            return result;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidCastException or OverflowException or ArgumentException or InvalidOperationException)
        { throw new InvalidOperationException("Corrupt outbox intent."); }
    }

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

    internal static void Stage(Transaction tx, Prepared prepared)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(prepared);
        if (!ReferenceEquals(tx, prepared.Transaction)) throw new ArgumentException("Intent belongs to another transaction.");
        var i = prepared.Intent;
        Validate(i.Sender, i.Text, i.CreatedAt);
        if (i.State != "Pending" || !prepared.Document.Equals(Document(prepared.Document.Database, i.Account, i.EventId, i.Ordinal)))
            throw new ArgumentException("Invalid prepared outbox intent.");
        if (prepared.Exists) return;
        tx.Create(prepared.Document, new Dictionary<string, object> { ["Account"] = i.Account, ["EventId"] = i.EventId,
            ["Ordinal"] = i.Ordinal, ["Sender"] = i.Sender, ["Text"] = i.Text, ["State"] = i.State, ["CreatedAt"] = Timestamp.FromDateTime(i.CreatedAt) });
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
