using System.Text.Json;
using Firebase.Services;

namespace Firebase.Tests.Services;

public class WhatsAppScopedInboxBatchAdapterTests
{
    private static JsonDocument Batch(string account, string messages) => JsonDocument.Parse("{\"entry\":[{\"changes\":[{\"field\":\"messages\",\"value\":{\"metadata\":{\"phone_number_id\":\"" + account + "\"},\"messages\":[" + messages + "]}}]}]}");

    [Fact]
    public async Task PreservesRawMessageAndScopesDuplicatesByAccountAndSender()
    {
        var stored = new Dictionary<(string, string, string), string>();
        var adapter = new WhatsAppScopedInboxBatchAdapter((account, sender, id, raw) =>
        {
            var key = (account, sender, id);
            if (stored.TryGetValue(key, out var previous)) return Task.FromResult(previous == raw ? WhatsAppWebhookInbox.Result.Duplicate : WhatsAppWebhookInbox.Result.Conflict);
            stored.Add(key, raw);
            return Task.FromResult(WhatsAppWebhookInbox.Result.Created);
        });
        const string raw = "{ \"id\": \"one\", \"from\": \"sender\", \"extra\": true }";
        using var first = Batch("account-a", raw);
        using var second = Batch("account-b", raw);
        Assert.True(await adapter.Register(first.RootElement));
        Assert.True(await adapter.Register(first.RootElement));
        Assert.True(await adapter.Register(second.RootElement));
        Assert.Equal(2, stored.Count);
        Assert.All(stored.Values, value => Assert.Equal(raw, value));
    }

    [Fact]
    public async Task ValidatesWholeBatchBeforeRegistrationAndAcceptsStatusOnly()
    {
        var calls = 0;
        var adapter = new WhatsAppScopedInboxBatchAdapter((a, s, id, raw) => { calls++; return Task.FromResult(WhatsAppWebhookInbox.Result.Created); });
        using var malformed = Batch("account", "{\"id\":\"one\",\"from\":\"sender\"},{\"id\":\"two\"}");
        Assert.False(await adapter.Register(malformed.RootElement));
        Assert.Equal(0, calls);
        using var status = JsonDocument.Parse("{\"entry\":[{\"changes\":[{\"field\":\"messages\",\"value\":{\"statuses\":[]}}]}]}");
        Assert.True(await adapter.Register(status.RootElement));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PartialFailureCanResumeWithoutRegisteringFirstMessageTwice()
    {
        var stored = new HashSet<string>();
        var fail = true;
        var adapter = new WhatsAppScopedInboxBatchAdapter((a, s, id, raw) =>
        {
            if (id == "two" && fail) throw new InvalidOperationException("storage unavailable");
            return Task.FromResult(stored.Add(id) ? WhatsAppWebhookInbox.Result.Created : WhatsAppWebhookInbox.Result.Duplicate);
        });
        using var batch = Batch("account", "{\"id\":\"one\",\"from\":\"sender\"},{\"id\":\"two\",\"from\":\"sender\"}");
        Assert.False(await adapter.Register(batch.RootElement));
        Assert.Single(stored);
        fail = false;
        Assert.True(await adapter.Register(batch.RootElement));
        Assert.Equal(2, stored.Count);
    }
}
