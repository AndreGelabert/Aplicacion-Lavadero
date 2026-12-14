using Firebase.Services;

namespace Firebase.Tests.Services;

public class WhatsAppOutboxDispatcherTests
{
    private sealed class Fake
    {
        public string State = "Pending", LoadedAccount = "account";
        public bool Missing, BeginResult = true, SendResult = true, FinishResult = true;
        public Exception? LoadError, BeginError, SendError, FinishError;
        public int Claims, Begins, Sends, Finishes;
        public Action? OnClaim, OnBegin, OnSend;
        public DateTime Now = DateTime.UnixEpoch;
        private readonly object gate = new();
        public WhatsAppOutboxDispatcher Make() => new("account",
            (a, e, o) => { if (LoadError != null) throw LoadError; return Task.FromResult<WhatsAppOutboxPersistence.Intent?>(Missing ? null : new(LoadedAccount, e, o, "recipient", "text", State, DateTime.UnixEpoch)); },
            (a, e, o, now, expiry) => { lock (gate) { Claims++; if (State != "Pending") return Task.FromResult<WhatsAppOutboxPersistence.Lease?>(null); State = "Claimed"; OnClaim?.Invoke(); return Task.FromResult<WhatsAppOutboxPersistence.Lease?>(new("token", 1)); } },
            (a, e, o, lease, now) => { Begins++; if (!BeginResult || now >= DateTime.UnixEpoch.AddMinutes(1)) return Task.FromResult(false); OnBegin?.Invoke(); if (BeginError != null) throw BeginError; State = "Unknown"; return Task.FromResult(true); },
            (a, e, o, lease, now) => Finish("Accepted", now),
            (a, e, o, lease, now) => Finish("Failed", now),
            (to, text, ct) => { Assert.Equal("Unknown", State); Assert.Equal("recipient", to); Assert.Equal("text", text); Sends++; OnSend?.Invoke(); if (SendError != null) throw SendError; return Task.FromResult(SendResult); },
            () => Now, TimeSpan.FromMinutes(1));
        private Task<bool> Finish(string state, DateTime now) { Finishes++; if (FinishError != null) throw FinishError; if (!FinishResult || now >= DateTime.UnixEpoch.AddMinutes(1)) return Task.FromResult(false); State = state; return Task.FromResult(true); }
    }

    [Fact] public async Task AcceptedAndNoResend() { var f = new Fake(); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Accepted", f.State); Assert.Equal(1, f.Sends); }
    [Theory] [InlineData("wrong", false, "account")] [InlineData("account", true, "account")] [InlineData("account", false, "wrong")]
    public async Task InvalidAccountOrMissingNeverClaims(string account, bool missing, string loaded) { var f = new Fake { Missing = missing, LoadedAccount = loaded }; Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch(account, "event", 0)); Assert.Equal(0, f.Claims); Assert.Equal(0, f.Sends); Assert.Equal("Pending", f.State); }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task BeginFailureNeverSends(bool throws) { var f = new Fake { BeginResult = throws, BeginError = throws ? new InvalidOperationException() : null }; await f.Make().Dispatch("account", "event", 0); Assert.Equal(0, f.Sends); Assert.Equal("Claimed", f.State); }
    [Fact] public async Task ExpiredLeaseNeverSends() { var f = new Fake(); f.OnClaim = () => f.Now = f.Now.AddMinutes(1); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Claimed", f.State); Assert.Equal(1, f.Begins); Assert.Equal(0, f.Sends); Assert.Equal(0, f.Finishes); }
    [Theory] [InlineData("false")] [InlineData("transport")] [InlineData("cancel")] [InlineData("exception")] [InlineData("transient")]
    public async Task AmbiguousNeverResends(string mode) { var f = new Fake { SendResult = false, SendError = mode switch { "transport" => new WhatsAppOperationException("text", "uncertain transport"), "cancel" => new OperationCanceledException(), "exception" => new InvalidOperationException(), "transient" => new WhatsAppOperationException("text", "transient", 429), _ => null } }; Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Unknown", f.State); Assert.Equal(1, f.Sends); Assert.Equal(0, f.Finishes); }
    [Theory] [InlineData("auth", 401)] [InlineData("permanent", 400)]
    public async Task KnownRejectionFails(string kind, int status) { var f = new Fake { SendError = new WhatsAppOperationException("text", kind, status) }; Assert.Equal(WhatsAppOutboxDispatcher.Result.Failed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Failed", f.State); Assert.Equal(1, f.Sends); }
    [Fact] public async Task CancellationAfterBeginNeverSends() { using var c = new CancellationTokenSource(); var f = new Fake { OnBegin = c.Cancel }; var result = await f.Make().Dispatch("account", "event", 0, c.Token); Assert.Equal(0, f.Sends); Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, result); Assert.Equal("Unknown", f.State); Assert.Equal(0, f.Finishes); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(1, f.Claims); }
    [Fact] public async Task BeginExceptionAfterCommitNeverReclaims() { var f = new Fake { BeginError = new InvalidOperationException() }; f.OnBegin = () => f.State = "Unknown"; Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Unknown", f.State); Assert.Equal(1, f.Claims); Assert.Equal(0, f.Sends); Assert.Equal(0, f.Finishes); }
    [Theory] [InlineData("Accepted")] [InlineData("Unknown")] [InlineData("Failed")] public async Task TerminalNeverClaims(string state) { var f = new Fake { State = state }; Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(state, f.State); Assert.Equal(0, f.Claims); Assert.Equal(0, f.Sends); }
    [Fact] public async Task LoadExceptionNeverClaims() { var f = new Fake { LoadError = new InvalidOperationException() }; Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Pending", f.State); Assert.Equal(0, f.Claims); Assert.Equal(0, f.Sends); }
    [Fact] public async Task CancellationBeforeBeginNeverSends() { using var c = new CancellationTokenSource(); var f = new Fake { OnClaim = c.Cancel }; Assert.Equal(WhatsAppOutboxDispatcher.Result.CancelledBeforeSend, await f.Make().Dispatch("account", "event", 0, c.Token)); Assert.Equal(0, f.Begins); Assert.Equal(0, f.Sends); }
    [Theory] [InlineData(false)] [InlineData(true)] public async Task FailedCompletionIsUnknown(bool throws) { var f = new Fake { FinishResult = false, FinishError = throws ? new InvalidOperationException() : null }; Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Unknown", f.State); Assert.Equal(1, f.Sends); Assert.Equal(1, f.Finishes); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(1, f.Claims); }
    [Fact] public async Task LateAcceptanceRemainsUnknown() { var f = new Fake(); f.OnSend = () => f.Now = f.Now.AddMinutes(1); Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Unknown", f.State); }
    [Fact] public async Task ConcurrentClaimSendsOnce() { var f = new Fake(); await Task.WhenAll(Task.Run(() => f.Make().Dispatch("account", "event", 0)), Task.Run(() => f.Make().Dispatch("account", "event", 0))); Assert.Equal(1, f.Sends); }
}
