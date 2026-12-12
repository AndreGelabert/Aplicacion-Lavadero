using Google.Cloud.Firestore;
using Result = Firebase.Services.WhatsAppOutboxDispatcher.Result;

namespace Firebase.Services;

internal sealed class WhatsAppInteractiveOutboxDispatcher
{
    private readonly string account;
    private readonly Func<string, string, int, Task<WhatsAppOutboxPersistence.InteractiveDispatchReadback?>> load;
    private readonly Func<string, string, int, DateTime, DateTime, Task<WhatsAppOutboxPersistence.Lease?>> claim;
    private readonly Func<string, string, int, WhatsAppOutboxPersistence.Lease, DateTime, Task<bool>> begin, accepted, failed;
    private readonly Func<string, string, CancellationToken, Task<bool>> send;
    private readonly Func<DateTime> clock;
    private readonly TimeSpan duration;

    internal WhatsAppInteractiveOutboxDispatcher(FirestoreDb db, string account, Func<string, string, CancellationToken, Task<bool>> send, TimeSpan duration)
        : this(account, (a,e,o) => WhatsAppOutboxPersistence.LoadInteractiveForDispatch(db,a,e,o),
            (a,e,o,n,x) => WhatsAppOutboxPersistence.ClaimInteractive(db,a,e,o,n,x),
            (a,e,o,l,n) => WhatsAppOutboxPersistence.BeginSendInteractive(db,a,e,o,l.Token,l.Generation,n),
            (a,e,o,l,n) => WhatsAppOutboxPersistence.MarkAcceptedInteractive(db,a,e,o,l.Token,l.Generation,n),
            (a,e,o,l,n) => WhatsAppOutboxPersistence.MarkFailedInteractive(db,a,e,o,l.Token,l.Generation,n,WhatsAppOutboxPersistence.Failure.Permanent),
            send, () => DateTime.UtcNow, duration) { ArgumentNullException.ThrowIfNull(db); }

    internal WhatsAppInteractiveOutboxDispatcher(string account,
        Func<string,string,int,Task<WhatsAppOutboxPersistence.InteractiveDispatchReadback?>> load,
        Func<string,string,int,DateTime,DateTime,Task<WhatsAppOutboxPersistence.Lease?>> claim,
        Func<string,string,int,WhatsAppOutboxPersistence.Lease,DateTime,Task<bool>> begin,
        Func<string,string,int,WhatsAppOutboxPersistence.Lease,DateTime,Task<bool>> accepted,
        Func<string,string,int,WhatsAppOutboxPersistence.Lease,DateTime,Task<bool>> failed,
        Func<string,string,CancellationToken,Task<bool>> send, Func<DateTime> clock, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(account) || duration <= TimeSpan.Zero) throw new ArgumentException("Invalid dispatcher configuration.");
        this.account = account; this.load = load; this.claim = claim; this.begin = begin; this.accepted = accepted; this.failed = failed;
        this.send = send; this.clock = clock; this.duration = duration;
    }

    internal async Task<Result> Dispatch(string account, string eventId, int ordinal, CancellationToken cancellationToken = default)
    {
        var begun = false;
        try
        {
            if (cancellationToken.IsCancellationRequested) return Result.CancelledBeforeSend;
            if (account != this.account) return Result.PendingNotClaimed;
            var intent = await load(account, eventId, ordinal);
            if (intent == null || intent.State is not ("Pending" or "Claimed")) return Result.PendingNotClaimed;
            if (cancellationToken.IsCancellationRequested) return Result.CancelledBeforeSend;
            var now = clock();
            if (intent.State == "Claimed" && (intent.LeaseExpiry == null || intent.LeaseExpiry > now)) return Result.PendingNotClaimed;
            var lease = await claim(account, eventId, ordinal, now, now.Add(duration));
            if (lease == null) return Result.PendingNotClaimed;
            if (cancellationToken.IsCancellationRequested) return Result.CancelledBeforeSend;
            // Begin may commit even if its response fails; do not send or release on uncertainty.
            begun = true;
            if (!await begin(account, eventId, ordinal, lease, clock())) return Result.PendingNotClaimed;
            if (cancellationToken.IsCancellationRequested) return Result.Unknown;
            try
            {
                if (!await send(intent.Sender, intent.InteractivePayloadJson, cancellationToken)) return Result.Unknown;
            }
            catch (WhatsAppOperationException ex) when ((ex.Classification == "auth" && ex.StatusCode is 401 or 403) ||
                (ex.Classification == "permanent" && ex.StatusCode is >= 400 and < 500 and not 429))
            {
                return await failed(account, eventId, ordinal, lease, clock()) ? Result.Failed : Result.Unknown;
            }
            // shortcut: acceptance after lease expiry remains Unknown, upgrade via reviewed lifecycle policy.
            return await accepted(account, eventId, ordinal, lease, clock()) ? Result.Accepted : Result.Unknown;
        }
        catch (Exception) { return begun ? Result.Unknown : cancellationToken.IsCancellationRequested ? Result.CancelledBeforeSend : Result.PendingNotClaimed; }
    }
}
