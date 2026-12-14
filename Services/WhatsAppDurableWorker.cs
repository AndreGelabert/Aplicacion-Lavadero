using Google.Cloud.Firestore;

namespace Firebase.Services;

internal sealed class WhatsAppDurableWorker
{
    private const int PageSize = 100;
    private readonly FirestoreDb _db;
    private readonly WhatsAppFlowService _flowService;
    private readonly MetaWhatsAppService _meta;
    private readonly ILogger<WhatsAppDurableWorker> _logger;
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _leaseDuration;
    private readonly int _maxProcessingAttempts;

    public WhatsAppDurableWorker(
        FirestoreDb db,
        WhatsAppFlowService flowService,
        MetaWhatsAppService metaWhatsAppService,
        ILogger<WhatsAppDurableWorker> logger)
        : this(db, flowService, metaWhatsAppService, logger, () => DateTime.UtcNow, TimeSpan.FromMinutes(2), 5)
    {
    }

    internal WhatsAppDurableWorker(
        FirestoreDb db,
        WhatsAppFlowService flowService,
        MetaWhatsAppService metaWhatsAppService,
        ILogger<WhatsAppDurableWorker> logger,
        Func<DateTime> clock,
        TimeSpan leaseDuration,
        int maxProcessingAttempts = 5)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _flowService = flowService ?? throw new ArgumentNullException(nameof(flowService));
        _meta = metaWhatsAppService ?? throw new ArgumentNullException(nameof(metaWhatsAppService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        if (maxProcessingAttempts <= 0) throw new ArgumentOutOfRangeException(nameof(maxProcessingAttempts));
        _leaseDuration = leaseDuration;
        _maxProcessingAttempts = maxProcessingAttempts;
    }

    internal async Task<int> RunCycleAsync(CancellationToken cancellationToken = default)
    {
        var account = _meta.AccountId;
        if (string.IsNullOrWhiteSpace(account)) return 0;

        var readReceiptTasks = new List<Task>();
        var dispatched = await DispatchPendingOutboxAsync(account, cancellationToken);
        var processed = await ProcessConversationsAsync(account, readReceiptTasks, cancellationToken);
        if (processed > 0)
        {
            dispatched += await DispatchPendingOutboxAsync(account, cancellationToken);
        }
        if (readReceiptTasks.Count > 0)
        {
            await Task.WhenAll(readReceiptTasks);
        }
        return processed + dispatched;
    }

    private async Task<int> DispatchPendingOutboxAsync(string account, CancellationToken cancellationToken)
    {
        var textDispatcher = new WhatsAppOutboxDispatcher(
            _db, account, (sender, text, _) => _meta.SendTextMessage(sender, text), _leaseDuration);
        var interactiveDispatcher = new WhatsAppInteractiveOutboxDispatcher(
            _db, account, (sender, json, _) => _meta.SendPreparedInteractive(sender, json), _leaseDuration);

        var count = 0;
        var snapshot = await _db.Collection("whatsapp_outbox")
            .WhereIn("State", new[] { "Pending", "Claimed" })
            .GetSnapshotAsync(cancellationToken);

        foreach (var doc in snapshot.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var data = doc.ToDictionary();
            if (!data.TryGetValue("Account", out var acc) || !Equals(acc, account) ||
                !data.TryGetValue("EventId", out var ev) || ev is not string eventId || string.IsNullOrWhiteSpace(eventId) ||
                !data.TryGetValue("Ordinal", out var ord) || ord is not long ordinal || ordinal != 0 ||
                !data.TryGetValue("State", out var st) || st is not string state)
                continue;

            var now = _clock();
            var eligible = state == "Pending" ||
                           (state == "Claimed" && data.TryGetValue("LeaseExpiry", out var exp) && exp is Timestamp ts && ts.ToDateTime() <= now);
            if (!eligible) continue;

            WhatsAppOutboxDispatcher.Result result;
            try
            {
                result = data.ContainsKey("InteractivePayloadJson")
                    ? await interactiveDispatcher.Dispatch(account, eventId, (int)ordinal, cancellationToken)
                    : data.ContainsKey("Text")
                        ? await textDispatcher.Dispatch(account, eventId, (int)ordinal, cancellationToken)
                        : WhatsAppOutboxDispatcher.Result.PendingNotClaimed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("WhatsApp outbox dispatch error: {ExceptionType}", ex.GetType().Name);
                continue;
            }

            if (result is WhatsAppOutboxDispatcher.Result.Accepted or WhatsAppOutboxDispatcher.Result.Failed or WhatsAppOutboxDispatcher.Result.Unknown)
            {
                count++;
                _logger.LogInformation("WhatsApp outbox dispatch outcome: {Result}", result);
            }
        }

        return count;
    }

    private async Task<int> ProcessConversationsAsync(string account, List<Task> readReceiptTasks, CancellationToken cancellationToken)
    {
        var processed = 0;
        DocumentSnapshot? cursor = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            Query query = _db.Collection("whatsapp_inbox_conversations").OrderBy(FieldPath.DocumentId).Limit(PageSize);
            if (cursor != null) query = query.StartAfter(cursor);
            var snapshot = await query.GetSnapshotAsync(cancellationToken);
            if (snapshot.Count == 0) break;

            foreach (var conv in snapshot.Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var c = conv.ToDictionary();
                if (!c.TryGetValue("Account", out var acc) || !Equals(acc, account) ||
                    !c.TryGetValue("Sender", out var s) || s is not string sender || string.IsNullOrWhiteSpace(sender) ||
                    !c.TryGetValue("Sequence", out var seq) || seq is not long sequence || sequence <= 0)
                    continue;

                var head = c.TryGetValue("Head", out var h) && h is long headVal ? headVal : 1L;
                if (head > sequence) continue;

                if (c.TryGetValue("Barrier", out var b) && b is string barrier && !string.IsNullOrWhiteSpace(barrier))
                {
                    var barrierState = await _db.RunTransactionAsync(tx =>
                        WhatsAppOutboxPersistence.TransactionLoadBarrierState(_db, tx, account, barrier, 0));
                    if (barrierState == null || barrierState.Value.State != "Accepted")
                        continue;
                }

                var msgQuery = _db.Collection("whatsapp_inbox_scoped")
                    .WhereEqualTo("Account", account)
                    .WhereEqualTo("Sender", sender)
                    .WhereEqualTo("Sequence", head)
                    .Limit(1);
                var msgSnap = await msgQuery.GetSnapshotAsync(cancellationToken);
                if (msgSnap.Count == 0) continue;

                var msgDoc = msgSnap.Documents[0];
                var m = msgDoc.ToDictionary();
                if (!m.TryGetValue("Id", out var idObj) || idObj is not string eventId || string.IsNullOrWhiteSpace(eventId) ||
                    !m.TryGetValue("State", out var stObj) || stObj is not string state)
                    continue;

                var now = _clock();
                var eligible = state == "Pending" ||
                               (state == "Claimed" && m.TryGetValue("LeaseExpiry", out var exp) && exp is Timestamp ts && ts.ToDateTime() <= now);
                if (!eligible) continue;

                var lease = await WhatsAppWebhookInbox.ClaimScoped(_db, account, sender, eventId, now, now.Add(_leaseDuration));
                if (lease == null) continue;

                var prefetchedPayload = m.TryGetValue("Payload", out var payloadObj) && payloadObj is string p ? p : null;
                try
                {
                    if (await _flowService.ProcessClaimedScopedMessage(account, sender, eventId, lease.Token, lease.Generation, now, prefetchedPayload))
                    {
                        processed++;
                        _logger.LogInformation("WhatsApp durable message processed");
                        readReceiptTasks.Add(TryMarkMessageAsReadAsync(eventId));
                    }
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogError("WhatsApp durable message corrupt: {ExceptionType}", ex.GetType().Name);
                    await WhatsAppWebhookInbox.FailScoped(_db, account, sender, eventId, lease.Token, lease.Generation, _clock(), "Permanent");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError("WhatsApp durable message processing failed: {ExceptionType}", ex.GetType().Name);
                    if (lease.Generation >= _maxProcessingAttempts)
                    {
                        await WhatsAppWebhookInbox.FailScoped(_db, account, sender, eventId, lease.Token, lease.Generation, _clock(), "Exhausted");
                    }
                }
            }

            if (snapshot.Count < PageSize) break;
            cursor = snapshot.Documents[^1];
        }

        return processed;
    }

    private async Task TryMarkMessageAsReadAsync(string messageId)
    {
        // A failed read receipt must not prevent the reply flow.
        try
        {
            await _meta.MarkMessageAsRead(messageId);
        }
        catch (WhatsAppOperationException ex)
        {
            _logger.LogWarning("WhatsApp read receipt failed: {Classification} {StatusCode} {MetaErrorCode} {MetaErrorSubcode}",
                ex.Classification, ex.StatusCode, ex.MetaErrorCode, ex.MetaErrorSubcode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("WhatsApp read receipt failed: {ExceptionType}", ex.GetType().Name);
        }
    }
}
