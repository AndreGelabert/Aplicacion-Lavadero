using System.Text.Json;
using System.Text.RegularExpressions;
using Firebase.Models;
using Firebase.Models.WhatsApp;
using Google.Cloud.Firestore;

namespace Firebase.Services;

public partial class WhatsAppFlowService
{
    private sealed record OutboxReply(string? Text, WhatsAppOutboxPersistence.PreparedInteractivePayload? Interactive)
    {
        internal static OutboxReply FromText(string text) => new(Truncate(text, 4096), null);
        internal static OutboxReply FromInteractive(WhatsAppOutboxPersistence.PreparedInteractivePayload interactive) => new(null, interactive);
    }

    private sealed record DurableStepPlan(
        WhatsAppSessionService.SessionMutationSpec? SessionMutation,
        OutboxReply? Reply,
        bool CompleteWithoutOutbox = false);

    private static async Task<WhatsAppIncomingMessage?> ReadClaimedMessageAsync(
        FirestoreDb db, Transaction tx, string account, string sender, string eventId, string token, long generation, DateTime now)
    {
        var raw = await WhatsAppWebhookInbox.ReadScopedClaimedPayload(db, tx, account, sender, eventId, token, generation, now);
        if (raw == null) return null;
        return DeserializeAndValidateIncoming(raw, sender, eventId);
    }

    private static WhatsAppIncomingMessage DeserializeAndValidateIncoming(string raw, string sender, string eventId)
    {
        WhatsAppIncomingMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<WhatsAppIncomingMessage>(raw,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Corrupt inbox message.", ex);
        }
        if (message == null || message.From != sender || message.Id != eventId)
            throw new InvalidOperationException("Corrupt inbox message.");
        return message;
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= max ? value : value[..max];
    }

    private static WhatsAppOutboxPersistence.PreparedInteractivePayload BuildButtonsPayload(
        string phone, string bodyText, IReadOnlyList<(string id, string title)> buttons)
    {
        return WhatsAppOutboxPersistence.PreparedInteractivePayload.Buttons(new WhatsAppInteractiveMessage
        {
            To = PhoneNumberHelper.PrepareForMetaAPI(phone),
            Interactive = new WhatsAppInteractive
            {
                Type = "button",
                Body = new WhatsAppInteractiveBody { Text = Truncate(bodyText, 1024) },
                Action = new WhatsAppInteractiveAction
                {
                    Buttons = buttons.Take(3).Select(b => new WhatsAppButton
                    {
                        Type = "reply",
                        Reply = new WhatsAppReply { Id = b.id, Title = Truncate(b.title, 20) }
                    }).ToList()
                }
            }
        });
    }

    private static WhatsAppOutboxPersistence.PreparedInteractivePayload BuildListPayload(
        string phone, string bodyText, string buttonText, string sectionTitle,
        IReadOnlyList<(string id, string title, string description)> options)
    {
        return WhatsAppOutboxPersistence.PreparedInteractivePayload.List(new WhatsAppInteractiveMessage
        {
            To = PhoneNumberHelper.PrepareForMetaAPI(phone),
            Interactive = new WhatsAppInteractive
            {
                Type = "list",
                Body = new WhatsAppInteractiveBody { Text = Truncate(bodyText, 1024) },
                Action = new WhatsAppInteractiveAction
                {
                    Button = Truncate(buttonText, 20),
                    Sections = new List<WhatsAppSection>
                    {
                        new()
                        {
                            Title = Truncate(sectionTitle, 24),
                            Rows = options.Take(10).Select(o => new WhatsAppRow
                            {
                                Id = o.id,
                                Title = Truncate(o.title, 24),
                                Description = string.IsNullOrWhiteSpace(o.description) ? "" : Truncate(o.description, 72)
                            }).ToList()
                        }
                    }
                }
            }
        });
    }

    private static OutboxReply BuildCancelablePromptReply(string phone, string text) =>
        OutboxReply.FromInteractive(BuildButtonsPayload(phone, text, [("cancelar_operacion", "❌ Cancelar")]));

    private static WhatsAppOutboxPersistence.PreparedInteractivePayload BuildClientMenuPayload(string phone, string bodyText)
    {
        var options = new List<(string id, string title, string description)>
        {
            ("turnos", "📅 Gestionar turnos", "Reservar, consultar o cancelar turnos"),
            ("vehiculos", "🚗 Gestionar vehículos", "Agregar o modificar vehículos"),
            ("datos", "👤 Mis datos", "Ver o editar mi información"),
            ("sobre_nosotros", "ℹ️ Sobre nosotros", "Información del lavadero"),
            ("ayuda", "❓ Ayuda", "Comandos y contacto")
        };
        return BuildListPayload(phone, bodyText, "📋 Ver menú", "Opciones disponibles", options);
    }

    private static WhatsAppOutboxPersistence.PreparedInteractivePayload BuildVehicleMenuPayload(string phone, string bodyText)
    {
        var options = new List<(string id, string title, string description)>
        {
            ("agregar_vehiculo", "➕ Agregar nuevo", "Registrar un vehículo nuevo"),
            ("asociar_vehiculo", "🔗 Asociar existente", "Vincular vehículo con clave"),
            ("modificar_vehiculo", "✏️ Editar vehículo", "Modificar o eliminar"),
            ("menu_principal", "⬅️ Menú principal", "Volver al inicio")
        };
        return BuildListPayload(phone, bodyText, "📋 Ver opciones", "Gestión de vehículos", options);
    }

    private static WhatsAppOutboxPersistence.PreparedInteractivePayload BuildTurnosMenuPayload(string phone, string? leadText = null)
    {
        var menu = CrearMenuTurnos();
        var body = string.IsNullOrWhiteSpace(leadText) ? menu.body : $"{leadText}\n\n{menu.body}";
        return BuildListPayload(phone, body, menu.button, menu.section, menu.options);
    }

    internal async Task<bool> ProcessClaimedScopedMessage(string account, string sender, string eventId,
        string token, long generation, DateTime now, string? prefetchedPayload = null)
    {
        if (_firestore == null) throw new InvalidOperationException("FirestoreDb is required for durable dispatch.");

        // Use prefetched payload for routing when available; mutating transactions still re-read & verify the fenced claim.
        string? rawPayload = !string.IsNullOrWhiteSpace(prefetchedPayload)
            ? prefetchedPayload
            : await _firestore.RunTransactionAsync(tx =>
                WhatsAppWebhookInbox.ReadScopedClaimedPayload(_firestore, tx, account, sender, eventId, token, generation, now));
        if (rawPayload == null) return false;

        var message = DeserializeAndValidateIncoming(rawPayload, sender, eventId);
        var messageBody = WhatsAppIncomingMessageText.Extract(message);
        if (string.IsNullOrEmpty(messageBody))
        {
            return await TurnoService.RetryAborted(() => _firestore.RunTransactionAsync(async tx =>
            {
                var completion = await WhatsAppWebhookInbox.ReadScopedCompletion(_firestore, tx, account, sender, eventId, token, generation, now);
                if (completion == null) return false;
                WhatsAppWebhookInbox.StageScopedCompletion(tx, completion);
                return true;
            }));
        }

        var newIncarnationId = Guid.NewGuid().ToString("N");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var sessionDoc = await _firestore.Collection("whatsapp_sessions").Document(sender).GetSnapshotAsync();
            var session = sessionDoc.Exists ? sessionDoc.ConvertTo<WhatsAppSession>() : null;
            var incarnation = session?.IncarnationId;
            var revision = session?.Revision ?? 0;

            // 1. Direct offer button fast-path
            if (messageBody.StartsWith("oferta_si_", StringComparison.OrdinalIgnoreCase) ||
                messageBody.StartsWith("oferta_no_", StringComparison.OrdinalIgnoreCase))
            {
                var isAccept = messageBody.StartsWith("oferta_si_", StringComparison.OrdinalIgnoreCase);
                var offerId = messageBody[(isAccept ? "oferta_si_" : "oferta_no_").Length..].Trim();
                if (session != null && !string.IsNullOrEmpty(incarnation) &&
                    session.CurrentState == "TURNO_OFERTA_RESPUESTA" && session.SelectionId == offerId)
                {
                    var handled = isAccept
                        ? await TryCompleteScopedOfferAcceptance(account, sender, eventId, token, generation, now, incarnation, revision)
                        : await TryCompleteScopedOfferRejection(account, sender, eventId, token, generation, now, incarnation, revision);
                    if (handled) return true;
                }

                var directResult = await TryHandleDirectOfferButtonDurable(account, sender, eventId, token, generation, now, newIncarnationId, session, isAccept, offerId);
                if (directResult.HasValue) return directResult.Value;
                continue;
            }

            // 2. Atomic business-mutating consumers
            if (session != null && !string.IsNullOrEmpty(incarnation) &&
                !IsCancelCommand(messageBody) && !IsMenuCommand(messageBody))
            {
                var upper = messageBody.Trim().ToUpperInvariant();
                var isYes = upper is "SI" or "SÍ" or "S";
                var lower = messageBody.Trim().ToLowerInvariant();
                bool? consumerResult = null;

                if (session.CurrentState == WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO &&
                    lower is "turnos" or "gestionar_turnos" or "gestionar turnos")
                {
                    consumerResult = await TryCompleteScopedTurnosMenu(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == WhatsAppFlowStates.VEHICULO_CONFIRMACION && isYes)
                {
                    consumerResult = session.TemporaryData.GetValueOrDefault("RegistroInicial", "") == "true"
                        ? await TryCompleteScopedRegistration(account, sender, eventId, token, generation, now, incarnation, revision)
                        : await TryCompleteScopedExistingClientVehicleCreation(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION && isYes)
                {
                    consumerResult = session.TemporaryData.GetValueOrDefault("RegistroInicial", "") == "true"
                        ? await TryCompleteScopedAssociatedRegistration(account, sender, eventId, token, generation, now, incarnation, revision)
                        : await TryCompleteScopedExistingClientVehicleLink(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == WhatsAppFlowStates.CONFIRMAR_ELIMINAR_VEHICULO && isYes)
                {
                    consumerResult = await TryCompleteScopedVehicleUnlink(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == WhatsAppFlowStates.CONFIRMAR_REGENERAR_CLAVE && isYes)
                {
                    consumerResult = await TryCompleteScopedKeyRotation(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState is WhatsAppFlowStates.MODIFICAR_VEHICULO_COLOR or WhatsAppFlowStates.MODIFICAR_VEHICULO_MODELO &&
                         !string.IsNullOrWhiteSpace(messageBody))
                {
                    consumerResult = await TryCompleteScopedVehicleUpdate(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == WhatsAppFlowStates.CONFIRMAR_EDICION && isYes)
                {
                    consumerResult = await TryCompleteScopedClientEdit(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == WhatsAppFlowStates.EDITAR_PREFERENCIAS &&
                         TryParseNotificationPreference(messageBody, out _, out _))
                {
                    consumerResult = await TryCompleteScopedClientPreferencesEdit(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == "TURNO_CONFIRMAR" &&
                         !string.IsNullOrEmpty(session.SelectionId) &&
                         messageBody == "confirmar_" + session.SelectionId)
                {
                    consumerResult = await TryCompleteScopedCancellation(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == "TURNO_OFERTA_RESPUESTA" &&
                         lower is "si" or "sí" or "no")
                {
                    consumerResult = await TryCompleteScopedOfferTextResponse(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == "TURNO_RESERVA_CONFIRMAR" &&
                         lower is "si" or "sí" && BookingSchedulerEnabled())
                {
                    consumerResult = await TryCompleteScopedBookingConfirmation(account, sender, eventId, token, generation, now, incarnation, revision);
                }
                else if (session.CurrentState == "TURNO_RESERVA_ADELANTO" &&
                         lower is "si" or "sí" or "no" && BookingSchedulerEnabled())
                {
                    consumerResult = await TryCompleteScopedBookingAdvance(account, sender, eventId, token, generation, now, incarnation, revision);
                }

                if (consumerResult == true) return true;
                if (consumerResult == false)
                {
                    var latestSessionDoc = await _firestore.Collection("whatsapp_sessions").Document(sender).GetSnapshotAsync();
                    var latestRevision = latestSessionDoc.Exists && latestSessionDoc.TryGetValue<long>("Revision", out var r) ? r : -1L;
                    if (latestRevision != revision) continue; // Retry once with fresh session

                    var stillClaimed = await _firestore.RunTransactionAsync(tx =>
                        WhatsAppWebhookInbox.ReadScopedClaimedPayload(_firestore, tx, account, sender, eventId, token, generation, now));
                    if (stillClaimed == null) return false;
                }
            }

            // 3. General conversational / rejection / reset / initial contact plan
            var plan = await BuildConversationalPlanAsync(sender, session, messageBody);
            var committed = await CommitDurableStepPlanAsync(
                account, sender, eventId, token, generation, now, incarnation, revision, newIncarnationId, plan);
            if (committed.HasValue) return committed.Value;
        }

        return false;
    }

    private async Task<bool?> TryHandleDirectOfferButtonDurable(
        string account, string sender, string eventId, string token, long generation, DateTime now,
        string newIncarnationId, WhatsAppSession? session, bool isAccept, string offerId)
    {
        if (string.IsNullOrWhiteSpace(offerId) || offerId.Contains('/'))
        {
            return await CommitDurableStepPlanAsync(account, sender, eventId, token, generation, now,
                session?.IncarnationId, session?.Revision ?? 0, newIncarnationId,
                new DurableStepPlan(null, OutboxReply.FromText("⚠️ Oferta no válida.")));
        }

        string? resolvedClientId = session?.ClienteId;
        if (string.IsNullOrWhiteSpace(resolvedClientId))
        {
            var cliente = _clienteService != null ? await BuscarClientePorTelefono(sender) : null;
            if (cliente == null)
            {
                return await CommitDurableStepPlanAsync(account, sender, eventId, token, generation, now,
                    session?.IncarnationId, session?.Revision ?? 0, newIncarnationId,
                    new DurableStepPlan(null, OutboxReply.FromText("⚠️ No se encontró una cuenta de cliente asociada a este número.")));
            }
            resolvedClientId = cliente.Id;
        }

        var offerNow = TurnoOfertaOrquestacion.NormalizeClock(now);
        var offerService = new TurnoOfertaPersistence(_firestore!);
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync<bool?>(async tx =>
        {
            var claimed = await ReadClaimedMessageAsync(_firestore, tx, account, sender, eventId, token, generation, now);
            if (claimed == null) return false;

            var guarded = await _sessionService.ReadGuardedSessionMutation(
                tx, sender, session?.IncarnationId, session?.Revision ?? 0, newIncarnationId, now);
            if (guarded == null) return null; // Session drifted concurrently -> retry

            var offerSnap = await tx.GetSnapshotAsync(_firestore.Collection("turno_ofertas").Document(offerId));
            if (!offerSnap.Exists || !offerSnap.TryGetValue<string>("CascadeId", out var cascade) ||
                string.IsNullOrWhiteSpace(cascade) || cascade.Contains('/'))
            {
                var errCompletion = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(
                    _firestore, tx, account, sender, eventId, token, generation, now,
                    "⚠️ La oferta o sesión ya no está disponible. Intenta nuevamente.");
                if (errCompletion == null) return false;
                _sessionService.StageGuardedSessionMutation(tx, guarded, new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = "TURNO_OFERTA_RESPUESTA",
                    NewClientId = guarded.OriginalClientId == null ? resolvedClientId : null,
                    Booking = new(offerId, null, null, null)
                });
                WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, errCompletion);
                return true;
            }

            // Stage session + business + outbox atomically when session already matches; otherwise transition first.
            var targetRevision = guarded.Snapshot.Revision;
            var targetIncarnation = guarded.Snapshot.IncarnationId!;
            if (guarded.OriginalClientId == resolvedClientId &&
                guarded.OriginalState == "TURNO_OFERTA_RESPUESTA" &&
                guarded.Snapshot.SelectionId == offerId)
            {
                var capability = new TurnoOfertaPersistence.WhatsAppCapability(sender, resolvedClientId, targetIncarnation, targetRevision, offerId);
                try
                {
                    if (isAccept)
                    {
                        var acceptance = await TurnoOfertaPersistence.WhatsAppAcceptOperation.Prepare(offerService, cascade, offerId, offerNow, capability).ReadAsync(tx);
                        var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                            BuildClientMenuPayload(sender, "✅ Tu turno fue adelantado.\n\n¿Qué deseas hacer hoy?"));
                        if (completion == null) return false;
                        acceptance.Stage(tx);
                        WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
                    }
                    else
                    {
                        var rejection = await TurnoOfertaPersistence.WhatsAppRejectOperation.Prepare(offerService, cascade, offerId, offerNow, capability).ReadAsync(tx);
                        var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                            BuildClientMenuPayload(sender, "La oferta fue rechazada.\n\n¿Qué deseas hacer hoy?"));
                        if (completion == null) return false;
                        rejection.Stage(tx);
                        WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
                    }
                    return true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    var errCompletion = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(
                        _firestore, tx, account, sender, eventId, token, generation, now,
                        "⚠️ La oferta o sesión ya no está disponible. Intenta nuevamente.");
                    if (errCompletion == null) return false;
                    WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, errCompletion);
                    return true;
                }
            }

            // Prepare session in Tx1 (inbox stays Claimed), then loop will execute Accept/Reject + Complete in Tx2.
            _sessionService.StageGuardedSessionMutation(tx, guarded, new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_OFERTA_RESPUESTA",
                NewClientId = guarded.OriginalClientId == null ? resolvedClientId : null,
                Booking = new(offerId, null, null, null)
            });
            return null;
        }));
    }

    private async Task<bool?> CommitDurableStepPlanAsync(
        string account, string sender, string eventId, string token, long generation, DateTime now,
        string? expectedIncarnation, long expectedRevision, string newIncarnationId, DurableStepPlan plan)
    {
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync<bool?>(async tx =>
        {
            var claimed = await ReadClaimedMessageAsync(_firestore, tx, account, sender, eventId, token, generation, now);
            if (claimed == null) return false;

            WhatsAppSessionService.GuardedSessionMutation? session = null;
            if (plan.SessionMutation != null)
            {
                session = await _sessionService.ReadGuardedSessionMutation(
                    tx, sender, expectedIncarnation, expectedRevision, newIncarnationId, now);
                if (session == null) return null; // Concurrent session change -> retry
            }

            if (plan.CompleteWithoutOutbox || plan.Reply == null)
            {
                var completion = await WhatsAppWebhookInbox.ReadScopedCompletion(_firestore, tx, account, sender, eventId, token, generation, now);
                if (completion == null) return false;
                if (session != null && plan.SessionMutation != null)
                    _sessionService.StageGuardedSessionMutation(tx, session, plan.SessionMutation);
                WhatsAppWebhookInbox.StageScopedCompletion(tx, completion);
                return true;
            }

            if (plan.Reply.Interactive != null)
            {
                var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(
                    _firestore, tx, account, sender, eventId, token, generation, now, plan.Reply.Interactive);
                if (completion == null) return false;
                if (session != null && plan.SessionMutation != null)
                    _sessionService.StageGuardedSessionMutation(tx, session, plan.SessionMutation);
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
                return true;
            }
            else
            {
                var completion = await WhatsAppWebhookInbox.ReadScopedResponseCompletion(
                    _firestore, tx, account, sender, eventId, token, generation, now, plan.Reply.Text!);
                if (completion == null) return false;
                if (session != null && plan.SessionMutation != null)
                    _sessionService.StageGuardedSessionMutation(tx, session, plan.SessionMutation);
                WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, completion);
                return true;
            }
        }));
    }

