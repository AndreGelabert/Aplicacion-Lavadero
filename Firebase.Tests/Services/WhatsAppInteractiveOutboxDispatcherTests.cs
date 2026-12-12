using Firebase.Models.WhatsApp;
using Firebase.Services;

namespace Firebase.Tests.Services;

public class WhatsAppInteractiveOutboxDispatcherTests
{
    private sealed class Fake
    {
        public string State = "Pending";
        public bool Missing, DenyClaim, DenyBegin, DenyFinish, SendResult = true;
        public Exception? LoadError, ClaimError, BeginError, SendError, FinishError;
        public Action? OnLoad, OnClaim, OnBegin, OnSend;
        public int Claims, Begins, Sends, Finishes;
        public DateTime Now = DateTime.UnixEpoch, Expiry = DateTime.UnixEpoch;
        private readonly object gate = new();
        public readonly string Json = WhatsAppOutboxPersistence.PreparedInteractivePayload.Buttons(new WhatsAppInteractiveMessage
        {
            To = "recipient", Interactive = new WhatsAppInteractive { Type = "button", Body = new WhatsAppInteractiveBody { Text = "body" },
                Action = new WhatsAppInteractiveAction { Buttons = new() { new WhatsAppButton { Reply = new WhatsAppReply { Id = "id", Title = "title" } } } } }
        }).Json;
        public WhatsAppInteractiveOutboxDispatcher Make() => new("account",
            (a,e,o) => { OnLoad?.Invoke(); if (LoadError != null) throw LoadError; return Task.FromResult<WhatsAppOutboxPersistence.InteractiveDispatchReadback?>(Missing ? null : new("recipient", Json, State, State == "Pending" ? null : "token", 1, State == "Pending" ? null : Expiry)); },
            (a,e,o,n,x) => { lock (gate) { Claims++; if (ClaimError != null) throw ClaimError; if (DenyClaim || (State != "Pending" && (State != "Claimed" || Expiry > n))) return Task.FromResult<WhatsAppOutboxPersistence.Lease?>(null); State = "Claimed"; Expiry = x; OnClaim?.Invoke(); return Task.FromResult<WhatsAppOutboxPersistence.Lease?>(new("token", 1)); } },
            (a,e,o,l,n) => { Begins++; if (DenyBegin) return Task.FromResult(false); State = "Unknown"; OnBegin?.Invoke(); if (BeginError != null) throw BeginError; return Task.FromResult(true); },
            (a,e,o,l,n) => Finish("Accepted"), (a,e,o,l,n) => Finish("Failed"),
            (to,json,ct) => { Assert.Equal("Unknown", State); Assert.Equal("recipient", to); Assert.Equal(Json, json); Sends++; OnSend?.Invoke(); if (SendError != null) throw SendError; return Task.FromResult(SendResult); },
            () => Now, TimeSpan.FromMinutes(1));
        private Task<bool> Finish(string state) { Finishes++; if (FinishError != null) throw FinishError; if (DenyFinish) return Task.FromResult(false); State = state; return Task.FromResult(true); }
    }

