using Firebase.Models.WhatsApp;
using System.Text.RegularExpressions;

namespace Firebase.Services;

public partial class WhatsAppFlowService
{
    internal async Task<bool> TryCompleteScopedCancellation(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        var service = new TurnoService(_firestore!);
        var cancellationNow = service.CancellationUtcNow();
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync(async tx =>
        {
            var raw = await WhatsAppWebhookInbox.ReadScopedClaimedPayload(_firestore, tx, account, sender, eventId, token, generation, now);
            if (raw == null) return false;
            WhatsAppIncomingMessage? message;
            try
            {
                message = System.Text.Json.JsonSerializer.Deserialize<WhatsAppIncomingMessage>(raw,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (System.Text.Json.JsonException ex) { throw new InvalidOperationException("Corrupt inbox message.", ex); }
            if (message == null || message.From != sender || message.Id != eventId)
                throw new InvalidOperationException("Corrupt inbox message.");
            var input = WhatsAppIncomingMessageText.Extract(message)?.Trim().ToLowerInvariant() ?? "";
            var operation = TurnoService.WhatsAppCancellationOperation.PrepareFromSession(service, sender, incarnation, revision, input, cancellationNow);
            var cancellation = await operation.ReadAsync(tx);
            if (!cancellation.Matched) return false;
            var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                BuildClientMenuPayload(sender, "✅ Tu turno fue cancelado.\n\n¿Qué deseas hacer hoy?"));
            if (completion == null) return false;
            cancellation.Stage(tx);
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
            return true;
        }));
    }