    private async Task<DurableStepPlan> BuildConversationalPlanAsync(string phone, WhatsAppSession? session, string messageBody)
    {
        var trimmed = messageBody.Trim();
        var upper = trimmed.ToUpperInvariant();
        var lower = trimmed.ToLowerInvariant();

        if (session == null || session.CurrentState == WhatsAppFlowStates.INICIO || IsMenuCommand(trimmed))
        {
            return await BuildInitialContactPlanAsync(phone);
        }

        if (IsCancelCommand(trimmed) &&
            session.CurrentState is not (WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO or WhatsAppFlowStates.MENU_TURNOS or WhatsAppFlowStates.MENU_VEHICULOS))
        {
            return await BuildCancelActiveOperationPlanAsync(phone, session);
        }

        switch (session.CurrentState)
        {
            // ========== REGISTRO DE CLIENTE ==========
            case WhatsAppFlowStates.REGISTRO_TIPO_DOCUMENTO:
                return await BuildRegistroTipoDocumentoPlanAsync(phone, trimmed);
            case WhatsAppFlowStates.REGISTRO_NUM_DOCUMENTO:
                return await BuildRegistroNumDocumentoPlanAsync(phone, session, trimmed);
            case WhatsAppFlowStates.REGISTRO_NOMBRE:
                return BuildRegistroNombrePlan(phone, trimmed);
            case WhatsAppFlowStates.REGISTRO_APELLIDO:
                return BuildRegistroApellidoPlan(phone, trimmed);
            case WhatsAppFlowStates.REGISTRO_EMAIL:
                return BuildRegistroEmailPlan(phone, trimmed);
            case WhatsAppFlowStates.REGISTRO_PREFERENCIAS:
                return BuildRegistroPreferenciasPlan(phone, session, trimmed);
            case WhatsAppFlowStates.REGISTRO_CONFIRMACION:
                return BuildRegistroConfirmacionPlan(phone, session, upper);
            case WhatsAppFlowStates.REGISTRO_VEHICULO_OPCION:
                return await BuildRegistroVehiculoOpcionPlanAsync(phone, session, lower);

            // ========== MENÚS Y CONSULTAS ==========
            case WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO:
                return await BuildMenuClienteAutenticadoPlanAsync(phone, session, lower);
            case WhatsAppFlowStates.MENU_TURNOS:
                return await BuildMenuTurnosPlanAsync(phone, session, lower);
            case WhatsAppFlowStates.MENU_VEHICULOS:
                return await BuildMenuVehiculosPlanAsync(phone, session, lower);
            case WhatsAppFlowStates.MOSTRAR_DATOS:
                return await BuildMostrarDatosPlanAsync(phone, session, lower);

            // ========== EDICIÓN DE DATOS DEL CLIENTE ==========
            case WhatsAppFlowStates.EDITAR_DATOS_MENU:
                return await BuildMenuEdicionDatosPlanAsync(phone, session, lower);
            case WhatsAppFlowStates.EDITAR_PREFERENCIAS:
                return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Opción no válida. Elige solo email, solo WhatsApp o ambos."));
            case WhatsAppFlowStates.EDITAR_NOMBRE:
                return await BuildEditarTextoPlanAsync(phone, session, trimmed, "Nombre", "nuevo_nombre", "nombre_anterior",
                    "❌ El nombre debe tener al menos 3 letras (solo letras y acentos, sin emojis ni símbolos raros). Intenta nuevamente:");
            case WhatsAppFlowStates.EDITAR_APELLIDO:
                return await BuildEditarTextoPlanAsync(phone, session, trimmed, "Apellido", "nuevo_apellido", "apellido_anterior",
                    "❌ El apellido debe tener al menos 3 letras (solo letras y acentos, sin emojis ni símbolos raros). Intenta nuevamente:");
            case WhatsAppFlowStates.EDITAR_EMAIL:
                return await BuildEditarEmailPlanAsync(phone, session, trimmed);
            case WhatsAppFlowStates.CONFIRMAR_EDICION:
                return await BuildConfirmarEdicionFallbackPlanAsync(phone, session, upper);

            // ========== GESTIÓN DE VEHÍCULOS ==========
            case WhatsAppFlowStates.SELECCIONAR_VEHICULO_MODIFICAR:
                return await BuildSeleccionVehiculoModificarPlanAsync(phone, session, trimmed);
            case WhatsAppFlowStates.MODIFICAR_VEHICULO_MENU:
                return await BuildMenuModificarVehiculoPlanAsync(phone, session, lower);
            case WhatsAppFlowStates.MODIFICAR_VEHICULO_MODELO:
                return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                    "❌ El modelo debe tener al menos 2 caracteres alfanuméricos, sin emojis ni símbolos raros (ej: Corolla, 208, C-HR).\n\nIntenta nuevamente:"));
            case WhatsAppFlowStates.MODIFICAR_VEHICULO_COLOR:
                return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                    "❌ El color debe tener al menos 3 letras, sin emojis, números ni caracteres especiales (ej: Rojo, Gris Plata).\n\nIntenta nuevamente:"));
            case WhatsAppFlowStates.CONFIRMAR_ELIMINAR_VEHICULO:
                return await BuildConfirmarEliminarVehiculoFallbackPlanAsync(phone, session, upper);
            case WhatsAppFlowStates.CONFIRMAR_REGENERAR_CLAVE:
                return await BuildConfirmarRegenerarClaveFallbackPlanAsync(phone, session, upper);
            case WhatsAppFlowStates.MOSTRAR_CLAVE_VEHICULO:
                return await BuildMostrarClaveVehiculoPlanAsync(phone, session, lower);

            // ========== ALTA Y ASOCIACIÓN DE VEHÍCULOS ==========
            case WhatsAppFlowStates.VEHICULO_TIPO:
                return await BuildVehiculoTipoPlanAsync(phone, trimmed);
            case WhatsAppFlowStates.VEHICULO_PATENTE:
                return await BuildVehiculoPatentePlanAsync(phone, session, upper);
            case WhatsAppFlowStates.VEHICULO_MARCA:
                return await BuildVehiculoMarcaPlanAsync(phone, session, trimmed, false);
            case WhatsAppFlowStates.VEHICULO_MODELO:
                return await BuildVehiculoModeloPlanAsync(phone, session, trimmed, false);
            case WhatsAppFlowStates.VEHICULO_MARCA_MANUAL:
            case WhatsAppFlowStates.VEHICULO_MODELO_MANUAL:
                return await BuildVehiculoManualConfirmationPlanAsync(phone, session, trimmed);
            case WhatsAppFlowStates.VEHICULO_COLOR:
                return BuildVehiculoColorPlan(phone, session, trimmed);
            case WhatsAppFlowStates.VEHICULO_CONFIRMACION:
                return await BuildVehiculoConfirmacionFallbackPlanAsync(phone, session, upper);
            case WhatsAppFlowStates.ASOCIAR_VEHICULO_PATENTE:
                return await BuildAsociarVehiculoPatentePlanAsync(phone, session, upper);
            case WhatsAppFlowStates.ASOCIAR_VEHICULO_CLAVE:
                return await BuildAsociarVehiculoClavePlanAsync(phone, session, upper);
            case WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION:
                return await BuildAsociarVehiculoConfirmacionFallbackPlanAsync(phone, session, upper);

            // ========== TURNOS (CANCELACIÓN, OFERTAS, RESERVAS) ==========
            case "TURNO_SELECCIONAR":
                return await BuildSeleccionCancelacionPlanAsync(phone, session, messageBody);
            case "TURNO_CONFIRMAR":
                return BuildConfirmacionCancelacionFallbackPlan(phone, session, messageBody);
            case "TURNO_OFERTA_SELECCIONAR":
                return await BuildSeleccionOfertaPlanAsync(session, messageBody);
            case "TURNO_OFERTA_RESPUESTA":
                return new DurableStepPlan(null, OutboxReply.FromText("⚠️ La oferta o sesión ya no está disponible. Intenta nuevamente."));
            case "TURNO_RESERVA_VEHICULO":
                return await BuildReservaVehiculoPlanAsync(phone, session, messageBody);
            case "TURNO_RESERVA_MODALIDAD":
                return await BuildReservaModalidadPlanAsync(phone, session, messageBody);
            case "TURNO_RESERVA_SERVICIO":
                return await BuildReservaServicioPlanAsync(phone, session, messageBody);
            case "TURNO_RESERVA_FECHA":
                return await BuildReservaFechaPlanAsync(phone, session, messageBody);
            case "TURNO_RESERVA_CUPON":
                return await BuildReservaCuponPlanAsync(phone, session, messageBody);
            case "TURNO_RESERVA_ADELANTO":
                return await BuildReservaAdelantoFallbackPlanAsync(phone, session, messageBody);
            case "TURNO_RESERVA_CONFIRMAR":
                return await BuildReservaConfirmarFallbackPlanAsync(phone, session, messageBody);

            default:
                return await BuildInitialContactPlanAsync(phone);
        }
    }

    private async Task<DurableStepPlan> BuildCancelActiveOperationPlanAsync(string phone, WhatsAppSession session)
    {
        var state = session.CurrentState ?? "";
        if (state.StartsWith("REGISTRO_", StringComparison.Ordinal))
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { DeleteSession = true },
                OutboxReply.FromText("❌ Registro cancelado.\n\nCuando quieras registrarte nuevamente, envía cualquier mensaje."));
        }

        if (EsRegistroInicial(session) &&
            (state.StartsWith("VEHICULO_", StringComparison.Ordinal) || state.StartsWith("ASOCIAR_VEHICULO_", StringComparison.Ordinal)))
        {
            var nombre = session.TemporaryData.GetValueOrDefault("Nombre", "");
            var options = new List<(string, string, string)>
            {
                ("crear_vehiculo", "🚗 Registrar nuevo vehículo", "Registra un vehículo propio"),
                ("asociar_vehiculo", "🔗 Asociar vehículo existente", "Vincula un vehículo compartido"),
                ("cancelar_operacion", "❌ Cancelar registro", "Salir sin completar el registro")
            };
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.REGISTRO_VEHICULO_OPCION,
                    RemoveTempKeys = VehicleCreationTempKeys.Concat(VehicleAssociationTempKeys).ToArray()
                },
                OutboxReply.FromInteractive(BuildListPayload(phone,
                    $"❌ Operación cancelada.\n\n{nombre}, ¿qué deseas hacer?",
                    "📋 Ver opciones", "Opciones de vehículo", options)));
        }

        if (state.StartsWith("EDITAR_", StringComparison.Ordinal) ||
            state is WhatsAppFlowStates.CONFIRMAR_EDICION or WhatsAppFlowStates.MOSTRAR_DATOS)
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO,
                    RemoveTempKeys = ClientEditTempKeys
                },
                OutboxReply.FromInteractive(BuildClientMenuPayload(phone, "❌ Operación cancelada.\n\n¿Qué deseas hacer hoy?")));
        }

        if (state.StartsWith("VEHICULO_", StringComparison.Ordinal) ||
            state.StartsWith("ASOCIAR_VEHICULO_", StringComparison.Ordinal) ||
            state.StartsWith("MODIFICAR_VEHICULO_", StringComparison.Ordinal) ||
            state is WhatsAppFlowStates.SELECCIONAR_VEHICULO_MODIFICAR or WhatsAppFlowStates.CONFIRMAR_ELIMINAR_VEHICULO or
                WhatsAppFlowStates.CONFIRMAR_REGENERAR_CLAVE or WhatsAppFlowStates.MOSTRAR_CLAVE_VEHICULO)
        {
            var menuPlan = await BuildMostrarMenuVehiculosPlanAsync(phone, session, "❌ Operación cancelada.");
            var removeKeys = VehicleCreationTempKeys
                .Concat(VehicleAssociationTempKeys)
                .Concat(["vehiculo_modificar_id", "total_vehiculos"])
                .ToArray();
            return menuPlan with
            {
                SessionMutation = new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = menuPlan.SessionMutation?.NewState ?? WhatsAppFlowStates.MENU_VEHICULOS,
                    RemoveTempKeys = removeKeys
                }
            };
        }

        if (state.StartsWith("TURNO_", StringComparison.Ordinal))
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Booking = new(null, null, null, null),
                    Cancellation = new(null, null, null, null)
                },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "❌ Operación cancelada.")));
        }

        return await BuildInitialContactPlanAsync(phone);
    }

    private async Task<DurableStepPlan> BuildInitialContactPlanAsync(string phone)
    {
        var clienteExistente = _clienteService != null ? await BuscarClientePorTelefono(phone) : null;
        var nombreLavadero = _lavaderoInfoService != null ? await _lavaderoInfoService.ObtenerNombreLavadero() : "Lavadero AutoClean";

        if (clienteExistente != null)
        {
            var body = $"¡Hola {clienteExistente.Nombre}! 👋\n\nBienvenido de vuelta a {nombreLavadero} 🚗✨\n\n¿Qué deseas hacer hoy?";
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewClientId = clienteExistente.Id,
                    NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO
                },
                OutboxReply.FromInteractive(BuildClientMenuPayload(phone, body)));
        }

        var tiposDocumento = _tipoDocumentoService != null
            ? await _tipoDocumentoService.ObtenerTiposDocumentoCompletos(incluirInactivos: false)
            : new List<TipoDocumento>();
        if (tiposDocumento == null || !tiposDocumento.Any())
        {
            return new DurableStepPlan(null, OutboxReply.FromText(
                "⚠️ Lo siento, hubo un problema al cargar los tipos de documento. Por favor, contacta al lavadero directamente."));
        }

        var welcome = $"¡Hola! 👋 Bienvenido a {nombreLavadero} 🚗✨\n\n" +
                      "Para brindarte un mejor servicio, necesito registrarte.\n\n" +
                      "📄 Primero, ¿qué tipo de documento tienes?";
        var payload = BuildListPayload(phone, welcome, "Ver opciones", "Tipos de documento",
            tiposDocumento.Take(10).Select(t => (
                t.Nombre,
                t.Nombre,
                !string.IsNullOrWhiteSpace(t.Formato) ? $"Formato: {t.Formato}" : "Documento de identidad")).ToList());

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.REGISTRO_TIPO_DOCUMENTO },
            OutboxReply.FromInteractive(payload));
    }

    private async Task<DurableStepPlan> BuildRegistroTipoDocumentoPlanAsync(string phone, string tipoDocumento)
    {
        var tipos = await _tipoDocumentoService.ObtenerTiposDocumentoCompletos(incluirInactivos: false);
        var matched = tipos.FirstOrDefault(t =>
            t.Nombre.Equals(tipoDocumento, StringComparison.OrdinalIgnoreCase) ||
            Firebase.Utils.NombreCatalogoNormalizer.SonEquivalentes(t.Nombre, tipoDocumento));
        if (matched == null)
        {
            var payload = BuildListPayload(phone,
                "❌ Tipo de documento no válido. Por favor, selecciona uno de la lista:",
                "Ver opciones", "Tipos de documento",
                tipos.Take(10).Select(t => (
                    t.Nombre,
                    t.Nombre,
                    !string.IsNullOrWhiteSpace(t.Formato) ? $"Formato: {t.Formato}" : "Documento de identidad")).ToList());
            return new DurableStepPlan(null, OutboxReply.FromInteractive(payload));
        }

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.REGISTRO_NUM_DOCUMENTO,
                SetTempData = new Dictionary<string, string>
                {
                    ["TipoDocumento"] = matched.Nombre,
                    ["TipoDocumentoFormato"] = matched.Formato ?? ""
                }
            },
            BuildCancelablePromptReply(phone,
                $"✅ Tipo de documento: *{matched.Nombre}*\n\n📝 Ingresa tu número de documento ({FormatearDescripcionFormatoDocumento(matched.Formato)}):"));
    }

    private async Task<DurableStepPlan> BuildRegistroNumDocumentoPlanAsync(string phone, WhatsAppSession session, string numeroDocumento)
    {
        var tipoDoc = session.TemporaryData.GetValueOrDefault("TipoDocumento", "");
        var formato = session.TemporaryData.GetValueOrDefault("TipoDocumentoFormato", "");
        if (string.IsNullOrWhiteSpace(formato) && _tipoDocumentoService != null && !string.IsNullOrWhiteSpace(tipoDoc))
            formato = (await _tipoDocumentoService.ObtenerTipoDocumentoPorNombre(tipoDoc))?.Formato ?? "";
        var normalized = formato.Contains('l') ? numeroDocumento.ToUpperInvariant() : numeroDocumento;

        if (!EsDocumentoValido(normalized, formato))
        {
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                $"❌ El número de documento no coincide con el formato de *{tipoDoc}*.\n\nDebe respetar: {FormatearDescripcionFormatoDocumento(formato)}\n\nIntenta nuevamente:"));
        }

        var existing = await _clienteService.ObtenerClientePorDocumento(tipoDoc, normalized);
        if (existing != null)
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { DeleteSession = true },
                OutboxReply.FromText("⚠️ Ya existe un cliente registrado con este documento.\n\nPor favor, contacta al lavadero si crees que esto es un error."));
        }

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.REGISTRO_NOMBRE,
                SetTempData = new Dictionary<string, string> { ["NumeroDocumento"] = normalized }
            },
            BuildCancelablePromptReply(phone, "✅ Perfecto!\n\n👤 ¿Cuál es tu nombre? (mínimo 3 letras, solo letras y acentos; puedes escribir más de un nombre):"));
    }

    private DurableStepPlan BuildRegistroNombrePlan(string phone, string nombre)
    {
        if (!EsTextoValido(nombre))
        {
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                "❌ El nombre debe tener al menos 3 letras (solo letras y acentos, sin emojis ni símbolos raros). Puedes ingresar más de un nombre.\n\nIntenta nuevamente:"));
        }

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.REGISTRO_APELLIDO,
                SetTempData = new Dictionary<string, string> { ["Nombre"] = nombre }
            },
            BuildCancelablePromptReply(phone, $"✅ Hola {nombre}! 👋\n\n👤 Ahora, ¿cuál es tu apellido? (mínimo 3 letras, solo letras y acentos):"));
    }

    private DurableStepPlan BuildRegistroApellidoPlan(string phone, string apellido)
    {
        if (!EsTextoValido(apellido))
        {
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                "❌ El apellido debe tener al menos 3 letras (solo letras y acentos, sin emojis ni símbolos raros). Puedes ingresar más de un apellido.\n\nIntenta nuevamente:"));
        }

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.REGISTRO_EMAIL,
                SetTempData = new Dictionary<string, string> { ["Apellido"] = apellido }
            },
            BuildCancelablePromptReply(phone, "✅ Genial!\n\n📧 Por último, ingresa tu correo electrónico:"));
    }

    private DurableStepPlan BuildRegistroEmailPlan(string phone, string email)
    {
        if (!EsEmailValido(email))
        {
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                "❌ El formato del email no es válido.\n\nEl email debe tener:\n• Sin espacios ni emojis\n• Al menos 3 caracteres después del @\n• Un dominio válido (ej: .com, .ar)\n\nPor favor, inténtalo nuevamente:"));
        }

        // Preserve phone formatting from session? Phone is passed in caller for interactive payload.
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.REGISTRO_PREFERENCIAS,
                SetTempData = new Dictionary<string, string>
                {
                    ["Email"] = email.ToLowerInvariant(),
                    ["NotificarPorWhatsApp"] = "false",
                    ["NotificarPorEmail"] = "true"
                }
            },
            OutboxReply.FromText("📬 ¿Cómo prefieres recibir las notificaciones del lavado?\n\nResponde: *Solo email*, *Solo WhatsApp* o *Ambos*."));
    }

    private DurableStepPlan BuildRegistroPreferenciasPlan(string phone, WhatsAppSession session, string input)
    {
        if (!TryParseNotificationPreference(input, out var whatsapp, out var email))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Opción no válida. Elige solo email, solo WhatsApp o ambos."));

        var tipoDoc = session.TemporaryData.GetValueOrDefault("TipoDocumento", "");
        var numDoc = session.TemporaryData.GetValueOrDefault("NumeroDocumento", "");
        var nombre = session.TemporaryData.GetValueOrDefault("Nombre", "");
        var apellido = session.TemporaryData.GetValueOrDefault("Apellido", "");
        var storedEmail = session.TemporaryData.GetValueOrDefault("Email", "");

        var resumen = $"📋 *Resumen de tus datos:*\n\n" +
                      $"• Tipo de documento: {tipoDoc}\n" +
                      $"• Número: {numDoc}\n" +
                      $"• Nombre: {nombre} {apellido}\n" +
                      $"• Teléfono: {phone}\n" +
                      $"• Email: {storedEmail}\n" +
                      $"• Notificaciones: {DescribeNotificationPreference(whatsapp, email)}\n\n" +
                      "¿Los datos son correctos?\n\nResponde *SÍ* para confirmar o *NO* para cancelar.";

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.REGISTRO_CONFIRMACION,
                SetTempData = new Dictionary<string, string>
                {
                    ["NotificarPorWhatsApp"] = whatsapp ? "true" : "false",
                    ["NotificarPorEmail"] = email ? "true" : "false"
                }
            },
            OutboxReply.FromText(resumen));
    }

    private DurableStepPlan BuildRegistroConfirmacionPlan(string phone, WhatsAppSession session, string upper)
    {
        if (upper is "SI" or "SÍ" or "S")
        {
            var nombre = session.TemporaryData.GetValueOrDefault("Nombre", "");
            var options = new List<(string, string, string)>
            {
                ("crear_vehiculo", "🚗 Registrar nuevo vehículo", "Registra un vehículo propio"),
                ("asociar_vehiculo", "🔗 Asociar vehículo existente", "Vincula un vehículo compartido"),
                ("cancelar_operacion", "❌ Cancelar registro", "Salir sin completar el registro")
            };
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.REGISTRO_VEHICULO_OPCION,
                    SetTempData = new Dictionary<string, string> { ["ClienteDatosConfirmados"] = "true" }
                },
                OutboxReply.FromInteractive(BuildListPayload(phone,
                    $"✅ ¡Perfecto {nombre}!\n\nAhora necesitamos registrar al menos un vehículo.\n\n¿Qué deseas hacer?",
                    "📋 Ver opciones", "Opciones de vehículo", options)));
        }
        if (upper is "NO" or "N")
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { DeleteSession = true },
                OutboxReply.FromText("❌ Registro cancelado.\n\nSi deseas registrarte nuevamente, envía cualquier mensaje."));
        }
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Por favor, responde *SÍ* para confirmar o *NO* para cancelar."));
    }

    private async Task<DurableStepPlan> BuildRegistroVehiculoOpcionPlanAsync(string phone, WhatsAppSession session, string lower)
    {
        if (lower == "crear_vehiculo" || lower.Contains("nuevo") || lower.Contains("registrar"))
            return await BuildIniciarRegistroVehiculoPlanAsync(phone, isInitialRegistration: true);

        if (lower == "asociar_vehiculo" || lower.Contains("asociar") || lower.Contains("existente"))
            return BuildIniciarAsociacionVehiculoPlan(phone, isInitialRegistration: true);

        var nombre = session.TemporaryData.GetValueOrDefault("Nombre", "");
        var options = new List<(string, string, string)>
        {
            ("crear_vehiculo", "🚗 Registrar nuevo vehículo", "Registra un vehículo propio"),
            ("asociar_vehiculo", "🔗 Asociar vehículo existente", "Vincula un vehículo compartido")
        };
        return new DurableStepPlan(null, OutboxReply.FromInteractive(BuildListPayload(phone,
            $"✅ ¡Perfecto {nombre}!\n\nAhora necesitamos registrar al menos un vehículo.\n\n¿Qué deseas hacer?",
            "📋 Ver opciones", "Opciones de vehículo", options)));
    }

    private async Task<DurableStepPlan> BuildMenuClienteAutenticadoPlanAsync(string phone, WhatsAppSession session, string lower)
    {
        if (lower is "turnos" or "gestionar_turnos" or "gestionar turnos")
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone)));

        if (lower is "ofertas_turno" or "ofertas turno")
            return await BuildIniciarOfertasTurnoPlanAsync(phone, session);

        if (lower is "reservar_turno" or "reservar turno")
            return await BuildIniciarReservaTurnoPlanAsync(phone, session);

        if (lower is "mis_turnos" or "mis turnos")
            return await BuildMostrarMisTurnosPlanAsync(phone, session);

        if (lower is "cancelar_turno" or "cancelar turno")
            return await BuildIniciarCancelacionTurnoPlanAsync(phone, session);

        if (lower.Contains("vehiculo") || lower == "vehiculos")
            return await BuildMostrarMenuVehiculosPlanAsync(phone, session);

        if (lower.Contains("datos") || lower == "datos")
            return await BuildMostrarDatosClientePlanAsync(phone, session);

        if (lower.Contains("sobre") || lower == "sobre_nosotros")
        {
            var sobre = _lavaderoInfoService != null ? await _lavaderoInfoService.ObtenerMensajeSobreNosotros() : "";
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO },
                OutboxReply.FromInteractive(BuildClientMenuPayload(phone, $"{sobre}\n\n¿Qué deseas hacer hoy?")));
        }

        if (lower.Contains("ayuda") || lower == "ayuda")
        {
            var msg = "❓ *Ayuda - Comandos disponibles:*\n\n• *MENÚ* - Volver al menú principal\n• *CANCELAR* - Cancelar la operación actual\n\n¿Necesitas ayuda adicional?";
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MOSTRAR_DATOS },
                OutboxReply.FromInteractive(BuildButtonsPayload(phone, msg,
                    [("hablar_personal", "👤 Hablar con personal"), ("menu_principal", "⬅️ Volver al menú")])));
        }

        if (lower is "menu" or "menú")
        {
            var cliente = _clienteService != null && !string.IsNullOrEmpty(session.ClienteId)
                ? await _clienteService.ObtenerCliente(session.ClienteId)
                : null;
            if (cliente != null)
                return new DurableStepPlan(null, OutboxReply.FromInteractive(BuildClientMenuPayload(phone, $"¡Hola {cliente.Nombre}! 👋\n\n¿Qué deseas hacer hoy?")));
        }

        return new DurableStepPlan(null, OutboxReply.FromText(
            "⚠️ Opción no reconocida.\n\nPor favor, selecciona una de las opciones del menú o escribe *MENÚ* para verlas nuevamente."));
    }

    private async Task<DurableStepPlan> BuildMenuTurnosPlanAsync(string phone, WhatsAppSession session, string lower)
    {
        if (lower is "reservar_turno" or "reservar turno" || lower.Contains("pedir") || lower.Contains("reservar"))
            return await BuildIniciarReservaTurnoPlanAsync(phone, session);
        if (lower is "mis_turnos" or "mis turnos" or "turnos" || lower.Contains("proximos") || lower.Contains("próximos"))
            return await BuildMostrarMisTurnosPlanAsync(phone, session);
        if (lower is "cancelar_turno" or "cancelar turno" || lower.Contains("cancelar"))
            return await BuildIniciarCancelacionTurnoPlanAsync(phone, session);
        if (lower is "ofertas_turno" or "ofertas_adelanto" || lower.Contains("oferta") || lower.Contains("adelanto"))
            return await BuildIniciarOfertasTurnoPlanAsync(phone, session);
        if (lower.Contains("menu") || lower.Contains("principal") || lower == "menu_principal")
        {
            var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
            if (cliente != null)
            {
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO },
                    OutboxReply.FromInteractive(BuildClientMenuPayload(phone, $"¡Hola {cliente.Nombre}! 👋\n\n¿Qué deseas hacer hoy?")));
            }
        }
        return new DurableStepPlan(null, OutboxReply.FromText(
            "⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú de turnos o escribe *MENÚ* para volver."));
    }

    private async Task<DurableStepPlan> BuildMostrarMenuVehiculosPlanAsync(string phone, WhatsAppSession session, string? lead = null)
    {
        if (string.IsNullOrEmpty(session.ClienteId))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error: No se pudo identificar tu usuario."));

        var vehiculos = await _vehiculoService.ObtenerVehiculosPorCliente(session.ClienteId);
        var activos = vehiculos?.Where(v => v.Estado == "Activo").ToList() ?? new List<Vehiculo>();

        var body = string.IsNullOrWhiteSpace(lead) ? "" : $"{lead}\n\n";
        if (activos.Count > 0)
        {
            body += "🚗 *Tus vehículos registrados:*\n\n";
            for (var i = 0; i < activos.Count; i++)
            {
                var v = activos[i];
                body += $"{i + 1}. *{v.Patente}*\n   {v.Marca} {v.Modelo} ({v.TipoVehiculo} - {v.Color})\n\n";
            }
        }
        else
        {
            body += "📭 No tienes vehículos registrados actualmente.\n\n";
        }
        body += "¿Qué deseas hacer?";

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_VEHICULOS },
            OutboxReply.FromInteractive(BuildVehicleMenuPayload(phone, body)));
    }

    private async Task<DurableStepPlan> BuildMenuVehiculosPlanAsync(string phone, WhatsAppSession session, string lower)
    {
        if (lower.Contains("agregar") || lower == "agregar_vehiculo")
            return await BuildIniciarRegistroVehiculoPlanAsync(phone, isInitialRegistration: false);
        if (lower.Contains("asociar") || lower == "asociar_vehiculo")
            return BuildIniciarAsociacionVehiculoPlan(phone, isInitialRegistration: false);
        if (lower.Contains("modificar") || lower.Contains("editar") || lower == "modificar_vehiculo")
            return await BuildMostrarVehiculosParaModificarPlanAsync(phone, session);
        if (lower.Contains("menu") || lower.Contains("principal") || lower == "menu_principal")
        {
            var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
            if (cliente != null)
            {
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO },
                    OutboxReply.FromInteractive(BuildClientMenuPayload(phone, $"¡Hola {cliente.Nombre}! 👋\n\n¿Qué deseas hacer hoy?")));
            }
        }
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú."));
    }

    private async Task<DurableStepPlan> BuildMostrarDatosClientePlanAsync(string phone, WhatsAppSession session)
    {
        if (string.IsNullOrEmpty(session.ClienteId))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error: No se pudo identificar tu usuario."));
        var cliente = await _clienteService.ObtenerCliente(session.ClienteId);
        if (cliente == null)
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error: No se pudieron cargar tus datos."));

        var mensaje = "👤 *Tus datos registrados:*\n\n" +
                      $"• Nombre: {cliente.Nombre}\n" +
                      $"• Apellido: {cliente.Apellido}\n" +
                      $"• Documento: {cliente.TipoDocumento} {cliente.NumeroDocumento}\n" +
                      $"• Teléfono: {cliente.Telefono}\n" +
                      $"• Email: {cliente.Email}\n" +
                      $"• Notificaciones: {DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail)}\n" +
                      $"• Vehículos: {cliente.VehiculosIds.Count}\n" +
                      $"• Estado: {cliente.Estado}\n\n" +
                      "📝 Puedes editar tu nombre, apellido y email.";
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MOSTRAR_DATOS },
            OutboxReply.FromInteractive(BuildButtonsPayload(phone, mensaje,
                [("editar_datos", "✏️ Editar datos"), ("menu_principal", "⬅️ Menú principal")])));
    }

    private async Task<DurableStepPlan> BuildMostrarDatosPlanAsync(string phone, WhatsAppSession session, string lower)
    {
        if (lower.Contains("editar") || lower == "editar_datos")
        {
            var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
            if (cliente == null) return new DurableStepPlan(null, OutboxReply.FromText("❌ Error al obtener tus datos."));
            var body = "✏️ *Editar mis datos*\n\nDatos actuales:\n" +
                       $"• Nombre: {cliente.Nombre}\n• Apellido: {cliente.Apellido}\n• Email: {cliente.Email}\n" +
                       $"• Notificaciones: {DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail)}\n\n" +
                       "¿Qué dato deseas modificar?";
            var options = new List<(string, string, string)>
            {
                ("editar_nombre", "👤 Nombre", "Cambiar nombre"),
                ("editar_apellido", "👤 Apellido", "Cambiar apellido"),
                ("editar_email", "📧 Email", "Cambiar correo"),
                ("editar_preferencias", "📬 Notificaciones", "Elegir email, WhatsApp o ambos")
            };
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.EDITAR_DATOS_MENU },
                OutboxReply.FromInteractive(BuildListPayload(phone, body, "📋 Ver opciones", "Editar datos", options)));
        }
        if (lower.Contains("hablar") || lower.Contains("personal") || lower == "hablar_personal")
        {
            var nombreLavadero = _lavaderoInfoService != null ? await _lavaderoInfoService.ObtenerNombreLavadero() : "Lavadero AutoClean";
            var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
            var body = $"👤 *Solicitud de atención personal*\n\n" +
                       $"Un miembro del equipo de {nombreLavadero} se pondrá en contacto contigo a través de este WhatsApp lo antes posible.\n\n" +
                       "Horario de atención: Lunes a Sábado.";
            if (cliente != null)
            {
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO },
                    OutboxReply.FromInteractive(BuildClientMenuPayload(phone, $"{body}\n\n¿Qué deseas hacer hoy?")));
            }
            return new DurableStepPlan(null, OutboxReply.FromText(body));
        }
        if (lower.Contains("menu") || lower.Contains("principal") || lower == "menu_principal")
        {
            var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
            if (cliente != null)
            {
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO },
                    OutboxReply.FromInteractive(BuildClientMenuPayload(phone, $"¡Hola {cliente.Nombre}! 👋\n\n¿Qué deseas hacer hoy?")));
            }
        }
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú."));
    }

    private async Task<DurableStepPlan> BuildMenuEdicionDatosPlanAsync(string phone, WhatsAppSession session, string lower)
    {
        if (lower.Contains("nombre") || lower == "editar_nombre")
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.EDITAR_NOMBRE },
                BuildCancelablePromptReply(phone, "👤 *Cambiar nombre*\n\nIngresa tu nuevo nombre (mínimo 3 letras, solo letras y acentos):"));
        if (lower.Contains("apellido") || lower == "editar_apellido")
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.EDITAR_APELLIDO },
                BuildCancelablePromptReply(phone, "👤 *Cambiar apellido*\n\nIngresa tu nuevo apellido (mínimo 3 letras, solo letras y acentos):"));
        if (lower.Contains("email") || lower == "editar_email")
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.EDITAR_EMAIL },
                BuildCancelablePromptReply(phone, "📧 *Cambiar email*\n\nIngresa tu nuevo correo electrónico:"));
        if (lower.Contains("prefer") || lower.Contains("notificacion") || lower == "editar_preferencias")
        {
            var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
            if (cliente == null) return new DurableStepPlan(null, OutboxReply.FromText("❌ No se pudieron cargar tus datos."));
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.EDITAR_PREFERENCIAS },
                OutboxReply.FromInteractive(BuildButtonsPayload(phone,
                    $"📬 Preferencias actuales: {DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail)}.\n\nElige tus métodos de notificación:",
                    [("notificacion_email", "📧 Solo email"), ("notificacion_whatsapp", "💬 Solo WhatsApp"), ("notificacion_ambos", "📧💬 Ambos")])));
        }
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú."));
    }

    private async Task<DurableStepPlan> BuildEditarTextoPlanAsync(
        string phone, WhatsAppSession session, string nuevoValor, string campo, string keyNuevo, string keyAnterior, string invalidMsg)
    {
        if (!EsTextoValido(nuevoValor))
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone, invalidMsg));
        var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
        if (cliente == null)
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error al obtener tus datos."));
        var anterior = campo == "Nombre" ? cliente.Nombre : cliente.Apellido;
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.CONFIRMAR_EDICION,
                SetTempData = new Dictionary<string, string>
                {
                    [keyNuevo] = nuevoValor,
                    [keyAnterior] = anterior,
                    ["campo_editado"] = campo
                }
            },
            OutboxReply.FromText($"✅ *Confirmar cambio*\n\n{campo} actual: {anterior}\n{campo} nuevo: {nuevoValor}\n\n¿Confirmas el cambio?\n\nResponde *SÍ* para confirmar o *NO* para cancelar."));
    }

    private async Task<DurableStepPlan> BuildEditarEmailPlanAsync(string phone, WhatsAppSession session, string nuevoEmail)
    {
        if (!EsEmailValido(nuevoEmail))
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone, "❌ El formato del email no es válido (sin espacios ni emojis). Por favor, inténtalo nuevamente:"));
        var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
        if (cliente == null)
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error al obtener tus datos."));
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.CONFIRMAR_EDICION,
                SetTempData = new Dictionary<string, string>
                {
                    ["nuevo_email"] = nuevoEmail,
                    ["email_anterior"] = cliente.Email,
                    ["campo_editado"] = "Email"
                }
            },
            OutboxReply.FromText($"✅ *Confirmar cambio*\n\nEmail actual: {cliente.Email}\nEmail nuevo: {nuevoEmail}\n\n¿Confirmas el cambio?\n\nResponde *SÍ* para confirmar o *NO* para cancelar."));
    }

    private async Task<DurableStepPlan> BuildConfirmarEdicionFallbackPlanAsync(string phone, WhatsAppSession session, string upper)
    {
        if (upper is "SI" or "SÍ" or "S")
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error al obtener tus datos."));
        if (upper is "NO" or "N")
        {
            var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
            var msg = "❌ Cambios cancelados.\n\nTus datos no fueron modificados.";
            if (cliente != null)
            {
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec
                    {
                        NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO,
                        RemoveTempKeys = ClientEditTempKeys
                    },
                    OutboxReply.FromInteractive(BuildClientMenuPayload(phone, $"{msg}\n\n¿Qué deseas hacer hoy?")));
            }
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { RemoveTempKeys = ClientEditTempKeys }, OutboxReply.FromText(msg));
        }
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Por favor, responde *SÍ* para confirmar o *NO* para cancelar."));
    }

    private async Task<DurableStepPlan> BuildMostrarVehiculosParaModificarPlanAsync(string phone, WhatsAppSession session)
    {
        var vehiculos = await _vehiculoService.ObtenerVehiculosPorCliente(session.ClienteId!);
        var activos = vehiculos?.Where(v => v.Estado == "Activo").ToList() ?? new List<Vehiculo>();
        if (activos.Count == 0)
            return await BuildMostrarMenuVehiculosPlanAsync(phone, session, "📭 No tienes vehículos para modificar.");

        var temp = new Dictionary<string, string> { ["total_vehiculos"] = activos.Count.ToString() };
        var mensaje = "🚗 *Selecciona el vehículo a modificar:*\n\n";
        for (var i = 0; i < activos.Count; i++)
        {
            var v = activos[i];
            var idx = i + 1;
            mensaje += $"{idx}. *{v.Patente}*\n   {v.Marca} {v.Modelo} - {v.Color}\n\n";
            temp[$"vehiculo_{idx}_id"] = v.Id;
            temp[$"vehiculo_{idx}_patente"] = v.Patente;
        }
        mensaje += $"Escribe el *número* del vehículo que deseas modificar (1-{activos.Count}):";
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.SELECCIONAR_VEHICULO_MODIFICAR,
                SetTempData = temp
            },
            BuildCancelablePromptReply(phone, mensaje));
    }

    private async Task<DurableStepPlan> BuildSeleccionVehiculoModificarPlanAsync(string phone, WhatsAppSession session, string trimmed)
    {
        if (!int.TryParse(trimmed, out var numero))
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone, "❌ Por favor, ingresa un número válido:"));
        var total = int.TryParse(session.TemporaryData.GetValueOrDefault("total_vehiculos", "0"), out var t) ? t : 0;
        if (numero < 1 || numero > total)
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone, $"❌ Número inválido. Por favor, ingresa un número entre 1 y {total}:"));
        var vehiculoId = session.TemporaryData.GetValueOrDefault($"vehiculo_{numero}_id", "");
        if (string.IsNullOrEmpty(vehiculoId))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error al obtener el vehículo. Intenta nuevamente."));
        var vehiculo = await _vehiculoService.ObtenerVehiculo(vehiculoId);
        if (vehiculo == null)
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Vehículo no encontrado."));

        var esDuenoPrincipal = vehiculo.ClienteId == session.ClienteId;
        var duenos = new HashSet<string>();
        if (!string.IsNullOrEmpty(vehiculo.ClienteId)) duenos.Add(vehiculo.ClienteId);
        if (vehiculo.ClientesIds != null)
        {
            foreach (var id in vehiculo.ClientesIds.Where(id => !string.IsNullOrEmpty(id))) duenos.Add(id);
        }
        var body = $"🚗 *Gestionar vehículo*\n\nPatente: *{vehiculo.Patente}*\nMarca: {vehiculo.Marca}\n" +
                   $"Modelo: {vehiculo.Modelo}\nColor: {vehiculo.Color}\nTipo: {vehiculo.TipoVehiculo}\n";
        if (duenos.Count > 1) body += $"👥 Dueños asociados: {duenos.Count}\n";
        if (esDuenoPrincipal) body += "👑 Eres el dueño principal\n";
        body += "\nSelecciona una opción:";

        var options = new List<(string id, string title, string description)>
        {
            ("modificar_color", "🎨 Editar color", "Cambiar el color del vehículo")
        };
        if (esDuenoPrincipal) options.Add(("generar_clave", "🔑 Nueva clave", "Reemplazar una clave perdida"));
        options.Add(("desvincular_vehiculo", "🔗 Desvincular", "Quitar de mi cuenta"));
        options.Add(("cancelar_operacion", "⬅️ Volver", "Volver al menú de vehículos"));

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.MODIFICAR_VEHICULO_MENU,
                SetTempData = new Dictionary<string, string> { ["vehiculo_modificar_id"] = vehiculoId }
            },
            OutboxReply.FromInteractive(BuildListPayload(phone, body, "📋 Ver opciones", "Opciones del vehículo", options)));
    }

    private async Task<DurableStepPlan> BuildMenuModificarVehiculoPlanAsync(string phone, WhatsAppSession session, string lower)
    {
        if (lower.Contains("color") || lower == "modificar_color")
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MODIFICAR_VEHICULO_COLOR },
                BuildCancelablePromptReply(phone, "🎨 *Cambiar color*\n\nIngresa el nuevo color del vehículo (solo letras y acentos, mínimo 3 letras):"));
        }
        if (lower.Contains("clave") || lower == "generar_clave")
            return await BuildMostrarConfirmacionRegenerarClavePlanAsync(phone, session);
        if (lower.Contains("desvincular") || lower == "desvincular_vehiculo" || lower.Contains("eliminar") || lower == "eliminar_vehiculo")
            return await BuildVerificarYConfirmarDesvinculacionPlanAsync(phone, session);

        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú."));
    }

    private async Task<DurableStepPlan> BuildMostrarConfirmacionRegenerarClavePlanAsync(string phone, WhatsAppSession session)
    {
        var vehiculoId = session.TemporaryData.GetValueOrDefault("vehiculo_modificar_id", "");
        if (string.IsNullOrEmpty(vehiculoId))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error: No se encontró información del vehículo."));
        var vehiculo = await _vehiculoService.ObtenerVehiculo(vehiculoId);
        if (vehiculo == null)
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error: Vehículo no encontrado."));
        if (vehiculo.ClienteId != session.ClienteId)
            return await BuildMostrarMenuVehiculosPlanAsync(phone, session, "❌ Solo el dueño principal puede generar una nueva clave de asociación.");

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.CONFIRMAR_REGENERAR_CLAVE },
            OutboxReply.FromText($"🔑 *Generar nueva clave de asociación*\n\nVehículo: *{vehiculo.Patente}*\n\n" +
                                 "⚠️ *Ten en cuenta que:*\n• La clave anterior dejará de funcionar\n" +
                                 "• Las personas ya asociadas al vehículo conservan su acceso\n" +
                                 "• La clave original no se puede recuperar\n\n¿Deseás continuar?\n\n" +
                                 "Responde *SÍ* para generar la nueva clave o *NO* para cancelar."));
    }

    private async Task<DurableStepPlan> BuildVerificarYConfirmarDesvinculacionPlanAsync(string phone, WhatsAppSession session)
    {
        var vehiculoId = session.TemporaryData.GetValueOrDefault("vehiculo_modificar_id", "");
        var vehiculo = await _vehiculoService.ObtenerVehiculo(vehiculoId);
        if (vehiculo == null)
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error al obtener los datos del vehículo."));

        var duenos = new HashSet<string>();
        if (!string.IsNullOrEmpty(vehiculo.ClienteId)) duenos.Add(vehiculo.ClienteId);
        if (vehiculo.ClientesIds != null)
        {
            foreach (var id in vehiculo.ClientesIds.Where(id => !string.IsNullOrEmpty(id))) duenos.Add(id);
        }
        var esDuenoPrincipal = vehiculo.ClienteId == session.ClienteId;
        if (esDuenoPrincipal && duenos.Count > 1)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Para quitar este vehículo, primero los demás deben desvincularse. Cuando seas el único titular podrás quitarlo y el vehículo se desactivará."));

        var vehiculos = await _vehiculoService.ObtenerVehiculosPorCliente(session.ClienteId!);
        var activos = vehiculos?.Count(v => v.Estado == "Activo") ?? 0;
        if (activos <= 1)
            return await BuildMostrarMenuVehiculosPlanAsync(phone, session, "⚠️ *No puedes desvincular tu único vehículo.*\n\nDebes tener al menos un vehículo asociado.");

        var mensaje = $"⚠️ *Confirmar desvinculación*\n\n¿Estás seguro de que deseas desvincular el vehículo?\n\n" +
                      $"Patente: *{vehiculo.Patente}*\n{vehiculo.Marca} {vehiculo.Modelo} - {vehiculo.Color}\n\n";
        if (duenos.Count > 1)
            mensaje += $"👥 Este vehículo tiene *{duenos.Count} dueños* asociados.\nSolo te desvinculará a ti, los demás seguirán teniendo acceso.\n\n";
        else if (esDuenoPrincipal)
            mensaje += "⚠️ Eres el único dueño. Si te desvinculas, el vehículo quedará sin dueño y se desactivará.\n\n";
        mensaje += "Responde *SÍ* para confirmar o *NO* para cancelar.";

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.CONFIRMAR_ELIMINAR_VEHICULO },
            OutboxReply.FromText(mensaje));
    }

    private async Task<DurableStepPlan> BuildConfirmarEliminarVehiculoFallbackPlanAsync(string phone, WhatsAppSession session, string upper)
    {
        if (upper is "SI" or "SÍ" or "S")
            return new DurableStepPlan(null, OutboxReply.FromText("❌ No se pudo desvincular el vehículo. Si eres el titular, primero los demás deben desvincularse; cuando seas el único titular podrás quitarlo y se desactivará."));
        if (upper is "NO" or "N")
            return await BuildMostrarMenuVehiculosPlanAsync(phone, session, "✅ Desvinculación cancelada.");
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Por favor, responde *SÍ* para confirmar o *NO* para cancelar."));
    }

    private async Task<DurableStepPlan> BuildConfirmarRegenerarClaveFallbackPlanAsync(string phone, WhatsAppSession session, string upper)
    {
        if (upper is "SI" or "SÍ" or "S")
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Solo el dueño principal puede generar una nueva clave de asociación."));
        if (upper is "NO" or "N")
            return await BuildMostrarMenuVehiculosPlanAsync(phone, session, "✅ Generación de clave cancelada.");
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Por favor, responde *SÍ* para confirmar o *NO* para cancelar."));
    }

    private async Task<DurableStepPlan> BuildMostrarClaveVehiculoPlanAsync(string phone, WhatsAppSession session, string lower)
    {
        if (lower is "generar_clave" or "generar") return await BuildMostrarConfirmacionRegenerarClavePlanAsync(phone, session);
        if (lower is "menu_vehiculos" or "menu" or "volver") return await BuildMostrarMenuVehiculosPlanAsync(phone, session);
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú."));
    }

    private async Task<DurableStepPlan> BuildIniciarRegistroVehiculoPlanAsync(string phone, bool isInitialRegistration)
    {
        var tipos = await _tipoVehiculoService.ObtenerTiposVehiculos();
        if (tipos == null || !tipos.Any())
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Lo siento, hubo un problema al cargar los tipos de vehículo. Por favor, contacta al lavadero directamente."));

        var temp = new Dictionary<string, string>
        {
            ["VehiculoMarcaManual"] = "false",
            ["VehiculoModeloManual"] = "false",
            ["MarcasDisponibles"] = "",
            ["ModelosDisponibles"] = "",
            ["MarcaManualCandidata"] = "",
            ["ModeloManualCandidato"] = ""
        };
        if (isInitialRegistration) temp["RegistroInicial"] = "true";

        var payload = tipos.Count <= 3
            ? BuildButtonsPayload(phone, "🚗 ¿Qué tipo de vehículo deseas registrar?", tipos.Select(t => (t, t)).ToList())
            : BuildListPayload(phone, "🚗 ¿Qué tipo de vehículo deseas registrar?", "Ver opciones", "Tipos de vehículo",
                tipos.Select(t => (t, t, "Disponible")).ToList());

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.VEHICULO_TIPO,
                SetTempData = temp
            },
            OutboxReply.FromInteractive(payload));
    }

    private async Task<DurableStepPlan> BuildVehiculoTipoPlanAsync(string phone, string tipoVehiculo)
    {
        var tipos = await _tipoVehiculoService.ObtenerTiposVehiculos();
        if (!tipos.Any(t => t.Equals(tipoVehiculo, StringComparison.OrdinalIgnoreCase)))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Tipo de vehículo no válido. Por favor, selecciona uno de las opciones."));

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.VEHICULO_PATENTE,
                SetTempData = new Dictionary<string, string> { ["VehiculoTipo"] = tipoVehiculo }
            },
            BuildCancelablePromptReply(phone, $"✅ Tipo: {tipoVehiculo}\n\n🔢 Ahora, ingresa la *patente* del vehículo:"));
    }

    private async Task<DurableStepPlan> BuildVehiculoPatentePlanAsync(string phone, WhatsAppSession session, string patente)
    {
        if (!EsPatenteValida(patente))
        {
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                "❌ La patente no es válida.\n\nLa patente debe:\n• Contener letras y números\n• Tener al menos 5 caracteres\n• Solo puede incluir letras, números, espacios y guiones\n\nEjemplos válidos: ABC123, AB 123 CD, AA-123-BB\n\nPor favor, inténtalo nuevamente:"));
        }

        var vehiculoExistente = await _vehiculoService.ObtenerVehiculoPorPatente(patente);
        if (vehiculoExistente != null && !VehiculoService.EsHuerfanoReclamable(vehiculoExistente))
            return await BuildAsociarVehiculoPatentePlanAsync(phone, session, patente);

        var tipo = session.TemporaryData.GetValueOrDefault("VehiculoTipo", "Automóvil");
        var marcas = await _carQueryService.GetMarcasPorTipoAsync(tipo);
        var temp = new Dictionary<string, string>
        {
            ["VehiculoHuerfanoEsperadoId"] = vehiculoExistente?.Id ?? "",
            ["VehiculoPatente"] = patente
        };

        if (marcas == null || !marcas.Any())
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.VEHICULO_MARCA,
                    SetTempData = temp
                },
                BuildCancelablePromptReply(phone, $"✅ Patente: {patente}\n\n🏷️ ¿Cuál es la *marca* del vehículo? (ej: Toyota, Ford, etc.)"));
        }

        var populares = ObtenerMarcasPopulares(marcas);
        temp["MarcasDisponibles"] = string.Join(";", populares.Select(m => $"{m.Id}|{m.Nombre}"));
        var options = populares.Take(10).Select(m => (m.Id, m.Nombre, "Marca disponible")).ToList();
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.VEHICULO_MARCA,
                SetTempData = temp
            },
            OutboxReply.FromInteractive(BuildListPayload(phone, $"✅ Patente: {patente}\n\n🏷️ Selecciona la *marca* de tu vehículo:",
                "🏷️ Ver marcas", "Marcas disponibles", options)));
    }

    private async Task<DurableStepPlan> BuildVehiculoMarcaPlanAsync(string phone, WhatsAppSession session, string marca, bool confirmedManual)
    {
        if (string.IsNullOrWhiteSpace(marca))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Por favor, selecciona una marca de la lista:"));
        if (!confirmedManual && marca == "usar_marca_manual")
            return BuildRequestManualConfirmationPlan(phone, session.TemporaryData.GetValueOrDefault("MarcaManualCandidata", ""), true);

        var marcasDisponibles = session.TemporaryData.GetValueOrDefault("MarcasDisponibles", "");
        var tipo = session.TemporaryData.GetValueOrDefault("VehiculoTipo", "Automóvil");
        var catalogoMarcas = await _carQueryService.GetMarcasPorTipoAsync(tipo);
        var marcaId = "";
        string marcaNombre;

        if (!confirmedManual && (!string.IsNullOrEmpty(marcasDisponibles) || catalogoMarcas is { Count: > 0 }))
        {
            var marcasList = marcasDisponibles.Split(';').Select(m => m.Split('|')).Where(p => p.Length == 2).ToList();
            if (catalogoMarcas is { Count: > 0 }) marcasList.InsertRange(0, catalogoMarcas.Select(m => new[] { m.Id, m.Nombre }));

            var encontrada = marcasList.FirstOrDefault(m => m[0].Equals(marca, StringComparison.OrdinalIgnoreCase) || VehicleNameMatcher.IsExact(marca, m[1]));
            if (encontrada != null)
            {
                marcaId = encontrada[0];
                marcaNombre = encontrada[1];
            }
            else
            {
                var sugerencias = VehicleNameMatcher.Suggest(marca, marcasList.Select(m => m[1]));
                var opcionesMarca = sugerencias.Count > 0 ? marcasList.Where(m => sugerencias.Contains(m[1], StringComparer.OrdinalIgnoreCase)) : marcasList;
                var options = opcionesMarca.DistinctBy(m => m[0]).Take(9).Select(m => (m[0], m[1], "Marca disponible")).ToList();
                options.Add(("usar_marca_manual", "Usar lo escrito", "Requiere revisión"));
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec
                    {
                        SetTempData = new Dictionary<string, string> { ["MarcaManualCandidata"] = marca }
                    },
                    OutboxReply.FromInteractive(BuildListPayload(phone,
                        sugerencias.Count > 0 ? "¿Quisiste decir alguna de estas marcas? Selecciona una o escribe otra:" : "❌ Marca no encontrada. Selecciona una opción o escribe otra marca:",
                        "🏷️ Ver marcas", "Marcas disponibles", options)));
            }
        }
        else
        {
            if (!confirmedManual)
            {
                var plan = BuildRequestManualConfirmationPlan(phone, marca, true);
                return plan with
                {
                    SessionMutation = new WhatsAppSessionService.SessionMutationSpec
                    {
                        NewState = plan.SessionMutation?.NewState,
                        SetTempData = new Dictionary<string, string> { ["MarcaManualCandidata"] = marca }
                    }
                };
            }
            marcaNombre = marca;
        }

        var temp = new Dictionary<string, string>
        {
            ["VehiculoMarca"] = marcaNombre,
            ["VehiculoMarcaManual"] = confirmedManual ? "true" : "false",
            ["VehiculoMarcaId"] = marcaId,
            ["ModelosDisponibles"] = "",
            ["VehiculoModeloManual"] = "false"
        };

        if (!string.IsNullOrEmpty(marcaId))
        {
            var modelos = await _carQueryService.GetModelosAsync(marcaId);
            if (modelos != null && modelos.Any())
            {
                temp["ModelosDisponibles"] = string.Join(";", modelos.Take(100).Select(m => m.Nombre));
                var options = modelos.Take(10).Select(m => (GenerarListItemId(m.Nombre), m.Nombre, $"Modelo de {marcaNombre}")).ToList();
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.VEHICULO_MODELO, SetTempData = temp },
                    OutboxReply.FromInteractive(BuildListPayload(phone, $"✅ Marca: {marcaNombre}\n\n🚙 Selecciona el *modelo* de tu vehículo:",
                        "🚙 Ver modelos", $"Modelos de {marcaNombre}", options)));
            }
        }

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.VEHICULO_MODELO, SetTempData = temp },
            OutboxReply.FromText($"✅ Marca: {marcaNombre}\n\n🚙 ¿Cuál es el *modelo*? (ej: Corolla, Fiesta, etc.)"));
    }

    private async Task<DurableStepPlan> BuildVehiculoModeloPlanAsync(string phone, WhatsAppSession session, string modelo, bool confirmedManual)
    {
        if (string.IsNullOrWhiteSpace(modelo))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Por favor, selecciona un modelo de la lista:"));
        if (!confirmedManual && modelo == "usar_modelo_manual")
            return BuildRequestManualConfirmationPlan(phone, session.TemporaryData.GetValueOrDefault("ModeloManualCandidato", ""), false);

        var modelosDisponibles = session.TemporaryData.GetValueOrDefault("ModelosDisponibles", "");
        var marcaId = session.TemporaryData.GetValueOrDefault("VehiculoMarcaId", "");
        var modelosCatalogo = !string.IsNullOrEmpty(marcaId) ? (await _carQueryService.GetModelosAsync(marcaId) ?? new()) : new();
        string modeloNombre;

        if (!confirmedManual && (!string.IsNullOrEmpty(modelosDisponibles) || modelosCatalogo.Count > 0))
        {
            var modelosList = modelosCatalogo.Select(m => m.Nombre)
                .Concat(modelosDisponibles.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToArray();
            var encontrado = modelosList.FirstOrDefault(m => GenerarListItemId(m) == modelo.ToLowerInvariant() || VehicleNameMatcher.IsExact(modelo, m));
            if (encontrado != null)
            {
                modeloNombre = encontrado;
            }
            else
            {
                var marca = session.TemporaryData.GetValueOrDefault("VehiculoMarca", "");
                var sugerencias = VehicleNameMatcher.Suggest(modelo, modelosList);
                var opciones = (sugerencias.Count > 0 ? sugerencias : modelosList.Take(10)).Take(9)
                    .Select(m => (GenerarListItemId(m), m, $"Modelo de {marca}")).ToList();
                opciones.Add(("usar_modelo_manual", "Usar lo escrito", "Requiere revisión"));
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec
                    {
                        SetTempData = new Dictionary<string, string> { ["ModeloManualCandidato"] = modelo }
                    },
                    OutboxReply.FromInteractive(BuildListPayload(phone,
                        sugerencias.Count > 0 ? "¿Quisiste decir alguno de estos modelos? Selecciona uno o escribe otro:" : "❌ Modelo no encontrado. Selecciona una opción o escribe otro modelo:",
                        "🚙 Ver modelos", $"Modelos de {marca}", opciones)));
            }
        }
        else
        {
            if (!confirmedManual)
            {
                var plan = BuildRequestManualConfirmationPlan(phone, modelo, false);
                return plan with
                {
                    SessionMutation = new WhatsAppSessionService.SessionMutationSpec
                    {
                        NewState = plan.SessionMutation?.NewState,
                        SetTempData = new Dictionary<string, string> { ["ModeloManualCandidato"] = modelo }
                    }
                };
            }
            modeloNombre = modelo;
        }

        var temp = new Dictionary<string, string>
        {
            ["VehiculoModelo"] = modeloNombre,
            ["VehiculoModeloManual"] = confirmedManual ? "true" : "false"
        };
        var colores = await _carQueryService.GetColoresComunes();
        if (colores != null && colores.Any())
        {
            temp["ColoresDisponibles"] = string.Join(";", colores);
            var options = colores.Take(10).Select(c => (GenerarListItemId(c), c, "Color disponible")).ToList();
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.VEHICULO_COLOR, SetTempData = temp },
                OutboxReply.FromInteractive(BuildListPayload(phone, $"✅ Modelo: {modeloNombre}\n\n🎨 Selecciona el *color* de tu vehículo:",
                    "🎨 Ver colores", "Colores disponibles", options)));
        }

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.VEHICULO_COLOR, SetTempData = temp },
            OutboxReply.FromText($"✅ Modelo: {modeloNombre}\n\n🎨 ¿De qué *color* es tu vehículo?"));
    }

    private static DurableStepPlan BuildRequestManualConfirmationPlan(string phone, string candidate, bool isBrand)
    {
        var inputState = isBrand ? WhatsAppFlowStates.VEHICULO_MARCA : WhatsAppFlowStates.VEHICULO_MODELO;
        var isValid = isBrand ? EsMarcaVehiculoValida(candidate) : EsModeloVehiculoValido(candidate);
        if (!isValid || candidate.Length > 100)
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = inputState },
                BuildCancelablePromptReply(phone, isBrand
                    ? "❌ La marca debe tener al menos 2 caracteres alfanuméricos, sin emojis ni símbolos raros (ej: Toyota, Mercedes-Benz).\n\nIntenta nuevamente:"
                    : "❌ El modelo debe tener al menos 2 caracteres alfanuméricos, sin emojis ni símbolos raros (ej: Corolla, 208, C-HR).\n\nIntenta nuevamente:"));
        }
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = isBrand ? WhatsAppFlowStates.VEHICULO_MARCA_MANUAL : WhatsAppFlowStates.VEHICULO_MODELO_MANUAL
            },
            OutboxReply.FromInteractive(BuildButtonsPayload(phone,
                $"¿Querés usar *{candidate}*? El lavadero revisará este dato; no se agregará automáticamente al catálogo.",
                [("manual_si", "Sí, usar"), ("manual_no", "Escribir otra")])));
    }

    private async Task<DurableStepPlan> BuildVehiculoManualConfirmationPlanAsync(string phone, WhatsAppSession session, string trimmed)
    {
        var isBrand = session.CurrentState == WhatsAppFlowStates.VEHICULO_MARCA_MANUAL;
        var choice = VehicleInputResolver.ParseManualConfirmation(trimmed);
        if (choice == null)
            return new DurableStepPlan(null, OutboxReply.FromText("Por favor, usa los botones para confirmar o escribir otra opción."));
        if (choice == false)
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = isBrand ? WhatsAppFlowStates.VEHICULO_MARCA : WhatsAppFlowStates.VEHICULO_MODELO },
                OutboxReply.FromText(isBrand ? "Escribe otra marca:" : "Escribe otro modelo:"));
        }
        var candidate = session.TemporaryData.GetValueOrDefault(isBrand ? "MarcaManualCandidata" : "ModeloManualCandidato", "");
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 100)
            return BuildRequestManualConfirmationPlan(phone, "", isBrand);
        return isBrand
            ? await BuildVehiculoMarcaPlanAsync(phone, session, candidate, true)
            : await BuildVehiculoModeloPlanAsync(phone, session, candidate, true);
    }

    private DurableStepPlan BuildVehiculoColorPlan(string phone, WhatsAppSession session, string color)
    {
        if (string.IsNullOrWhiteSpace(color))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Por favor, selecciona un color de la lista:"));

        var coloresDisponibles = session.TemporaryData.GetValueOrDefault("ColoresDisponibles", "");
        string colorNombre;
        if (!string.IsNullOrEmpty(coloresDisponibles))
        {
            var list = coloresDisponibles.Split(';');
            var found = list.FirstOrDefault(c => c.Equals(color, StringComparison.OrdinalIgnoreCase) || GenerarListItemId(c) == color.ToLowerInvariant());
            if (found == null)
            {
                var options = list.Take(10).Select(c => (GenerarListItemId(c), c, "Color disponible")).ToList();
                return new DurableStepPlan(null, OutboxReply.FromInteractive(BuildListPayload(phone,
                    "❌ Color no reconocido.\n\nPor favor, selecciona un color de la lista:", "🎨 Ver colores", "Colores disponibles", options)));
            }
            colorNombre = found;
        }
        else
        {
            if (!EsColorVehiculoValido(color))
                return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                    "❌ El color debe tener al menos 3 letras, sin emojis, números ni caracteres especiales (ej: Rojo, Gris Plata).\n\nIntenta nuevamente:"));
            colorNombre = color.Trim();
        }

        var patente = session.TemporaryData.GetValueOrDefault("VehiculoPatente", "");
        var tipo = session.TemporaryData.GetValueOrDefault("VehiculoTipo", "");
        var marca = session.TemporaryData.GetValueOrDefault("VehiculoMarca", "");
        var modelo = session.TemporaryData.GetValueOrDefault("VehiculoModelo", "");
        var resumen = $"🚗 *Resumen del vehículo:*\n\n• Tipo: {tipo}\n• Patente: {patente}\n• Marca: {marca}\n" +
                      $"• Modelo: {modelo}\n• Color: {colorNombre}\n\n¿Los datos son correctos?\n\nResponde *SÍ* para confirmar o *NO* para cancelar.";

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.VEHICULO_CONFIRMACION,
                SetTempData = new Dictionary<string, string> { ["VehiculoColor"] = colorNombre }
            },
            OutboxReply.FromText(resumen));
    }

    private async Task<DurableStepPlan> BuildVehiculoConfirmacionFallbackPlanAsync(string phone, WhatsAppSession session, string upper)
    {
        if (upper is "SI" or "SÍ" or "S")
        {
            var patente = session.TemporaryData.GetValueOrDefault("VehiculoPatente", "").ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(patente))
                return await BuildVehiculoPatentePlanAsync(phone, session, patente);
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ No se pudo registrar el vehículo. Verifica la patente y vuelve a intentarlo."));
        }
        if (upper is "NO" or "N")
        {
            if (EsRegistroInicial(session))
            {
                var nombre = session.TemporaryData.GetValueOrDefault("Nombre", "");
                var options = new List<(string, string, string)>
                {
                    ("crear_vehiculo", "🚗 Registrar nuevo vehículo", "Registra un vehículo propio"),
                    ("asociar_vehiculo", "🔗 Asociar vehículo existente", "Vincula un vehículo compartido")
                };
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.REGISTRO_VEHICULO_OPCION },
                    OutboxReply.FromInteractive(BuildListPayload(phone,
                        $"❌ Registro de vehículo cancelado.\n\n{nombre}, ¿qué deseas hacer?",
                        "📋 Ver opciones", "Opciones de vehículo", options)));
            }
            var cliente = !string.IsNullOrEmpty(session.ClienteId) ? await _clienteService.ObtenerCliente(session.ClienteId) : null;
            if (cliente != null)
            {
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec
                    {
                        NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO,
                        RemoveTempKeys = VehicleCreationTempKeys
                    },
                    OutboxReply.FromInteractive(BuildClientMenuPayload(phone, "❌ Registro de vehículo cancelado.\n\n¿Qué deseas hacer hoy?")));
            }
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Registro de vehículo cancelado."));
        }
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Por favor, responde *SÍ* para confirmar o *NO* para cancelar."));
    }

    private static DurableStepPlan BuildIniciarAsociacionVehiculoPlan(string phone, bool isInitialRegistration)
    {
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.ASOCIAR_VEHICULO_PATENTE,
                SetTempData = isInitialRegistration ? new Dictionary<string, string> { ["RegistroInicial"] = "true" } : null
            },
            BuildCancelablePromptReply(phone,
                "🔗 *Asociar vehículo existente*\n\n" +
                "Necesitarás:\n• La *patente* del vehículo\n• La *clave de asociación* que te proporcionó el dueño\n\n" +
                "📝 Por favor, ingresa la *patente* del vehículo:"));
    }

    private async Task<DurableStepPlan> BuildAsociarVehiculoPatentePlanAsync(string phone, WhatsAppSession session, string patente)
    {
        if (!EsPatenteValida(patente))
        {
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                "❌ La patente no es válida.\n\nLa patente debe:\n• Contener letras y números\n• Tener al menos 5 caracteres\n• Solo puede incluir letras, números, espacios y guiones\n\nEjemplos válidos: ABC123, AB 123 CD, AA-123-BB\n\nPor favor, inténtalo nuevamente:"));
        }

        var vehiculo = await _vehiculoService.ObtenerVehiculoPorPatente(patente);
        if (vehiculo != null && VehiculoService.EsHuerfanoReclamable(vehiculo))
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION,
                    SetTempData = new Dictionary<string, string>
                    {
                        ["AsociarVehiculoId"] = vehiculo.Id,
                        ["AsociarVehiculoPatente"] = patente,
                        ["AsociarVehiculoInfo"] = $"{vehiculo.Marca} {vehiculo.Modelo} - {vehiculo.Color}",
                        ["AsociarSinDueno"] = "true"
                    }
                },
                OutboxReply.FromText($"✅ El vehículo *{patente}* ya está registrado y no tiene dueño. ¿Confirmas vincularlo a tu cuenta? Responde *SÍ* o *NO*."));
        }

        if (vehiculo == null || vehiculo.Estado != "Activo")
        {
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                $"❌ No se encontró un vehículo activo con la patente *{patente}*.\n\nVerifica la patente e intenta nuevamente, o toca *❌ Cancelar*."));
        }

        if (string.IsNullOrEmpty(vehiculo.ClaveAsociacionHash))
        {
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone,
                $"⚠️ El vehículo con patente *{patente}* no tiene habilitada la asociación.\n\nEl dueño del vehículo debe solicitar una nueva clave de asociación.\n\nIngresa otra patente o toca *❌ Cancelar*."));
        }

        if (!EsRegistroInicial(session) && !string.IsNullOrEmpty(session.ClienteId))
        {
            var yaAsociado = vehiculo.ClienteId == session.ClienteId || (vehiculo.ClientesIds?.Contains(session.ClienteId) ?? false);
            if (yaAsociado)
                return new DurableStepPlan(null, BuildCancelablePromptReply(phone, $"⚠️ Ya estás asociado al vehículo *{patente}*.\n\nIngresa otra patente o toca *❌ Cancelar*."));
        }

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.ASOCIAR_VEHICULO_CLAVE,
                SetTempData = new Dictionary<string, string>
                {
                    ["AsociarSinDueno"] = "false",
                    ["AsociarVehiculoId"] = vehiculo.Id,
                    ["AsociarVehiculoPatente"] = patente,
                    ["AsociarVehiculoInfo"] = $"{vehiculo.Marca} {vehiculo.Modelo} - {vehiculo.Color}"
                }
            },
            BuildCancelablePromptReply(phone,
                $"✅ Vehículo encontrado:\n\n🚗 *{patente}*\n   {vehiculo.Marca} {vehiculo.Modelo} - {vehiculo.Color}\n\n🔑 Ahora, ingresa la *clave de asociación* (formato: XXXX-XXXX):"));
    }

    private async Task<DurableStepPlan> BuildAsociarVehiculoClavePlanAsync(string phone, WhatsAppSession session, string claveIngresada)
    {
        var vehiculoId = session.TemporaryData.GetValueOrDefault("AsociarVehiculoId", "");
        var vehiculoPatente = session.TemporaryData.GetValueOrDefault("AsociarVehiculoPatente", "");
        var vehiculoInfo = session.TemporaryData.GetValueOrDefault("AsociarVehiculoInfo", "");

        if (string.IsNullOrEmpty(vehiculoId))
        {
            return EsRegistroInicial(session)
                ? BuildRegistroConfirmacionPlan(phone, session, "SI")
                : await BuildMostrarMenuVehiculosPlanAsync(phone, session, "❌ Error: No se encontró información del vehículo.");
        }

        var vehiculo = await _vehiculoService.ObtenerVehiculo(vehiculoId);
        if (vehiculo == null)
        {
            return EsRegistroInicial(session)
                ? BuildRegistroConfirmacionPlan(phone, session, "SI")
                : await BuildMostrarMenuVehiculosPlanAsync(phone, session, "❌ Error: Vehículo no encontrado.");
        }

        if (!VehiculoService.ValidarClaveAsociacion(claveIngresada, vehiculo.ClaveAsociacionHash ?? ""))
            return new DurableStepPlan(null, BuildCancelablePromptReply(phone, "❌ La clave de asociación es incorrecta.\n\nVerifica la clave e intenta nuevamente, o toca *❌ Cancelar*:"));

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION,
                SetTempData = new Dictionary<string, string> { ["AsociarClaveHash"] = VehiculoService.HashClaveAsociacion(claveIngresada) }
            },
            OutboxReply.FromText($"✅ *Clave correcta*\n\nEstás a punto de asociarte al siguiente vehículo:\n\n🚗 *{vehiculoPatente}*\n   {vehiculoInfo}\n\n¿Confirmas la asociación?\n\nResponde *SÍ* para confirmar o *NO* para cancelar."));
    }

    private async Task<DurableStepPlan> BuildAsociarVehiculoConfirmacionFallbackPlanAsync(string phone, WhatsAppSession session, string upper)
    {
        if (upper is "SI" or "SÍ" or "S")
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error al asociar el vehículo. Por favor, intenta nuevamente."));
        if (upper is "NO" or "N")
        {
            if (EsRegistroInicial(session))
            {
                var nombre = session.TemporaryData.GetValueOrDefault("Nombre", "");
                var options = new List<(string, string, string)>
                {
                    ("crear_vehiculo", "🚗 Registrar nuevo vehículo", "Registra un vehículo propio"),
                    ("asociar_vehiculo", "🔗 Asociar vehículo existente", "Vincula un vehículo compartido")
                };
                return new DurableStepPlan(
                    new WhatsAppSessionService.SessionMutationSpec
                    {
                        NewState = WhatsAppFlowStates.REGISTRO_VEHICULO_OPCION,
                        RemoveTempKeys = VehicleAssociationTempKeys
                    },
                    OutboxReply.FromInteractive(BuildListPayload(phone,
                        $"❌ Asociación cancelada.\n\n{nombre}, ¿qué deseas hacer?",
                        "📋 Ver opciones", "Opciones de vehículo", options)));
            }
            var menuPlan = await BuildMostrarMenuVehiculosPlanAsync(phone, session, "❌ Asociación cancelada.");
            return menuPlan with
            {
                SessionMutation = new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = menuPlan.SessionMutation?.NewState,
                    RemoveTempKeys = VehicleAssociationTempKeys
                }
            };
        }
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Por favor, responde *SÍ* para confirmar o *NO* para cancelar."));
    }

    // ========== TURNOS DURABLE CONVERSATION PLANS ==========

    private async Task<DurableStepPlan> BuildMostrarMisTurnosPlanAsync(string phone, WhatsAppSession session)
    {
        if (string.IsNullOrWhiteSpace(session.ClienteId) || session.ClienteId.Contains('/'))
            return new DurableStepPlan(null, OutboxReply.FromText("❌ Error: No se pudo identificar tu usuario."));

        var turnos = _testTurnos != null
            ? await _testTurnos(session.ClienteId, DateTime.UtcNow)
            : await (_turnoConsulta ?? throw new InvalidOperationException("Consulta de turnos no disponible"))
                .ProximosDeCliente(session.ClienteId, DateTime.UtcNow);

        if (turnos.Count == 0)
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "📭 No tienes próximos turnos.")));
        }

        var visibles = turnos.Take(10).ToList();
        var docs = await CargarReferenciasTurnos(visibles);
        var bloques = visibles.Select(t => FormatearTurnoDetalle(t, docs));
        var mensaje = "📅 *Tus próximos turnos:*\n\n" + string.Join("\n\n", bloques) +
                      (turnos.Count > 10 ? "\n\nMostrando los primeros 10 turnos." : "");
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
            OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, mensaje)));
    }

    private async Task<DurableStepPlan> BuildIniciarCancelacionTurnoPlanAsync(string phone, WhatsAppSession session)
    {
        if (string.IsNullOrWhiteSpace(session.ClienteId) || session.ClienteId.Contains('/') ||
            string.IsNullOrEmpty(session.IncarnationId) || _turnoConsulta == null || _firestore == null)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ No se puede iniciar la cancelación. Reinicia la conversación."));

        var turnos = (await _turnoConsulta.ProximosDeCliente(session.ClienteId, DateTime.UtcNow))
            .Where(t => t.ClienteId == session.ClienteId && !string.IsNullOrWhiteSpace(t.Id) && !t.Id.Contains('/'))
            .Take(10).ToList();
        if (turnos.Count == 0)
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "📭 No tienes próximos turnos.")));

        var identificados = new List<(Turno Turno, string Identificador)>();
        foreach (var turno in turnos)
        {
            var identificador = await IdentificadorCancelacion(turno, session.ClienteId);
            if (identificador != null) identificados.Add((turno, identificador));
        }
        if (identificados.Count != turnos.Count || identificados.Select(x => x.Identificador).Distinct().Count() != identificados.Count)
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "⚠️ No se pueden distinguir tus turnos. Contacta al lavadero para cancelarlos.")));

        var choices = identificados.ToDictionary(_ => Guid.NewGuid().ToString("N"), x => x.Turno.Id);
        var rows = choices.Zip(identificados, (choice, item) => (choice.Key, Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(item.Turno.InicioUtc), item.Identificador)).ToList();
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_SELECCIONAR",
                Cancellation = new(null, null, null, choices)
            },
            OutboxReply.FromInteractive(BuildListPayload(phone, "Selecciona el turno que deseas cancelar:", "Ver turnos", "Tus turnos", rows)));
    }

    private async Task<DurableStepPlan> BuildSeleccionCancelacionPlanAsync(string phone, WhatsAppSession session, string input)
    {
        if (session.CancellationChoices == null || !session.CancellationChoices.TryGetValue(input, out var id) ||
            string.IsNullOrWhiteSpace(id) || id.Contains('/') || string.IsNullOrWhiteSpace(session.ClienteId))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

        var appointment = await _firestore!.Collection("turnos").Document(id).GetSnapshotAsync();
        if (!appointment.Exists || !appointment.UpdateTime.HasValue ||
            !appointment.TryGetValue<string>("ClienteId", out var owner) || owner != session.ClienteId ||
            !appointment.TryGetValue<string>("Estado", out var state) || state != "Pendiente" ||
            !appointment.TryGetValue<DateTime>("InicioUtc", out var start) ||
            !appointment.TryGetValue<DateTime>("FinUtc", out var end) || end <= start)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ El turno ya no está disponible. Intenta nuevamente."));

        var identificador = await IdentificadorCancelacion(appointment.ConvertTo<Turno>(), session.ClienteId);
        if (identificador == null)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ No se puede identificar el turno. Contacta al lavadero."));

        var token = Guid.NewGuid().ToString("N");
        var prompt = $"¿Confirmas la cancelación del turno del {Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(start)} hasta {Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(end)} ({identificador})?";
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_CONFIRMAR",
                Cancellation = new(token, id, appointment.UpdateTime, null)
            },
            OutboxReply.FromInteractive(BuildButtonsPayload(phone, prompt, [("confirmar_" + token, "Sí, cancelar"), ("rechazar_" + token, "No")])));
    }

    private DurableStepPlan BuildConfirmacionCancelacionFallbackPlan(string phone, WhatsAppSession session, string input)
    {
        if (string.IsNullOrEmpty(session.SelectionId) || string.IsNullOrEmpty(session.IncarnationId) ||
            string.IsNullOrEmpty(session.ClienteId) || string.IsNullOrEmpty(session.CancellationAppointmentId))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Confirmación inválida. Reinicia la conversación."));

        if (input == "rechazar_" + session.SelectionId)
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Cancellation = new(null, null, null, null)
                },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "No se canceló el turno.")));
        }
        if (input == "confirmar_" + session.SelectionId)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ No se pudo cancelar el turno. Intenta nuevamente."));

        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Confirmación inválida. Reinicia la conversación."));
    }

    private async Task<DurableStepPlan> BuildIniciarOfertasTurnoPlanAsync(string phone, WhatsAppSession session)
    {
        if (_firestore == null || string.IsNullOrWhiteSpace(session.ClienteId) || string.IsNullOrEmpty(session.IncarnationId))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ No se pueden consultar ofertas. Reinicia la conversación."));

        var offers = await new TurnoOfertaPersistence(_firestore).PendingForOwner(session.ClienteId, DateTime.UtcNow);
        if (offers.Count == 0)
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "📭 No tienes ofertas de adelanto pendientes.")));
        if (offers.Count > 10)
            return new DurableStepPlan(new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "⚠️ Tienes demasiadas ofertas para mostrar. Contacta al lavadero.")));

        var choices = offers.ToDictionary(_ => Guid.NewGuid().ToString("N"), x => x.Id);
        var rows = choices.Zip(offers, (choice, offer) => (choice.Key, Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(offer.Offer.ProposedUtc), "Oferta de adelanto")).ToList();
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_OFERTA_SELECCIONAR",
                Booking = new(null, null, null, choices)
            },
            OutboxReply.FromInteractive(BuildListPayload(phone, "Selecciona una oferta de adelanto.", "Ver ofertas", "Tus ofertas", rows)));
    }

    private async Task<DurableStepPlan> BuildSeleccionOfertaPlanAsync(WhatsAppSession session, string input)
    {
        if (_firestore == null || string.IsNullOrWhiteSpace(session.ClienteId) || session.BookingChoices == null ||
            !session.BookingChoices.TryGetValue(input, out var selected))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

        var offers = await new TurnoOfertaPersistence(_firestore).PendingForOwner(session.ClienteId, DateTime.UtcNow);
        if (!offers.Any(x => x.Id == selected))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ La oferta ya no está disponible. Intenta nuevamente."));

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_OFERTA_RESPUESTA",
                Booking = new(selected, null, null, null)
            },
            OutboxReply.FromText("¿Aceptas adelantar tu turno? Responde SI o NO."));
    }

    private async Task<DurableStepPlan> BuildIniciarReservaTurnoPlanAsync(string phone, WhatsAppSession session)
    {
        if (_firestore == null || string.IsNullOrWhiteSpace(session.ClienteId) ||
            session.ClienteId.Contains('/') || string.IsNullOrEmpty(session.IncarnationId))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ No se puede iniciar la reserva. Reinicia la conversación."));

        return await BuildPaginaVehiculosPlanAsync(phone, session, null);
    }

    private async Task<DurableStepPlan> BuildPaginaVehiculosPlanAsync(string phone, WhatsAppSession session, string? cursor)
    {
        var vehicles = _firestore!.Collection("vehiculos");
        var primary = vehicles.WhereEqualTo("ClienteId", session.ClienteId).OrderBy(FieldPath.DocumentId);
        var associated = vehicles.WhereArrayContains("ClientesIds", session.ClienteId).OrderBy(FieldPath.DocumentId);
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
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "📭 No tienes más vehículos activos disponibles para reservar.")));
        }
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_RESERVA_VEHICULO",
                Booking = new(null, null, null, choices)
            },
            OutboxReply.FromInteractive(BuildListPayload(phone, "Selecciona tu vehículo para reservar.", "Ver vehículos", "Tus vehículos", rows)));
    }

    private async Task<DurableStepPlan> BuildReservaVehiculoPlanAsync(string phone, WhatsAppSession session, string input)
    {
        if (_firestore == null || _turnoSelector == null || string.IsNullOrWhiteSpace(session.ClienteId) ||
            session.BookingChoices == null || !session.BookingChoices.TryGetValue(input, out var vehicleId) ||
            string.IsNullOrWhiteSpace(vehicleId) || vehicleId.Contains('/'))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

        if (input.StartsWith("page_", StringComparison.Ordinal))
            return await BuildPaginaVehiculosPlanAsync(phone, session, vehicleId);

        var vehicle = await _firestore.Collection("vehiculos").Document(vehicleId).GetSnapshotAsync();
        if (!vehicle.Exists || !vehicle.TryGetValue<string>("Estado", out var state) || state != "Activo" ||
            !((vehicle.TryGetValue<string>("ClienteId", out var owner) && owner == session.ClienteId) ||
              (vehicle.TryGetValue<List<string>>("ClientesIds", out var owners) && owners.Contains(session.ClienteId))) ||
            !vehicle.TryGetValue<string>("TipoVehiculo", out var type) || string.IsNullOrWhiteSpace(type))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ El vehículo ya no está disponible. Reinicia la conversación."));

        return BuildMostrarModalidadReservaPlan(phone, new BookingDraft(vehicleId, type, []));
    }

    private static DurableStepPlan BuildMostrarModalidadReservaPlan(string phone, BookingDraft draft, string? lead = null)
    {
        var serialized = JsonSerializer.Serialize(draft);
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
        if (!string.IsNullOrWhiteSpace(lead)) body = $"{lead}\n\n{body}";

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_RESERVA_MODALIDAD",
                Booking = new(null, serialized, null, null)
            },
            OutboxReply.FromInteractive(BuildButtonsPayload(phone, body, buttons)));
    }

    private async Task<DurableStepPlan> BuildReservaModalidadPlanAsync(string phone, WhatsAppSession session, string input)
    {
        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft == null)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

        var opcion = input.Trim().ToLowerInvariant();
        if (opcion == "mod_servicio" || opcion.Contains("servicio"))
            return await BuildPaginaCatalogoPlanAsync(phone, draft, "servicio", 0);
        if (opcion == "mod_paquete" || opcion.Contains("paquete"))
            return await BuildPaginaCatalogoPlanAsync(phone, draft, "paquete", 0);
        if ((opcion == "mod_continuar" || opcion.Contains("continuar")) && draft.Items.Count > 0)
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = "TURNO_RESERVA_FECHA",
                    Booking = new(null, JsonSerializer.Serialize(draft), null, null)
                },
                BuildCancelablePromptReply(phone, "Indica la fecha y hora deseadas en horario de Buenos Aires (DD/MM/AAAA HH:MM). La disponibilidad se verificará al reservar."));
        }
        if (opcion is "mod_cancelar" or "cancelar")
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Booking = new(null, null, null, null)
                },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "No se reservó un turno.")));
        }
        return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selecciona una de las opciones disponibles."));
    }

    private async Task<DurableStepPlan> BuildPaginaCatalogoPlanAsync(string phone, BookingDraft draft, string kind, int offset)
    {
        if (_firestore == null || _turnoSelector is not TurnoSelectorService selector ||
            (kind != "servicio" && kind != "paquete") || offset < 0)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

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
                var service = doc.ConvertTo<Servicio>();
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
                var package = doc.ConvertTo<PaqueteServicio>();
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
            return BuildMostrarModalidadReservaPlan(phone, draft, emptyMsg);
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
            choices.Add(token, JsonSerializer.Serialize(new { Kind = kind, item.Id }));
            rows.Add((token, title, item.Description));
        }
        if (offset + pageSize < validItems.Count)
        {
            var token = "page_" + Guid.NewGuid().ToString("N");
            choices.Add(token, JsonSerializer.Serialize(new { Kind = kind, Offset = offset + pageSize }));
            rows.Add((token, "Siguiente", "Más opciones"));
        }
        var backToken = "back_" + Guid.NewGuid().ToString("N");
        choices.Add(backToken, JsonSerializer.Serialize(new { Action = "back" }));
        rows.Add((backToken, "⬅️ Volver", "Volver al paso anterior"));

        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_RESERVA_SERVICIO",
                Booking = new(null, JsonSerializer.Serialize(draft), null, choices)
            },
            OutboxReply.FromInteractive(BuildListPayload(phone,
                kind == "paquete" ? "Selecciona un paquete de servicios:" : "Selecciona un servicio:",
                "Ver opciones", kind == "paquete" ? "Paquetes" : "Servicios", rows)));
    }

    private async Task<DurableStepPlan> BuildReservaServicioPlanAsync(string phone, WhatsAppSession session, string input)
    {
        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft == null)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

        var normalized = input.Trim().ToLowerInvariant();
        if (normalized is "volver" or "atras" or "atrás") return BuildMostrarModalidadReservaPlan(phone, draft);
        if (normalized is "mod_servicio" or "mod_paquete" or "mod_continuar" or "mod_cancelar" or "cancelar")
            return await BuildReservaModalidadPlanAsync(phone, session, normalized);

        if (session.BookingChoices == null || !session.BookingChoices.TryGetValue(input, out var selected))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));
        if (input.StartsWith("back_", StringComparison.Ordinal))
            return BuildMostrarModalidadReservaPlan(phone, draft);
        if (input.StartsWith("page_", StringComparison.Ordinal))
        {
            try
            {
                using var nav = JsonDocument.Parse(selected);
                return await BuildPaginaCatalogoPlanAsync(phone, draft,
                    nav.RootElement.GetProperty("Kind").GetString()!,
                    nav.RootElement.GetProperty("Offset").GetInt32());
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));
            }
        }

        if (_firestore == null || _turnoSelector is not TurnoSelectorService selector)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Catálogo no disponible."));

        string? kind, id;
        try
        {
            using var choice = JsonDocument.Parse(selected);
            kind = choice.RootElement.GetProperty("Kind").GetString();
            id = choice.RootElement.GetProperty("Id").GetString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));
        }
        if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || (kind != "servicio" && kind != "paquete"))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

        var usedIds = draft.Items.SelectMany(i => i.ServiceIds).ToHashSet(StringComparer.Ordinal);
        var usedTypes = draft.Items.SelectMany(i => i.ServiceTypes).Where(t => !string.IsNullOrWhiteSpace(t)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        BookingDraftItem? added = null;
        if (kind == "servicio")
        {
            var doc = await _firestore.Collection("servicios").Document(id).GetSnapshotAsync();
            if (doc.Exists)
            {
                var service = doc.ConvertTo<Servicio>();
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
                var package = doc.ConvertTo<PaqueteServicio>();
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
            return BuildMostrarModalidadReservaPlan(phone, draft, "⚠️ Esa opción ya no es compatible con tu selección actual (solo se permite un servicio por tipo).");

        return BuildMostrarModalidadReservaPlan(phone, draft with { Items = [.. draft.Items, added] });
    }

    private async Task<DurableStepPlan> BuildReservaFechaPlanAsync(string phone, WhatsAppSession session, string input)
    {
        var rawInput = input.Trim().ToLowerInvariant();
        if (rawInput == "cancelar")
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Booking = new(null, null, null, null)
                },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "No se reservó un turno.")));
        }

        if (!DateTime.TryParseExact(input, "dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var local) ||
            Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsInvalidTime(local) ||
            Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsAmbiguousTime(local))
        {
            return new DurableStepPlan(null, OutboxReply.FromText(
                "⚠️ Indica una fecha y hora válida en formato DD/MM/AAAA HH:MM, horario de Buenos Aires (o escribe *cancelar*)."));
        }

        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft == null || draft.Items.Count == 0)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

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
                    var draftJson = JsonSerializer.Serialize(draftWithDate);
                    if (ordenados.Count == 1)
                    {
                        var c = ordenados[0];
                        var vence = TimeZoneInfo.ConvertTimeFromUtc(c.ExpiresUtc, Firebase.Utils.TimeZoneHelper.ArgentinaZone).ToString("dd/MM/yyyy");
                        choices["cupon_si"] = JsonSerializer.Serialize(new { c.Id, c.Percentage });
                        choices["cupon_no"] = "none";
                        choices["cupon_cancelar"] = "cancel";
                        return new DurableStepPlan(
                            new WhatsAppSessionService.SessionMutationSpec
                            {
                                NewState = "TURNO_RESERVA_CUPON",
                                Booking = new(null, draftJson, null, choices)
                            },
                            OutboxReply.FromInteractive(BuildButtonsPayload(phone,
                                $"🎟️ Detectamos que tenés un cupón de descuento del *{c.Percentage:0.##}%* (vence el {vence}).\n\n¿Querés aplicarlo a este turno?",
                                [("cupon_si", "✅ Sí, aplicar"), ("cupon_no", "❌ No"), ("cupon_cancelar", "🚫 Cancelar")])));
                    }

                    var rows = new List<(string id, string title, string description)>();
                    foreach (var c in ordenados)
                    {
                        var vence = TimeZoneInfo.ConvertTimeFromUtc(c.ExpiresUtc, Firebase.Utils.TimeZoneHelper.ArgentinaZone).ToString("dd/MM/yyyy");
                        var token = Guid.NewGuid().ToString("N");
                        choices[token] = JsonSerializer.Serialize(new { c.Id, c.Percentage });
                        rows.Add((token, $"Cupón {c.Percentage:0.##}%", $"Vence el {vence}"));
                    }
                    choices["cupon_no"] = "none";
                    rows.Add(("cupon_no", "Sin cupón", "Continuar sin aplicar descuento"));
                    choices["cupon_cancelar"] = "cancel";
                    rows.Add(("cupon_cancelar", "🚫 Cancelar", "Cancelar reserva"));
                    return new DurableStepPlan(
                        new WhatsAppSessionService.SessionMutationSpec
                        {
                            NewState = "TURNO_RESERVA_CUPON",
                            Booking = new(null, draftJson, null, choices)
                        },
                        OutboxReply.FromInteractive(BuildListPayload(phone,
                            "🎟️ Detectamos cupones de descuento disponibles. ¿Querés aplicar alguno a este turno?",
                            "Ver cupones", "Tus cupones", rows)));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
            }
        }

        return BuildPedirAdelantoReservaPlan(phone, draftWithDate);
    }

    private static DurableStepPlan BuildPedirAdelantoReservaPlan(string phone, BookingDraft draft)
    {
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_RESERVA_ADELANTO",
                Booking = new(null, JsonSerializer.Serialize(draft), null, null)
            },
            OutboxReply.FromInteractive(BuildButtonsPayload(phone,
                "¿Aceptas que te ofrezcamos adelantar el turno si se libera uno antes?\n\nAl responder, verificaremos la disponibilidad y guardaremos tu turno.",
                [("si", "✅ Sí"), ("no", "❌ No"), ("cancelar", "🚫 Cancelar")])));
    }

    private DurableStepPlan BuildReservaCuponPlan(string phone, WhatsAppSession session, string input)
    {
        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft == null)
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));

        var normalized = input.Trim().ToLowerInvariant();
        if (normalized is "cupon_cancelar" or "cancelar")
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Booking = new(null, null, null, null)
                },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "No se reservó un turno.")));
        }
        if (normalized is "cupon_no" or "no")
            return BuildPedirAdelantoReservaPlan(phone, draft with { CuponId = null, CuponPorcentaje = null });

        var choiceKey = normalized is "si" or "sí" && session.BookingChoices?.ContainsKey("cupon_si") == true ? "cupon_si" : input;
        if (session.BookingChoices == null || !session.BookingChoices.TryGetValue(choiceKey, out var selected))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selecciona una de las opciones disponibles."));

        try
        {
            using var doc = JsonDocument.Parse(selected);
            var id = doc.RootElement.GetProperty("Id").GetString();
            var pct = doc.RootElement.GetProperty("Percentage").GetDouble();
            if (string.IsNullOrWhiteSpace(id) || id.Contains('/')) throw new InvalidOperationException();
            return BuildPedirAdelantoReservaPlan(phone, draft with { CuponId = id, CuponPorcentaje = pct });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selección inválida. Reinicia la conversación."));
        }
    }

    private Task<DurableStepPlan> BuildReservaCuponPlanAsync(string phone, WhatsAppSession session, string input)
        => Task.FromResult(BuildReservaCuponPlan(phone, session, input));

    private async Task<DurableStepPlan> BuildReservaAdelantoFallbackPlanAsync(string phone, WhatsAppSession session, string input)
    {
        var answer = input.Trim().ToLowerInvariant();
        if (answer == "cancelar")
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Booking = new(null, null, null, null)
                },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "No se reservó un turno.")));
        }
        if (answer is not ("si" or "sí" or "no"))
            return new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selecciona Sí, No o Cancelar."));

        var config = await _firestore!.Collection("configuracion").Document("system_config").GetSnapshotAsync();
        if (!config.Exists || !config.ToDictionary().TryGetValue("ToleranciaLlegadaTurnosMinutos", out var raw) ||
            raw is not long tolerance || tolerance < 0 || tolerance > 525600)
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone,
                    "⚠️ La reserva por WhatsApp no está disponible: no se pudo consultar la tolerancia. No se reservó un turno.")));
        }

        if (!TryParseBookingDraft(session.BookingRequest, out var draft) || draft == null || draft.Items.Count == 0 ||
            draft.InicioLocal is not { } local || local.Kind != DateTimeKind.Unspecified || local == default ||
            Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsInvalidTime(local) ||
            Firebase.Utils.TimeZoneHelper.ArgentinaZone.IsAmbiguousTime(local))
        {
            return new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "⚠️ Selección inválida. Reinicia la conversación.")));
        }

        var next = JsonSerializer.Serialize(new { draft.VehiculoId, draft.Items, InicioLocal = local, AceptaAdelanto = answer != "no" });
        return new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = "TURNO_RESERVA_BORRADOR",
                Booking = new(null, next, (int)tolerance, null)
            },
            OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone,
                $"La tolerancia de llegada configurada es de {tolerance} minutos. La liberación automática por ausencia no está habilitada. La reserva por WhatsApp no está disponible; no se verificó la disponibilidad y no se reservó un turno. Contacta al lavadero.")));
    }

    private Task<DurableStepPlan> BuildReservaConfirmarFallbackPlanAsync(string phone, WhatsAppSession session, string input)
    {
        var answer = input.Trim().ToLowerInvariant();
        if (answer is "no" or "cancelar")
        {
            return Task.FromResult(new DurableStepPlan(
                new WhatsAppSessionService.SessionMutationSpec
                {
                    NewState = WhatsAppFlowStates.MENU_TURNOS,
                    Booking = new(null, null, null, null)
                },
                OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone, "No se reservó un turno."))));
        }
        if (answer is not ("si" or "sí"))
            return Task.FromResult(new DurableStepPlan(null, OutboxReply.FromText("⚠️ Selecciona Sí, No o Cancelar.")));

        return Task.FromResult(new DurableStepPlan(
            new WhatsAppSessionService.SessionMutationSpec { NewState = WhatsAppFlowStates.MENU_TURNOS },
            OutboxReply.FromInteractive(BuildTurnosMenuPayload(phone,
                "⚠️ La liberación automática por ausencia no está habilitada. No se reservó un turno."))));
    }
}