    [Theory] [InlineData("Pending")] [InlineData("Claimed")]
    public async Task EligibleIsAcceptedOnce(string state) { var f = new Fake { State = state }; var d = f.Make(); Assert.Equal(WhatsAppOutboxDispatcher.Result.Accepted, await d.Dispatch("account", "event", 0)); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await d.Dispatch("account", "event", 0)); Assert.Equal("Accepted", f.State); Assert.Equal(1, f.Claims); Assert.Equal(1, f.Begins); Assert.Equal(1, f.Sends); Assert.Equal(1, f.Finishes); }
    [Theory] [InlineData("Unknown")] [InlineData("Accepted")] [InlineData("Failed")]
    public async Task TerminalNeverClaims(string state) { var f = new Fake { State = state }; Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(state, f.State); Assert.Equal(0, f.Claims); Assert.Equal(0, f.Sends); }
    [Fact] public async Task LiveClaimIsNotStolen() { var f = new Fake { State = "Claimed", Expiry = DateTime.UnixEpoch.AddMinutes(1) }; Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Claimed", f.State); Assert.Equal(0, f.Begins); Assert.Equal(0, f.Sends); }
    [Theory] [InlineData("missing")] [InlineData("load")] [InlineData("account")] [InlineData("claim")] [InlineData("claimException")]
    public async Task NoClaimOrLoadFailureDoesNotSend(string mode) { var f = new Fake { Missing = mode == "missing", LoadError = mode == "load" ? new InvalidOperationException() : null, DenyClaim = mode == "claim", ClaimError = mode == "claimException" ? new InvalidOperationException() : null }; Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch(mode == "account" ? "wrong" : "account", "event", 0)); Assert.Equal("Pending", f.State); Assert.Equal(0, f.Begins); Assert.Equal(0, f.Sends); Assert.Equal(0, f.Finishes); }
    [Fact] public async Task BeginDeniedDoesNotSend() { var f = new Fake { DenyBegin = true }; Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Claimed", f.State); Assert.Equal(0, f.Sends); Assert.Equal(0, f.Finishes); }
    [Fact] public async Task BeginExceptionAfterCommitRemainsUnknown() { var f = new Fake { BeginError = new InvalidOperationException() }; Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Unknown", f.State); Assert.Equal(1, f.Claims); Assert.Equal(0, f.Sends); }
    [Theory] [InlineData("false")] [InlineData("exception")] [InlineData("cancel")] [InlineData("transient")] [InlineData("auth429")] [InlineData("permanent500")]
    public async Task UncertainSendNeverRetries(string mode) { var f = new Fake { SendResult = false, SendError = mode switch { "exception" => new InvalidOperationException(), "cancel" => new OperationCanceledException(), "transient" => new WhatsAppOperationException("interactive", "transient", 429), "auth429" => new WhatsAppOperationException("interactive", "auth", 429), "permanent500" => new WhatsAppOperationException("interactive", "permanent", 500), _ => null } }; Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await f.Make().Dispatch("account", "event", 0)); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Unknown", f.State); Assert.Equal(1, f.Claims); Assert.Equal(1, f.Sends); Assert.Equal(0, f.Finishes); }
    [Theory] [InlineData("auth", 401)] [InlineData("auth", 403)] [InlineData("permanent", 400)] [InlineData("permanent", 499)]
    public async Task KnownRejectionFails(string kind, int code) { var f = new Fake { SendError = new WhatsAppOperationException("interactive", kind, code) }; Assert.Equal(WhatsAppOutboxDispatcher.Result.Failed, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Failed", f.State); Assert.Equal(1, f.Sends); Assert.Equal(1, f.Finishes); }
    [Theory] [InlineData(false)] [InlineData(true)] public async Task AcceptedWriteFailureRemainsUnknown(bool throws) { var f = new Fake { DenyFinish = true, FinishError = throws ? new InvalidOperationException() : null }; Assert.Equal(WhatsAppOutboxDispatcher.Result.Unknown, await f.Make().Dispatch("account", "event", 0)); Assert.Equal("Unknown", f.State); Assert.Equal(1, f.Sends); Assert.Equal(1, f.Finishes); Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, await f.Make().Dispatch("account", "event", 0)); }
    [Theory] [InlineData("before")] [InlineData("load")] [InlineData("claim")] [InlineData("begin")]
    public async Task CancellationRespectsSendBoundary(string at) { using var c = new CancellationTokenSource(); var f = new Fake(); if (at == "before") c.Cancel(); if (at == "load") f.OnLoad = c.Cancel; if (at == "claim") f.OnClaim = c.Cancel; if (at == "begin") f.OnBegin = c.Cancel; Assert.Equal(at == "begin" ? WhatsAppOutboxDispatcher.Result.Unknown : WhatsAppOutboxDispatcher.Result.CancelledBeforeSend, await f.Make().Dispatch("account", "event", 0, c.Token)); Assert.Equal(at == "begin" ? "Unknown" : at == "claim" ? "Claimed" : "Pending", f.State); Assert.Equal(0, f.Sends); Assert.Equal(0, f.Finishes); }
    [Fact] public async Task TwoCallersSendOnce() { var f = new Fake(); await Task.WhenAll(Task.Run(() => f.Make().Dispatch("account", "event", 0)), Task.Run(() => f.Make().Dispatch("account", "event", 0))); Assert.Equal("Accepted", f.State); Assert.Equal(1, f.Begins); Assert.Equal(1, f.Sends); Assert.Equal(1, f.Finishes); }
}