    internal async Task<bool> TryCompleteScopedOfferRejection(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        var offerNow = TurnoOfertaOrquestacion.NormalizeClock(now);
        var service = new TurnoOfertaPersistence(_firestore!);
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync(async tx =>
        {
            var raw = await WhatsAppWebhookInbox.ReadScopedClaimedPayload(_firestore, tx, account, sender, eventId, token, generation, now);
            if (raw == null) return false;
            WhatsAppIncomingMessage? message;
            try
            {
                message = System.Text.Json.JsonSerializer.Deserialize<WhatsAppIncomingMessage>(raw,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (System.Text.Json.JsonException ex) { throw new InvalidOperationException("Corrupt inbox message.", ex); }
            if (message == null || message.From != sender || message.Id != eventId)
                throw new InvalidOperationException("Corrupt inbox message.");
            var input = WhatsAppIncomingMessageText.Extract(message) ?? "";
            const string prefix = "oferta_no_";
            if (!input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var offerId = input[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(offerId) || offerId.Contains('/')) return false;
            var session = await tx.GetSnapshotAsync(_firestore.Collection("whatsapp_sessions").Document(sender));
            if (!session.Exists || !session.TryGetValue<string>("SelectionId", out var selection) || selection != offerId ||
                !session.TryGetValue<string>("IncarnationId", out var currentIncarnation) || currentIncarnation != incarnation ||
                !session.TryGetValue<long>("Revision", out var currentRevision) || currentRevision != revision ||
                !session.TryGetValue<string>("ClienteId", out var owner) || string.IsNullOrWhiteSpace(owner)) return false;
            var offer = await tx.GetSnapshotAsync(_firestore.Collection("turno_ofertas").Document(offerId));
            if (!offer.Exists || !offer.TryGetValue<string>("CascadeId", out var cascade) || string.IsNullOrWhiteSpace(cascade) || cascade.Contains('/')) return false;
            var operation = TurnoOfertaPersistence.WhatsAppRejectOperation.Prepare(service, cascade, offerId, offerNow,
                new(sender, owner, incarnation, revision, offerId));
            var rejection = await operation.ReadAsync(tx);
            var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                BuildClientMenuPayload(sender, "La oferta fue rechazada.\n\n¿Qué deseas hacer hoy?"));
            if (completion == null) return false;
            rejection.Stage(tx);
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
            return true;
        }));
    }

    internal async Task<bool> TryCompleteScopedOfferAcceptance(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        var offerNow = TurnoOfertaOrquestacion.NormalizeClock(now);
        var service = new TurnoOfertaPersistence(_firestore!);
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync(async tx =>
        {
            var raw = await WhatsAppWebhookInbox.ReadScopedClaimedPayload(_firestore, tx, account, sender, eventId, token, generation, now);
            if (raw == null) return false;
            WhatsAppIncomingMessage? message;
            try
            {
                message = System.Text.Json.JsonSerializer.Deserialize<WhatsAppIncomingMessage>(raw,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (System.Text.Json.JsonException ex) { throw new InvalidOperationException("Corrupt inbox message.", ex); }
            if (message == null || message.From != sender || message.Id != eventId)
                throw new InvalidOperationException("Corrupt inbox message.");
            var input = WhatsAppIncomingMessageText.Extract(message) ?? "";
            const string prefix = "oferta_si_";
            if (!input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var offerId = input[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(offerId) || offerId.Contains('/')) return false;
            var session = await tx.GetSnapshotAsync(_firestore.Collection("whatsapp_sessions").Document(sender));
            if (!session.Exists || !session.TryGetValue<string>("SelectionId", out var selection) || selection != offerId ||
                !session.TryGetValue<string>("IncarnationId", out var currentIncarnation) || currentIncarnation != incarnation ||
                !session.TryGetValue<long>("Revision", out var currentRevision) || currentRevision != revision ||
                !session.TryGetValue<string>("ClienteId", out var owner) || string.IsNullOrWhiteSpace(owner)) return false;
            var offer = await tx.GetSnapshotAsync(_firestore.Collection("turno_ofertas").Document(offerId));
            if (!offer.Exists || !offer.TryGetValue<string>("CascadeId", out var cascade) || string.IsNullOrWhiteSpace(cascade) || cascade.Contains('/')) return false;
            var operation = TurnoOfertaPersistence.WhatsAppAcceptOperation.Prepare(service, cascade, offerId, offerNow,
                new(sender, owner, incarnation, revision, offerId));
            var acceptance = await operation.ReadAsync(tx);
            var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                BuildClientMenuPayload(sender, "✅ Tu turno fue adelantado.\n\n¿Qué deseas hacer hoy?"));
            if (completion == null) return false;
            acceptance.Stage(tx);
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
            return true;
        }));
    }

    internal async Task<bool> TryCompleteScopedOfferTextResponse(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        var offerNow = TurnoOfertaOrquestacion.NormalizeClock(now);
        var service = new TurnoOfertaPersistence(_firestore!);
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync(async tx =>
        {
            var message = await ReadClaimedMessageAsync(_firestore, tx, account, sender, eventId, token, generation, now);
            if (message == null) return false;
            var answer = (WhatsAppIncomingMessageText.Extract(message) ?? "").Trim().ToLowerInvariant();
            if (answer is not ("si" or "sí" or "no")) return false;
            var session = await tx.GetSnapshotAsync(_firestore.Collection("whatsapp_sessions").Document(sender));
            if (!session.Exists || !session.TryGetValue<string>("CurrentState", out var state) || state != "TURNO_OFERTA_RESPUESTA" ||
                !session.TryGetValue<string>("SelectionId", out var offerId) || string.IsNullOrWhiteSpace(offerId) || offerId.Contains('/') ||
                !session.TryGetValue<string>("IncarnationId", out var currentIncarnation) || currentIncarnation != incarnation ||
                !session.TryGetValue<long>("Revision", out var currentRevision) || currentRevision != revision ||
                !session.TryGetValue<string>("ClienteId", out var owner) || string.IsNullOrWhiteSpace(owner)) return false;
            var offer = await tx.GetSnapshotAsync(_firestore.Collection("turno_ofertas").Document(offerId));
            if (!offer.Exists || !offer.TryGetValue<string>("CascadeId", out var cascade) || string.IsNullOrWhiteSpace(cascade) || cascade.Contains('/')) return false;
            var capability = new TurnoOfertaPersistence.WhatsAppCapability(sender, owner, incarnation, revision, offerId);
            if (answer == "no")
            {
                var rejection = await TurnoOfertaPersistence.WhatsAppRejectOperation.Prepare(service, cascade, offerId, offerNow, capability).ReadAsync(tx);
                var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                    BuildClientMenuPayload(sender, "La oferta fue rechazada.\n\n¿Qué deseas hacer hoy?"));
                if (completion == null) return false;
                rejection.Stage(tx);
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
                return true;
            }
            var acceptance = await TurnoOfertaPersistence.WhatsAppAcceptOperation.Prepare(service, cascade, offerId, offerNow, capability).ReadAsync(tx);
            var acceptCompletion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                BuildClientMenuPayload(sender, "✅ Tu turno fue adelantado.\n\n¿Qué deseas hacer hoy?"));
            if (acceptCompletion == null) return false;
            acceptance.Stage(tx);
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, acceptCompletion);
            return true;
        }));
    }

    internal async Task<bool> TryCompleteScopedBookingConfirmation(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        if (!BookingSchedulerEnabled()) return false;
        var service = new TurnoService(_firestore!);
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync(async tx =>
        {
            var message = await ReadClaimedMessageAsync(_firestore, tx, account, sender, eventId, token, generation, now);
            if (message == null) return false;
            var answer = (WhatsAppIncomingMessageText.Extract(message) ?? "").Trim().ToLowerInvariant();
            if (answer is not ("si" or "sí")) return false;
            var session = await _sessionService.ReadGuardedSessionMutation(tx, sender, incarnation, revision, null, now);
            if (session == null || session.OriginalState != "TURNO_RESERVA_CONFIRMAR" ||
                string.IsNullOrWhiteSpace(session.OriginalClientId) ||
                string.IsNullOrWhiteSpace(session.Snapshot.SelectionId) ||
                session.Snapshot.BookingTolerance is null or < 0 or > 525600 ||
                string.IsNullOrWhiteSpace(session.Snapshot.BookingRequest)) return false;
            TurnoService.SnapshotRequest? command;
            try { command = System.Text.Json.JsonSerializer.Deserialize<TurnoService.SnapshotRequest>(session.Snapshot.BookingRequest); }
            catch (System.Text.Json.JsonException) { return false; }
            if (command == null || command.ClienteId != session.OriginalClientId) return false;
            var auth = new TurnoService.BookingAuthorization(sender, incarnation, revision, session.Snapshot.SelectionId, session.Snapshot.BookingTolerance.Value);
            var bookingRead = await TurnoService.WhatsAppBookingOperation.Prepare(service, command, auth).ReadAsync(tx);
            var payload = bookingRead.Result.Success
                ? BuildClientMenuPayload(sender, "✅ Tu turno fue reservado.\n\n¿Qué deseas hacer hoy?")
                : BuildTurnosMenuPayload(sender, $"⚠️ No se pudo reservar: {bookingRead.Result.ErrorMessage ?? "No hay disponibilidad para ese horario. No se reservó un turno."}");
            var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now, payload);
            if (completion == null) return false;
            if (bookingRead.Result.Success)
            {
                // WhatsAppBookingOperation already updates the session to MENU_CLIENTE_AUTENTICADO.
                bookingRead.Stage(tx);
            }
            else
            {
                _sessionService.StageGuardedSessionMutation(tx, session, new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Booking = new(null, null, null, null)
                });
            }
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
            return true;
        }));
    }

    internal async Task<bool> TryCompleteScopedBookingAdvance(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        if (!BookingSchedulerEnabled()) return false;
        var identity = Guid.NewGuid().ToString("N");
        var service = new TurnoService(_firestore!);
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync(async tx =>
        {
            var message = await ReadClaimedMessageAsync(_firestore, tx, account, sender, eventId, token, generation, now);
            if (message == null) return false;
            var answer = (WhatsAppIncomingMessageText.Extract(message) ?? "").Trim().ToLowerInvariant();
            if (answer is not ("si" or "sí" or "no")) return false;
            var session = await _sessionService.ReadGuardedSessionMutation(tx, sender, incarnation, revision, null, now);
            if (session == null || session.OriginalState != "TURNO_RESERVA_ADELANTO" ||
                string.IsNullOrWhiteSpace(session.OriginalClientId)) return false;
            if (!TryParseBookingDraft(session.Snapshot.BookingRequest, out var draft) || draft == null ||
                draft.Items.Count == 0 || draft.InicioLocal is not { } local ||
                local.Kind != DateTimeKind.Unspecified || local == default ||
                Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsInvalidTime(local) ||
                Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsAmbiguousTime(local))
                return false;
            var config = await tx.GetSnapshotAsync(_firestore.Collection("configuracion").Document("system_config"));
            if (!config.Exists || !config.ToDictionary().TryGetValue("ToleranciaLlegadaTurnosMinutos", out var raw) ||
                raw is not long tolerance || tolerance < 0 || tolerance > 525600)
                return false;
            var selections = new List<TurnoService.SnapshotSelection>();
            foreach (var item in draft.Items)
            {
                if (item.Kind == "servicio")
                {
                    selections.Add(new(item.Id, null));
                }
                else
                {
                    var package = await tx.GetSnapshotAsync(_firestore.Collection("paquetes_servicios").Document(item.Id));
                    if (!package.Exists) return false;
                    var ids = package.ConvertTo<Firebase.Models.PaqueteServicio>().ServiciosIds;
                    if (ids == null || ids.Count == 0 || ids.Count > 100 || ids.Any(string.IsNullOrWhiteSpace)) return false;
                    selections.AddRange(ids.Select(s => new TurnoService.SnapshotSelection(s, item.Id)));
                }
            }
            var utc = TimeZoneInfo.ConvertTimeToUtc(local, Firebase.Utils.TimeZoneHelper.ArgentinaZone);
            var command = new TurnoService.SnapshotRequest(identity, session.OriginalClientId, draft.VehiculoId, "WhatsApp",
                identity, utc, answer != "no", selections, CuponId: draft.CuponId);
            var bookingRead = await TurnoService.WhatsAppBookingOperation.PrepareDirect(service, command, (int)tolerance).ReadAsync(tx);
            if (bookingRead.Result.Success)
            {
                var cuponTexto = draft.CuponId != null && draft.CuponPorcentaje is { } pct
                    ? $"\n🎟️ Se aplicó tu cupón del {pct:0.##}% de descuento."
                    : "";
                var text = $"✅ Tu turno fue reservado.{cuponTexto}\n\nRecordá que tenés {tolerance} minutos de tolerancia para llegar al turno; después de ese tiempo se te considerará ausente.";
                var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                    BuildTurnosMenuPayload(sender, text));
                if (completion == null) return false;
                bookingRead.Stage(tx);
                _sessionService.StageGuardedSessionMutation(tx, session, new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Booking = new(null, null, null, null)
                });
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
                return true;
            }
            var retryDraft = System.Text.Json.JsonSerializer.Serialize(draft with { InicioLocal = null });
            var failText = $"⚠️ No hay disponibilidad para ese horario: {bookingRead.Result.ErrorMessage ?? "Horario no disponible."}\n\nIngresá otra fecha y hora en formato DD/MM/AAAA HH:MM (o escribí *cancelar* para volver al menú).";
            var failCompletion = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now, failText);
            if (failCompletion == null) return false;
            _sessionService.StageGuardedSessionMutation(tx, session, new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_RESERVA_FECHA",
                Booking = new(null, retryDraft, null, null)
            });
            WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, failCompletion);
            return true;
        }));
    }

    private async Task IniciarOfertasTurno(string phone, WhatsAppSession session)
    {
        if (_firestore == null || string.IsNullOrWhiteSpace(session.ClienteId) || string.IsNullOrEmpty(session.IncarnationId))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ No se pueden consultar ofertas. Reinicia la conversación.");
            return;
        }
        var offers = await new TurnoOfertaPersistence(_firestore).PendingForOwner(session.ClienteId, DateTime.UtcNow);
        if (offers.Count == 0)
        {
            await _whatsAppService.SendTextMessage(phone, "📭 No tienes ofertas de adelanto pendientes.");
            await FinalizarConMenuTurnos(phone, session);
            return;
        }
        if (offers.Count > 10)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Tienes demasiadas ofertas para mostrar. Contacta al lavadero.");
            await FinalizarConMenuTurnos(phone, session);
            return;
        }
        var choices = offers.ToDictionary(_ => Guid.NewGuid().ToString("N"), x => x.Id);
        if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_OFERTA_SELECCIONAR", null, null, null, choices))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            return;
        }
        var rows = choices.Zip(offers, (choice, offer) => (choice.Key, Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(offer.Offer.ProposedUtc), "Oferta de adelanto")).ToList();
        await _whatsAppService.SendListMessage(phone, "Selecciona una oferta de adelanto.", "Ver ofertas", "Tus ofertas", rows);
    }

    private async Task HandleSeleccionOferta(string phone, WhatsAppSession session, string input)
    {
        if (_firestore == null || string.IsNullOrWhiteSpace(session.ClienteId) || session.BookingChoices == null ||
            !session.BookingChoices.TryGetValue(input, out var selected))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }
        var offers = await new TurnoOfertaPersistence(_firestore).PendingForOwner(session.ClienteId, DateTime.UtcNow);
        if (!offers.Any(x => x.Id == selected))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La oferta ya no está disponible. Intenta nuevamente.");
            return;
        }
        if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_OFERTA_RESPUESTA", selected, null, null, null))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            return;
        }
        await _whatsAppService.SendTextMessage(phone, "¿Aceptas adelantar tu turno? Responde SI o NO.");
    }

    private async Task HandleRespuestaOferta(string phone, WhatsAppSession session, string input)
    {
        var answer = input.Trim().ToLowerInvariant();
        if (answer is not ("si" or "sí" or "no"))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Responde SI o NO.");
            return;
        }
        if (_firestore == null || string.IsNullOrWhiteSpace(session.ClienteId) || string.IsNullOrWhiteSpace(session.IncarnationId) ||
            string.IsNullOrWhiteSpace(session.SelectionId) || session.SelectionId.Contains('/'))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La oferta o sesión ya no está disponible. Intenta nuevamente.");
            return;
        }
        var offer = await _firestore.Collection("turno_ofertas").Document(session.SelectionId).GetSnapshotAsync();
        if (!offer.Exists || !offer.TryGetValue<string>("CascadeId", out var cascade) || string.IsNullOrWhiteSpace(cascade) || cascade.Contains('/'))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La oferta o sesión ya no está disponible. Intenta nuevamente.");
            return;
        }
        var capability = new TurnoOfertaPersistence.WhatsAppCapability(phone, session.ClienteId, session.IncarnationId, session.Revision, session.SelectionId);
        try
        {
            var persistence = new TurnoOfertaPersistence(_firestore);
            var now = TurnoOfertaOrquestacion.NormalizeClock(DateTime.UtcNow);
            if (answer == "no") await persistence.RejectWhatsApp(cascade, session.SelectionId, now, capability);
            else await persistence.AcceptWhatsApp(cascade, session.SelectionId, now, capability);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La oferta o sesión ya no está disponible. Intenta nuevamente.");
            return;
        }
        await _whatsAppService.SendTextMessage(phone, answer == "no" ? "La oferta fue rechazada." : "✅ Tu turno fue adelantado.");
        await FinalizarConMenuTurnos(phone, session);
    }

    internal async Task HandleRespuestaOfertaBoton(string phone, WhatsAppSession session, string messageBody)
    {
        var isAccept = messageBody.StartsWith("oferta_si_", StringComparison.OrdinalIgnoreCase);
        var prefix = isAccept ? "oferta_si_" : "oferta_no_";
        var offerId = messageBody[prefix.Length..].Trim();

        if (string.IsNullOrWhiteSpace(offerId) || offerId.Contains('/'))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Oferta no válida.");
            return;
        }

        if (string.IsNullOrWhiteSpace(session.ClienteId))
        {
            var cliente = await BuscarClientePorTelefono(phone);
            if (cliente != null)
            {
                await _sessionService.AssociateClienteToSession(phone, cliente.Id);
                session = await _sessionService.GetOrCreateSession(phone);
            }
            else
            {
                await _whatsAppService.SendTextMessage(phone, "⚠️ No se encontró una cuenta de cliente asociada a este número.");
                return;
            }
        }

        if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_OFERTA_RESPUESTA", offerId, null, null, null))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            return;
        }
        else
        {
            session = await _sessionService.GetOrCreateSession(phone);
        }

        await HandleRespuestaOferta(phone, session, isAccept ? "si" : "no");
    }

    private sealed record BookingDraftItem(string Kind, string Id, string Name, List<string> ServiceIds, List<string> ServiceTypes);
    private sealed record BookingDraft(string VehiculoId, string TipoVehiculo, List<BookingDraftItem> Items, DateTime? InicioLocal = null, string? CuponId = null, double? CuponPorcentaje = null);

    private static bool TryParseBookingDraft(string? raw, out BookingDraft? draft)
    {
        draft = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            draft = System.Text.Json.JsonSerializer.Deserialize<BookingDraft>(raw);
            return draft != null &&
                   !string.IsNullOrWhiteSpace(draft.VehiculoId) && !draft.VehiculoId.Contains('/') &&
                   !string.IsNullOrWhiteSpace(draft.TipoVehiculo) &&
                   (draft.CuponId == null || (!string.IsNullOrWhiteSpace(draft.CuponId) && !draft.CuponId.Contains('/'))) &&
                   draft.Items != null &&
                   draft.Items.All(i => i != null && !string.IsNullOrWhiteSpace(i.Id) && !i.Id.Contains('/') &&
                                        (i.Kind == "servicio" || i.Kind == "paquete") && i.ServiceIds != null && i.ServiceTypes != null);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string TruncarTituloWhatsApp(string text)
    {
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= 24 ? clean : clean[..23] + "…";
    }

    private async Task HandleReservaFecha(string phone, WhatsAppSession session, string input)
    {
        var rawInput = input.Trim().ToLowerInvariant();
        if (rawInput == "cancelar")
        {
            if (await _sessionService.TryBookingTransition(phone, session, "MENU_CLIENTE_AUTENTICADO", null, null, null, null))
            {
                await _whatsAppService.SendTextMessage(phone, "No se reservó un turno.");
                await FinalizarConMenuTurnos(phone, session);
            }
            else
            {
                await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            }
            return;
        }
        if (!DateTime.TryParseExact(input, "dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var local) ||
            Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsInvalidTime(local) ||
            Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsAmbiguousTime(local))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Indica una fecha y hora válida en formato DD/MM/AAAA HH:MM, horario de Buenos Aires (o escribe *cancelar*).");
            return;
        }
        var maxDias = await ObtenerDiasMaximosAnticipacionTurnoAsync();
        var maxFecha = DateOnly.FromDateTime(Firebase.Utils.TimeZoneHelper.ConvertirUtcAZonaApp(DateTime.UtcNow)).AddDays(maxDias);
        if (DateOnly.FromDateTime(local) > maxFecha)
        {
            await _whatsAppService.SendTextMessage(phone,
                $"⚠️ No se pueden reservar turnos con más de {maxDias} días de anticipación (fecha máxima: {maxFecha:dd/MM/yyyy}). Indica otra fecha y hora en formato DD/MM/AAAA HH:MM (o escribe *cancelar*).");
            return;
        }
        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft!.Items.Count == 0)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }
        var draftWithDate = draft with { InicioLocal = local };
        if (_firestore != null && !string.IsNullOrWhiteSpace(session.ClienteId) && draftWithDate.CuponId == null)
        {
            try
            {
                var cupones = await new TurnoCuponConsultaService(_firestore).Consultar(session.ClienteId);
                if (cupones != null && cupones.Count > 0)
                {
                    var ordenados = cupones.OrderByDescending(c => c.Percentage).ThenBy(c => c.ExpiresUtc).Take(8).ToList();
                    var choices = new Dictionary<string, string>();
                    var draftJson = System.Text.Json.JsonSerializer.Serialize(draftWithDate);
                    if (ordenados.Count == 1)
                    {
                        var c = ordenados[0];
                        var vence = TimeZoneInfo.ConvertTimeFromUtc(c.ExpiresUtc, Firebase.Utils.TimeZoneHelper.ArgentinaZone).ToString("dd/MM/yyyy");
                        choices["cupon_si"] = System.Text.Json.JsonSerializer.Serialize(new { c.Id, c.Percentage });
                        choices["cupon_no"] = "none";
                        choices["cupon_cancelar"] = "cancel";
                        if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_CUPON", null, draftJson, null, choices))
                        {
                            await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
                            return;
                        }
                        await _whatsAppService.SendButtonMessage(phone,
                            $"🎟️ Detectamos que tenés un cupón de descuento del *{c.Percentage:0.##}%* (vence el {vence}).\n\n¿Querés aplicarlo a este turno?",
                            new List<(string id, string title)>
                            {
                                ("cupon_si", "✅ Sí, aplicar"),
                                ("cupon_no", "❌ No"),
                                ("cupon_cancelar", "🚫 Cancelar")
                            });
                        return;
                    }

                    var rows = new List<(string id, string title, string description)>();
                    foreach (var c in ordenados)
                    {
                        var vence = TimeZoneInfo.ConvertTimeFromUtc(c.ExpiresUtc, Firebase.Utils.TimeZoneHelper.ArgentinaZone).ToString("dd/MM/yyyy");
                        var token = Guid.NewGuid().ToString("N");
                        choices[token] = System.Text.Json.JsonSerializer.Serialize(new { c.Id, c.Percentage });
                        rows.Add((token, $"Cupón {c.Percentage:0.##}%", $"Vence el {vence}"));
                    }
                    choices["cupon_no"] = "none";
                    rows.Add(("cupon_no", "Sin cupón", "Continuar sin aplicar descuento"));
                    choices["cupon_cancelar"] = "cancel";
                    rows.Add(("cupon_cancelar", "🚫 Cancelar", "Cancelar reserva"));

                    if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_CUPON", null, draftJson, null, choices))
                    {
                        await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
                        return;
                    }
                    await _whatsAppService.SendListMessage(phone,
                        "🎟️ Detectamos cupones de descuento disponibles. ¿Querés aplicar alguno a este turno?",
                        "Ver cupones",
                        "Tus cupones",
                        rows);
                    return;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                // Si el cliente tiene más cupones que el límite de consulta o falla la lectura, continúa sin bloquear la reserva.
            }
        }

        await PedirAdelantoReserva(phone, session, draftWithDate);
    }

    private async Task PedirAdelantoReserva(string phone, WhatsAppSession session, BookingDraft draft)
    {
        var next = System.Text.Json.JsonSerializer.Serialize(draft);
        if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_ADELANTO", null, next, null, null))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            return;
        }
        await _whatsAppService.SendButtonMessage(phone,
            "¿Aceptas que te ofrezcamos adelantar el turno si se libera uno antes?\n\nAl responder, verificaremos la disponibilidad y guardaremos tu turno.",
            new List<(string id, string title)>
            {
                ("si", "✅ Sí"),
                ("no", "❌ No"),
                ("cancelar", "🚫 Cancelar")
            });
    }

    private async Task HandleReservaCupon(string phone, WhatsAppSession session, string input)
    {
        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft == null)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }

        var normalized = input.Trim().ToLowerInvariant();
        if (normalized is "cupon_cancelar" or "cancelar")
        {
            if (await _sessionService.TryBookingTransition(phone, session, "MENU_CLIENTE_AUTENTICADO", null, null, null, null))
            {
                await _whatsAppService.SendTextMessage(phone, "No se reservó un turno.");
                await FinalizarConMenuTurnos(phone, session);
            }
            else
            {
                await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            }
            return;
        }

        if (normalized is "cupon_no" or "no")
        {
            await PedirAdelantoReserva(phone, session, draft with { CuponId = null, CuponPorcentaje = null });
            return;
        }

        var choiceKey = normalized is "si" or "sí" && session.BookingChoices?.ContainsKey("cupon_si") == true
            ? "cupon_si"
            : input;

        if (session.BookingChoices == null || !session.BookingChoices.TryGetValue(choiceKey, out var selected))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selecciona una de las opciones disponibles.");
            return;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(selected);
            var id = doc.RootElement.GetProperty("Id").GetString();
            var pct = doc.RootElement.GetProperty("Percentage").GetDouble();
            if (string.IsNullOrWhiteSpace(id) || id.Contains('/'))
                throw new InvalidOperationException();
            await PedirAdelantoReserva(phone, session, draft with { CuponId = id, CuponPorcentaje = pct });
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
        }
    }

    private async Task HandleReservaAdelanto(string phone, WhatsAppSession session, string input)
    {
        var answer = input.Trim().ToLowerInvariant();
        if (answer == "cancelar")
        {
            if (await _sessionService.TryBookingTransition(phone, session, "MENU_CLIENTE_AUTENTICADO", null, null, null, null))
            {
                await _whatsAppService.SendTextMessage(phone, "No se reservó un turno.");
                await FinalizarConMenuTurnos(phone, session);
            }
            else
            {
                await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            }
            return;
        }
        if (answer != "si" && answer != "sí" && answer != "no")
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selecciona Sí, No o Cancelar.");
            return;
        }
        if (_firestore == null)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La reserva por WhatsApp no está disponible. No se reservó un turno.");
            await FinalizarConMenuTurnos(phone, session);
            return;
        }
        var config = await _firestore.Collection("configuracion").Document("system_config").GetSnapshotAsync();
        if (!config.Exists || !config.ToDictionary().TryGetValue("ToleranciaLlegadaTurnosMinutos", out var raw) || raw is not long tolerance || tolerance < 0 || tolerance > 525600)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La reserva por WhatsApp no está disponible: no se pudo consultar la tolerancia. No se reservó un turno.");
            await FinalizarConMenuTurnos(phone, session);
            return;
        }
        try
        {
            if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft!.Items.Count == 0 || draft.InicioLocal is not { } local ||
                local.Kind != DateTimeKind.Unspecified || local == default ||
                Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsInvalidTime(local) || Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsAmbiguousTime(local))
                throw new InvalidOperationException();

            var next = System.Text.Json.JsonSerializer.Serialize(new { draft.VehiculoId, draft.Items, InicioLocal = local, AceptaAdelanto = answer != "no" });
            if (BookingSchedulerEnabled() && BookingAdapter != null)
            {
                var selections = new List<TurnoService.SnapshotSelection>();
                foreach (var item in draft.Items)
                {
                    if (item.Kind == "servicio")
                    {
                        selections.Add(new(item.Id, null));
                    }
                    else
                    {
                        var package = await _firestore.Collection("paquetes_servicios").Document(item.Id).GetSnapshotAsync();
                        if (!package.Exists) throw new InvalidOperationException();
                        var ids = package.ConvertTo<Firebase.Models.PaqueteServicio>().ServiciosIds;
                        if (ids == null || ids.Count == 0 || ids.Count > 100 || ids.Any(string.IsNullOrWhiteSpace)) throw new InvalidOperationException();
                        selections.AddRange(ids.Select(service => new TurnoService.SnapshotSelection(service, item.Id)));
                    }
                }
                var identity = Guid.NewGuid().ToString("N");
                var utc = TimeZoneInfo.ConvertTimeToUtc(local, Firebase.Utils.TimeZoneHelper.ArgentinaZone);
                var command = new TurnoService.SnapshotRequest(identity, session.ClienteId!, draft.VehiculoId, "WhatsApp", identity, utc, answer != "no", selections, CuponId: draft.CuponId);
                var serialized = System.Text.Json.JsonSerializer.Serialize(command);
                if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_CONFIRMAR", identity, serialized, (int)tolerance, null))
                {
                    await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
                    return;
                }

                var updatedSession = new WhatsAppSession
                {
                    Id = session.Id,
                    ClienteId = session.ClienteId,
                    CurrentState = "TURNO_RESERVA_CONFIRMAR",
                    Revision = session.Revision + 1,
                    SelectionId = identity,
                    IncarnationId = session.IncarnationId,
                    BookingRequest = serialized,
                    BookingTolerance = (int)tolerance,
                    BookingChoices = null,
                    TemporaryData = session.TemporaryData,
                    LastInteraction = session.LastInteraction,
                    CreatedAt = session.CreatedAt
                };
                var request = new TurnoWhatsAppBookingRequest(command.Id, command.ClaveIdempotencia, command.VehiculoId, local,
                    command.AceptaAdelanto, command.Servicios.Select(s => new TurnoWhatsAppBookingSelection(s.ServicioId, s.PaqueteId)).ToArray(),
                    CuponId: draft.CuponId);
                var booked = await BookingAdapter.ReservarConDetalle(updatedSession, request);
                if (booked.Success)
                {
                    var cuponTexto = draft.CuponId != null && draft.CuponPorcentaje is { } pct
                        ? $"\n🎟️ Se aplicó tu cupón del {pct:0.##}% de descuento."
                        : "";
                    await _whatsAppService.SendTextMessage(phone,
                        $"✅ Tu turno fue reservado.{cuponTexto}\n\nRecordá que tenés {tolerance} minutos de tolerancia para llegar al turno; después de ese tiempo se te considerará ausente.");
                    await FinalizarConMenuTurnos(phone, updatedSession);
                }
                else
                {
                    var retryDraft = System.Text.Json.JsonSerializer.Serialize(draft with { InicioLocal = null });
                    await _sessionService.TryBookingTransition(phone, updatedSession, "TURNO_RESERVA_FECHA", null, retryDraft, null, null);
                    await _whatsAppService.SendTextMessage(phone,
                        $"⚠️ No hay disponibilidad para ese horario: {booked.ErrorMessage ?? "Horario no disponible."}\n\nIngresá otra fecha y hora en formato DD/MM/AAAA HH:MM (o escribí *cancelar* para volver al menú).");
                }
                return;
            }
            if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_BORRADOR", null, next, (int)tolerance, null))
            {
                await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
                return;
            }
            await _whatsAppService.SendTextMessage(phone, $"La tolerancia de llegada configurada es de {tolerance} minutos. La liberación automática por ausencia no está habilitada. La reserva por WhatsApp no está disponible; no se verificó la disponibilidad y no se reservó un turno. Contacta al lavadero.");
            await FinalizarConMenuTurnos(phone, session);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            await FinalizarConMenuTurnos(phone, session);
        }
    }

    private async Task HandleReservaConfirmar(string phone, WhatsAppSession session, string input)
    {
        var answer = input.Trim().ToLowerInvariant();
        if (answer == "no" || answer == "cancelar")
        {
            if (await _sessionService.TryBookingTransition(phone, session, "MENU_CLIENTE_AUTENTICADO", null, null, null, null))
            {
                await _whatsAppService.SendTextMessage(phone, "No se reservó un turno.");
                await FinalizarConMenuTurnos(phone, session);
            }
            else await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            return;
        }
        if (answer != "si" && answer != "sí")
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selecciona Sí, No o Cancelar.");
            return;
        }
        if (!BookingSchedulerEnabled() || BookingAdapter == null)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La liberación automática por ausencia no está habilitada. No se reservó un turno.");
            await FinalizarConMenuTurnos(phone, session);
            return;
        }
        try
        {
            var command = System.Text.Json.JsonSerializer.Deserialize<TurnoService.SnapshotRequest>(session.BookingRequest ?? "") ?? throw new InvalidOperationException();
            var local = TimeZoneInfo.ConvertTimeFromUtc(command.InicioUtc, Firebase.Utils.TimeZoneHelper.ArgentinaZone);
            var request = new TurnoWhatsAppBookingRequest(command.Id, command.ClaveIdempotencia, command.VehiculoId, local,
                command.AceptaAdelanto, command.Servicios.Select(s => new TurnoWhatsAppBookingSelection(s.ServicioId, s.PaqueteId)).ToArray(),
                CuponId: command.CuponId);
            var booked = await BookingAdapter.ReservarConDetalle(session, request);
            await _whatsAppService.SendTextMessage(phone, booked.Success
                ? "✅ Tu turno fue reservado."
                : $"⚠️ No se pudo reservar: {booked.ErrorMessage ?? "No hay disponibilidad para ese horario. No se reservó un turno."}");
            await FinalizarConMenuTurnos(phone, session);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or ArgumentException or NullReferenceException)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ No se pudo confirmar el turno. Reinicia la conversación.");
            await FinalizarConMenuTurnos(phone, session);
        }
    }

    private async Task HandleReservaModalidad(string phone, WhatsAppSession session, string input)
    {
        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft == null)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }
        var opcion = input.Trim().ToLowerInvariant();
        if (opcion == "mod_servicio" || opcion.Contains("servicio"))
        {
            await MostrarPaginaCatalogo(phone, session, draft, "servicio", 0);
        }
        else if (opcion == "mod_paquete" || opcion.Contains("paquete"))
        {
            await MostrarPaginaCatalogo(phone, session, draft, "paquete", 0);
        }
        else if ((opcion == "mod_continuar" || opcion.Contains("continuar")) && draft.Items.Count > 0)
        {
            var next = System.Text.Json.JsonSerializer.Serialize(draft);
            if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_FECHA", null, next, null, null))
            {
                await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
                return;
            }
            await _whatsAppService.SendTextMessage(phone, "Indica la fecha y hora deseadas en horario de Buenos Aires (DD/MM/AAAA HH:MM). La disponibilidad se verificará al reservar.");
        }
        else if (opcion == "mod_cancelar" || opcion == "cancelar")
        {
            if (await _sessionService.TryBookingTransition(phone, session, "MENU_CLIENTE_AUTENTICADO", null, null, null, null))
            {
                await _whatsAppService.SendTextMessage(phone, "No se reservó un turno.");
                await FinalizarConMenuTurnos(phone, session);
            }
            else
            {
                await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            }
        }
        else
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selecciona una de las opciones disponibles.");
        }
    }

    private async Task MostrarModalidadReserva(string phone, WhatsAppSession session, BookingDraft draft)
    {
        var serialized = System.Text.Json.JsonSerializer.Serialize(draft);
        if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_MODALIDAD", null, serialized, null, null))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            return;
        }

        var buttons = new List<(string id, string title)>
        {
            ("mod_servicio", "🧴 Servicio"),
            ("mod_paquete", "📦 Paquete"),
            draft.Items.Count > 0 ? ("mod_continuar", "✅ Continuar") : ("mod_cancelar", "❌ Cancelar")
        };

        var body = draft.Items.Count == 0
            ? "¿Qué deseas seleccionar para tu turno?"
            : "📋 *Seleccionado hasta ahora:*\n" +
              string.Join("\n", draft.Items.Select(i => $"• {i.Name} ({(i.Kind == "paquete" ? "Paquete" : "Servicio")})")) +
              "\n\n¿Deseas agregar otro servicio o paquete, o continuar?";

        await _whatsAppService.SendButtonMessage(phone, body, buttons);
    }

    private async Task HandleReservaServicio(string phone, WhatsAppSession session, string input)
    {
        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft == null)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }

        var normalized = input.Trim().ToLowerInvariant();
        if (normalized is "volver" or "atras" or "atrás")
        {
            await MostrarModalidadReserva(phone, session, draft);
            return;
        }
        if (normalized is "mod_servicio" or "mod_paquete" or "mod_continuar" or "mod_cancelar" or "cancelar")
        {
            await HandleReservaModalidad(phone, session, normalized);
            return;
        }

        if (session.BookingChoices == null || !session.BookingChoices.TryGetValue(input, out var selected))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }
        if (input.StartsWith("back_", StringComparison.Ordinal))
        {
            await MostrarModalidadReserva(phone, session, draft);
            return;
        }
        if (input.StartsWith("page_", StringComparison.Ordinal))
        {
            try
            {
                using var navigation = System.Text.Json.JsonDocument.Parse(selected);
                await MostrarPaginaCatalogo(phone, session, draft,
                    navigation.RootElement.GetProperty("Kind").GetString()!,
                    navigation.RootElement.GetProperty("Offset").GetInt32());
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
            {
                await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            }
            return;
        }

        if (_firestore == null || _turnoSelector is not TurnoSelectorService selector)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Catálogo no disponible.");
            return;
        }

        string? kind, id;
        try
        {
            using var choice = System.Text.Json.JsonDocument.Parse(selected);
            kind = choice.RootElement.GetProperty("Kind").GetString();
            id = choice.RootElement.GetProperty("Id").GetString();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }
        if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || (kind != "servicio" && kind != "paquete"))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }

        var usedIds = draft.Items.SelectMany(i => i.ServiceIds).ToHashSet(StringComparer.Ordinal);
        var usedTypes = draft.Items.SelectMany(i => i.ServiceTypes).Where(t => !string.IsNullOrWhiteSpace(t)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        BookingDraftItem? added = null;
        if (kind == "servicio")
        {
            var doc = await _firestore.Collection("servicios").Document(id).GetSnapshotAsync();
            if (doc.Exists)
            {
                var service = doc.ConvertTo<Firebase.Models.Servicio>();
                if (service.Estado == "Activo" &&
                    string.Equals(service.TipoVehiculo, draft.TipoVehiculo, StringComparison.OrdinalIgnoreCase) &&
                    service.TiempoEstimado > 0 && service.Precio >= 0 &&
                    !usedIds.Contains(doc.Id) &&
                    (string.IsNullOrWhiteSpace(service.Tipo) || !usedTypes.Contains(service.Tipo)))
                {
                    var types = string.IsNullOrWhiteSpace(service.Tipo) ? new List<string>() : new List<string> { service.Tipo };
                    added = new BookingDraftItem("servicio", doc.Id, service.Nombre, [doc.Id], types);
                }
            }
        }
        else
        {
            var doc = await _firestore.Collection("paquetes_servicios").Document(id).GetSnapshotAsync();
            if (doc.Exists)
            {
                var package = doc.ConvertTo<Firebase.Models.PaqueteServicio>();
                var incluidos = package.Estado == "Activo" &&
                    string.Equals(package.TipoVehiculo, draft.TipoVehiculo, StringComparison.OrdinalIgnoreCase)
                    ? await selector.ServiciosValidosPaquete(package, draft.TipoVehiculo)
                    : null;
                if (incluidos != null && incluidos.Count > 0 &&
                    !incluidos.Any(s => usedIds.Contains(s.Id) || (!string.IsNullOrWhiteSpace(s.Tipo) && usedTypes.Contains(s.Tipo))))
                {
                    added = new BookingDraftItem("paquete", doc.Id, package.Nombre,
                        incluidos.Select(s => s.Id).ToList(),
                        incluidos.Select(s => s.Tipo).Where(t => !string.IsNullOrWhiteSpace(t)).ToList());
                }
            }
        }

        if (added == null)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Esa opción ya no es compatible con tu selección actual (solo se permite un servicio por tipo).");
            await MostrarModalidadReserva(phone, session, draft);
            return;
        }

        var updatedDraft = draft with { Items = [.. draft.Items, added] };
        await MostrarModalidadReserva(phone, session, updatedDraft);
    }

    private async Task HandleReservaVehiculo(string phone, WhatsAppSession session, string input)
    {
        if (_firestore == null || _turnoSelector == null || string.IsNullOrWhiteSpace(session.ClienteId) ||
            session.BookingChoices == null || !session.BookingChoices.TryGetValue(input, out var vehicleId) ||
            string.IsNullOrWhiteSpace(vehicleId) || vehicleId.Contains('/'))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }
        if (input.StartsWith("page_", StringComparison.Ordinal))
        {
            await MostrarPaginaVehiculos(phone, session, vehicleId);
            return;
        }
        var vehicle = await _firestore.Collection("vehiculos").Document(vehicleId).GetSnapshotAsync();
        if (!vehicle.Exists || !vehicle.TryGetValue<string>("Estado", out var state) || state != "Activo" ||
            !((vehicle.TryGetValue<string>("ClienteId", out var owner) && owner == session.ClienteId) ||
              (vehicle.TryGetValue<List<string>>("ClientesIds", out var owners) && owners.Contains(session.ClienteId))) ||
            !vehicle.TryGetValue<string>("TipoVehiculo", out var type) || string.IsNullOrWhiteSpace(type))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ El vehículo ya no está disponible. Reinicia la conversación.");
            return;
        }
        await MostrarModalidadReserva(phone, session, new BookingDraft(vehicleId, type, []));
    }

    private async Task MostrarPaginaCatalogo(string phone, WhatsAppSession session, BookingDraft draft, string kind, int offset)
    {
        if (_firestore == null || _turnoSelector is not TurnoSelectorService selector ||
            (kind != "servicio" && kind != "paquete") || offset < 0)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación.");
            return;
        }

        var usedIds = draft.Items.SelectMany(i => i.ServiceIds).ToHashSet(StringComparer.Ordinal);
        var usedTypes = draft.Items.SelectMany(i => i.ServiceTypes).Where(t => !string.IsNullOrWhiteSpace(t)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var validItems = new List<(string Id, string Name, string Description)>();
        var collectionName = kind == "servicio" ? "servicios" : "paquetes_servicios";
        var snapshot = await _firestore.Collection(collectionName)
            .WhereEqualTo("Estado", "Activo")
            .WhereEqualTo("TipoVehiculo", draft.TipoVehiculo)
            .GetSnapshotAsync();

        foreach (var doc in snapshot.Documents)
        {
            if (kind == "servicio")
            {
                var service = doc.ConvertTo<Firebase.Models.Servicio>();
                if (service.Estado != "Activo" ||
                    !string.Equals(service.TipoVehiculo, draft.TipoVehiculo, StringComparison.OrdinalIgnoreCase) ||
                    service.TiempoEstimado <= 0 || service.Precio < 0 ||
                    usedIds.Contains(doc.Id) ||
                    (!string.IsNullOrWhiteSpace(service.Tipo) && usedTypes.Contains(service.Tipo)) ||
                    string.IsNullOrWhiteSpace(service.Nombre)) continue;
                var desc = string.IsNullOrWhiteSpace(service.Tipo)
                    ? $"${service.Precio:N0} • {service.TiempoEstimado} min"
                    : $"{service.Tipo} • ${service.Precio:N0} • {service.TiempoEstimado} min";
                validItems.Add((doc.Id, service.Nombre, desc));
            }
            else
            {
                var package = doc.ConvertTo<Firebase.Models.PaqueteServicio>();
                if (package.Estado != "Activo" ||
                    !string.Equals(package.TipoVehiculo, draft.TipoVehiculo, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(package.Nombre)) continue;
                var incluidos = await selector.ServiciosValidosPaquete(package, draft.TipoVehiculo);
                if (incluidos == null || incluidos.Count == 0 ||
                    incluidos.Any(s => usedIds.Contains(s.Id) || (!string.IsNullOrWhiteSpace(s.Tipo) && usedTypes.Contains(s.Tipo)))) continue;
                validItems.Add((doc.Id, package.Nombre, $"Paquete • {incluidos.Count} servicios"));
            }
        }

        validItems.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        if (validItems.Count == 0)
        {
            var emptyMsg = draft.Items.Count == 0
                ? $"⚠️ No hay {(kind == "paquete" ? "paquetes" : "servicios")} disponibles para este vehículo."
                : $"⚠️ No quedan {(kind == "paquete" ? "paquetes" : "servicios")} compatibles con los tipos ya seleccionados.";
            await _whatsAppService.SendTextMessage(phone, emptyMsg);
            await MostrarModalidadReserva(phone, session, draft);
            return;
        }

        const int pageSize = 8;
        var page = validItems.Skip(offset).Take(pageSize).ToList();
        if (page.Count == 0 && offset > 0)
        {
            page = validItems.Take(pageSize).ToList();
            offset = 0;
        }

        var choices = new Dictionary<string, string>();
        var rows = new List<(string id, string title, string description)>();
        foreach (var item in page)
        {
            var title = TruncarTituloWhatsApp(item.Name);
            if (string.IsNullOrWhiteSpace(title)) continue;
            var token = Guid.NewGuid().ToString("N");
            choices.Add(token, System.Text.Json.JsonSerializer.Serialize(new { Kind = kind, item.Id }));
            rows.Add((token, title, item.Description));
        }

        if (offset + pageSize < validItems.Count)
        {
            var token = "page_" + Guid.NewGuid().ToString("N");
            choices.Add(token, System.Text.Json.JsonSerializer.Serialize(new { Kind = kind, Offset = offset + pageSize }));
            rows.Add((token, "Siguiente", "Más opciones"));
        }

        var backToken = "back_" + Guid.NewGuid().ToString("N");
        choices.Add(backToken, System.Text.Json.JsonSerializer.Serialize(new { Action = "back" }));
        rows.Add((backToken, "⬅️ Volver", "Volver al paso anterior"));

        var draftJson = System.Text.Json.JsonSerializer.Serialize(draft);
        if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_SERVICIO", null, draftJson, null, choices))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            return;
        }

        var prompt = kind == "paquete" ? "Selecciona un paquete de servicios:" : "Selecciona un servicio:";
        await _whatsAppService.SendListMessage(phone, prompt, "Ver opciones", kind == "paquete" ? "Paquetes" : "Servicios", rows);
    }

    private async Task IniciarReservaTurno(string phone, WhatsAppSession session)
    {
        if (_firestore == null || string.IsNullOrWhiteSpace(session.ClienteId) ||
            session.ClienteId.Contains('/') || string.IsNullOrEmpty(session.IncarnationId))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ No se puede iniciar la reserva. Reinicia la conversación.");
            return;
        }

        await MostrarPaginaVehiculos(phone, session, null);
    }

    private async Task MostrarPaginaVehiculos(string phone, WhatsAppSession session, string? cursor)
    {
        var vehicles = _firestore!.Collection("vehiculos");
        var primary = vehicles.WhereEqualTo("ClienteId", session.ClienteId).OrderBy(Google.Cloud.Firestore.FieldPath.DocumentId);
        var associated = vehicles.WhereArrayContains("ClientesIds", session.ClienteId).OrderBy(Google.Cloud.Firestore.FieldPath.DocumentId);
        if (cursor != null)
        {
            var reference = vehicles.Document(cursor);
            primary = primary.StartAfter(reference);
            associated = associated.StartAfter(reference);
        }
        var p = await primary.Limit(10).GetSnapshotAsync();
        var a = await associated.Limit(10).GetSnapshotAsync();
        var merged = p.Documents.Concat(a.Documents).GroupBy(d => d.Id).Select(g => g.First())
            .OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
        var page = merged.Take(9).ToList();
        var choices = new Dictionary<string, string>();
        var rows = new List<(string id, string title, string description)>();
        foreach (var doc in page)
        {
            if (!doc.TryGetValue<string>("Estado", out var state) || state != "Activo" ||
                !doc.TryGetValue<string>("Patente", out var plate) || !Regex.IsMatch(plate, @"^[a-zA-Z0-9 -]{1,24}$")) continue;
            var token = Guid.NewGuid().ToString("N");
            choices.Add(token, doc.Id);
            rows.Add((token, plate, "Vehículo"));
        }
        if (merged.Count > 9)
        {
            var token = "page_" + Guid.NewGuid().ToString("N");
            choices.Add(token, page[^1].Id);
            rows.Add((token, "Siguiente", "Más vehículos"));
        }
        if (rows.Count == 0)
        {
            await _whatsAppService.SendTextMessage(phone, "📭 No tienes más vehículos activos disponibles para reservar.");
            await FinalizarConMenuTurnos(phone, session);
            return;
        }
        if (!await _sessionService.TryBookingTransition(phone, session, "TURNO_RESERVA_VEHICULO", null, null, null, choices))
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente.");
            return;
        }
        await _whatsAppService.SendListMessage(phone, "Selecciona tu vehículo para reservar.", "Ver vehículos", "Tus vehículos", rows);
    }

    private async Task<int> ObtenerDiasMaximosAnticipacionTurnoAsync()
    {
        if (_firestore == null) return 30;
        try
        {
            var snapshot = await _firestore.Collection("configuracion").Document("system_config").GetSnapshotAsync();
            if (!snapshot.Exists) return 30;
            return snapshot.ConvertTo<Firebase.Models.Configuracion>().ObtenerDiasMaximosAnticipacionTurnoEfectivos();
        }
        catch
        {
            return 30;
        }
    }
}
