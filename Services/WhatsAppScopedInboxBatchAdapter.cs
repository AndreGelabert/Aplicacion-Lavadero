using System.Text.Json;
using Google.Cloud.Firestore;

namespace Firebase.Services;

// Registrations are individually durable; retry a partially stored batch unchanged.
internal sealed class WhatsAppScopedInboxBatchAdapter
{
    internal enum BatchResult { Stored, InvalidBatch, StorageFailed }
    private readonly Func<string, string, string, string, Task<WhatsAppWebhookInbox.Result>> register;

    internal WhatsAppScopedInboxBatchAdapter(FirestoreDb db)
        : this(async (account, sender, id, raw) => (await WhatsAppWebhookInbox.RegisterScoped(db, account, sender, id, raw)).Result) { }

    internal WhatsAppScopedInboxBatchAdapter(Func<string, string, string, string, Task<WhatsAppWebhookInbox.Result>> register) =>
        this.register = register ?? throw new ArgumentNullException(nameof(register));

    internal async Task<bool> Register(JsonElement batch) => await RegisterWithResult(batch) == BatchResult.Stored;

    internal async Task<BatchResult> RegisterWithResult(JsonElement batch)
    {
        static bool Text(JsonElement item, string key, out string value)
        {
            value = "";
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String) return false;
            value = field.GetString()!;
            return !string.IsNullOrWhiteSpace(value);
        }
        var messages = new List<(string Account, string Sender, string Id, string Raw)>();
        if (batch.ValueKind != JsonValueKind.Object || !batch.TryGetProperty("entry", out var entries) || entries.ValueKind != JsonValueKind.Array) return BatchResult.InvalidBatch;
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array) return BatchResult.InvalidBatch;
            foreach (var change in changes.EnumerateArray())
            {
                if (!Text(change, "field", out var field)) return BatchResult.InvalidBatch;
                if (field != "messages") continue;
                if (!change.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object) return BatchResult.InvalidBatch;
                if (!value.TryGetProperty("messages", out var items)) continue;
                if (items.ValueKind != JsonValueKind.Array || !value.TryGetProperty("metadata", out var metadata) || !Text(metadata, "phone_number_id", out var account)) return BatchResult.InvalidBatch;
                foreach (var item in items.EnumerateArray())
                {
                    if (!Text(item, "id", out var id) || !Text(item, "from", out var sender)) return BatchResult.InvalidBatch;
                    messages.Add((account, sender, id, item.GetRawText()));
                }
            }
        }
        foreach (var message in messages)
        {
            try
            {
                var result = await register(message.Account, message.Sender, message.Id, message.Raw);
                if (result is not (WhatsAppWebhookInbox.Result.Created or WhatsAppWebhookInbox.Result.Duplicate)) return BatchResult.StorageFailed;
            }
            catch (Exception) { return BatchResult.StorageFailed; }
        }
        return BatchResult.Stored;
    }
}
