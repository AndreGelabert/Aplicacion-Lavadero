using Firebase.Models;
using Firebase.Models.WhatsApp;

namespace Firebase.Services;

/// <summary>
/// Parte del servicio de flujos que maneja la edición de datos del cliente
/// </summary>
public partial class WhatsAppFlowService
{
    private static readonly string[] ClientEditTempKeys =
    [
        "nuevo_nombre", "nuevo_apellido", "nuevo_email",
        "nombre_anterior", "apellido_anterior", "email_anterior", "campo_editado"
    ];

    internal async Task<bool> TryCompleteScopedClientEdit(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync(async tx =>
        {
            var message = await ReadClaimedMessageAsync(_firestore, tx, account, sender, eventId, token, generation, now);
            if (message == null) return false;
            var answer = (WhatsAppIncomingMessageText.Extract(message) ?? "").Trim().ToUpperInvariant();
            if (answer is not ("SI" or "SÍ" or "S")) return false;
            var session = await _sessionService.ReadGuardedSessionMutation(tx, sender, incarnation, revision, null, now);
            if (session == null || session.OriginalState != WhatsAppFlowStates.CONFIRMAR_EDICION ||
                string.IsNullOrWhiteSpace(session.OriginalClientId)) return false;
            var clientSnap = await tx.GetSnapshotAsync(_firestore.Collection("clientes").Document(session.OriginalClientId));
            if (!clientSnap.Exists) return false;
            var cliente = clientSnap.ConvertTo<Cliente>();
            var campoEditado = session.Draft.GetValueOrDefault("campo_editado", "");
            string valorAnterior, valorNuevo;
            switch (campoEditado)
            {
                case "Nombre":
                    valorAnterior = cliente.Nombre;
                    valorNuevo = session.Draft.GetValueOrDefault("nuevo_nombre", "").Trim();
                    if (!EsTextoValido(valorNuevo)) return false;
                    cliente.Nombre = valorNuevo;
                    break;
                case "Apellido":
                    valorAnterior = cliente.Apellido;
                    valorNuevo = session.Draft.GetValueOrDefault("nuevo_apellido", "").Trim();
                    if (!EsTextoValido(valorNuevo)) return false;
                    cliente.Apellido = valorNuevo;
                    break;
                case "Email":
                    valorAnterior = cliente.Email;
                    valorNuevo = session.Draft.GetValueOrDefault("nuevo_email", "").Trim();
                    if (!EsEmailValido(valorNuevo)) return false;
                    cliente.Email = valorNuevo;
                    break;
                case "Preferencias":
                    valorAnterior = DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail);
                    cliente.NotificarPorWhatsApp = session.Draft.GetValueOrDefault("NotificarPorWhatsApp") == "true";
                    cliente.NotificarPorEmail = session.Draft.GetValueOrDefault("NotificarPorEmail") == "true";
                    cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
                    valorNuevo = DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail);
                    break;
                default:
                    return false;
            }
            var clientPlan = _clienteService.BindClientUpdate(tx, _clienteService.CreateClientUpdateInputs(cliente));
            var text = $"✅ *{campoEditado} actualizado correctamente*\n\n" +
                       $"{campoEditado} anterior: {valorAnterior}\n" +
                       $"{campoEditado} nuevo: {valorNuevo}\n\n" +
                       "Tus datos han sido actualizados exitosamente.\n\n¿Qué deseas hacer hoy?";
            var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                BuildClientMenuPayload(sender, text));
            if (completion == null) return false;
            _clienteService.StageClientUpdate(tx, clientPlan);
            _sessionService.StageGuardedSessionMutation(tx, session, new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO,
                RemoveTempKeys = ClientEditTempKeys
            });
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
            return true;
        }));
    }

    internal async Task<bool> TryCompleteScopedClientPreferencesEdit(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        return await TurnoService.RetryAborted(() => _firestore!.RunTransactionAsync(async tx =>
        {
            var message = await ReadClaimedMessageAsync(_firestore, tx, account, sender, eventId, token, generation, now);
            if (message == null) return false;
            var input = WhatsAppIncomingMessageText.Extract(message) ?? "";
            if (!TryParseNotificationPreference(input, out var whatsapp, out var email)) return false;
            var session = await _sessionService.ReadGuardedSessionMutation(tx, sender, incarnation, revision, null, now);
            if (session == null || session.OriginalState != WhatsAppFlowStates.EDITAR_PREFERENCIAS ||
                string.IsNullOrWhiteSpace(session.OriginalClientId)) return false;
            var clientSnap = await tx.GetSnapshotAsync(_firestore.Collection("clientes").Document(session.OriginalClientId));
            if (!clientSnap.Exists) return false;
            var cliente = clientSnap.ConvertTo<Cliente>();
            cliente.NotificarPorWhatsApp = whatsapp;
            cliente.NotificarPorEmail = email;
            cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
            var clientPlan = _clienteService.BindClientUpdate(tx, _clienteService.CreateClientUpdateInputs(cliente));
            var text = $"✅ Preferencias actualizadas: {DescribeNotificationPreference(whatsapp, email)}.\n\n¿Qué deseas hacer hoy?";
            var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                BuildClientMenuPayload(sender, text));
            if (completion == null) return false;
            _clienteService.StageClientUpdate(tx, clientPlan);
            _sessionService.StageGuardedSessionMutation(tx, session, new WhatsAppSessionService.SessionMutationSpec
            {
                NewState = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO
            });
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
            return true;
        }));
    }

    /// <summary>
    /// Maneja el menú de edición de datos
    /// </summary>
    private async Task HandleMenuEdicionDatos(string phoneNumber, WhatsAppSession session, string input)
    {
        var opcion = input.Trim().ToLowerInvariant();

        if (opcion.Contains("nombre") || opcion == "editar_nombre")
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "👤 *Cambiar nombre*\n\n" +
                "Ingresa tu nuevo nombre (solo letras):");

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.EDITAR_NOMBRE);
        }
        else if (opcion.Contains("apellido") || opcion == "editar_apellido")
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "👤 *Cambiar apellido*\n\n" +
                "Ingresa tu nuevo apellido (solo letras):");

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.EDITAR_APELLIDO);
        }
        else if (opcion.Contains("email") || opcion == "editar_email")
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "📧 *Cambiar email*\n\n" +
                "Ingresa tu nuevo correo electrónico:");

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.EDITAR_EMAIL);
        }
        else if (opcion.Contains("prefer") || opcion.Contains("notificacion") || opcion == "editar_preferencias")
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente == null)
            {
                await _whatsAppService.SendTextMessage(phoneNumber, "❌ No se pudieron cargar tus datos.");
                return;
            }
            await _whatsAppService.SendButtonMessage(phoneNumber,
                $"📬 Preferencias actuales: {DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail)}.\n\n" +
                "Elige tus métodos de notificación:",
                new List<(string, string)>
                {
                    ("notificacion_email", "📧 Solo email"),
                    ("notificacion_whatsapp", "💬 Solo WhatsApp"),
                    ("notificacion_ambos", "📧💬 Ambos")
                });
            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.EDITAR_PREFERENCIAS);
        }
        else
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú.");
        }
    }

    private async Task HandleEditarPreferencias(string phoneNumber, WhatsAppSession session, string input)
        {
            if (!TryParseNotificationPreference(input, out var whatsapp, out var email))
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "⚠️ Opción no válida. Elige solo email, solo WhatsApp o ambos.");
                return;
            }

            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente == null)
            {
                await _whatsAppService.SendTextMessage(phoneNumber, "❌ No se pudieron cargar tus datos.");
                return;
            }

            cliente.NotificarPorWhatsApp = whatsapp;
            cliente.NotificarPorEmail = email;
            cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
            await _clienteService.ActualizarCliente(cliente);
            await _whatsAppService.SendTextMessage(phoneNumber,
                $"✅ Preferencias actualizadas: {DescribeNotificationPreference(whatsapp, email)}.\n\n" +
                "Volviendo al menú principal...");
            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
            await ShowClienteMenu(phoneNumber, cliente.Nombre);
    }

    /// <summary>
    /// Maneja la edición del nombre
    /// </summary>
    private async Task HandleEditarNombre(string phoneNumber, WhatsAppSession session, string input)
    {
        var nuevoNombre = input.Trim();

        // Validar que solo contenga letras
        if (!EsTextoValido(nuevoNombre))
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ El nombre solo debe contener letras. Por favor, inténtalo nuevamente:");
            return;
        }

        try
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente == null)
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "❌ Error al obtener tus datos.");
                return;
            }

            // Guardar cambios temporales para confirmación
            await _sessionService.SaveTemporaryData(phoneNumber, "nuevo_nombre", nuevoNombre);
            await _sessionService.SaveTemporaryData(phoneNumber, "nombre_anterior", cliente.Nombre);
            await _sessionService.SaveTemporaryData(phoneNumber, "campo_editado", "Nombre");

            var mensaje = $"✅ *Confirmar cambio*\n\n" +
                         $"Nombre actual: {cliente.Nombre}\n" +
                         $"Nombre nuevo: {nuevoNombre}\n\n" +
                         $"¿Confirmas el cambio?\n\n" +
                         $"Responde *SÍ* para confirmar o *NO* para cancelar.";

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.CONFIRMAR_EDICION);
            await _whatsAppService.SendTextMessage(phoneNumber, mensaje);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client edit failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Maneja la edición del apellido
    /// </summary>
    private async Task HandleEditarApellido(string phoneNumber, WhatsAppSession session, string input)
    {
        var nuevoApellido = input.Trim();

        // Validar que solo contenga letras
        if (!EsTextoValido(nuevoApellido))
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ El apellido solo debe contener letras. Por favor, inténtalo nuevamente:");
            return;
        }

        try
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente == null)
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "❌ Error al obtener tus datos.");
                return;
            }

            // Guardar cambios temporales para confirmación
            await _sessionService.SaveTemporaryData(phoneNumber, "nuevo_apellido", nuevoApellido);
            await _sessionService.SaveTemporaryData(phoneNumber, "apellido_anterior", cliente.Apellido);
            await _sessionService.SaveTemporaryData(phoneNumber, "campo_editado", "Apellido");

            var mensaje = $"✅ *Confirmar cambio*\n\n" +
                         $"Apellido actual: {cliente.Apellido}\n" +
                         $"Apellido nuevo: {nuevoApellido}\n\n" +
                         $"¿Confirmas el cambio?\n\n" +
                         $"Responde *SÍ* para confirmar o *NO* para cancelar.";

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.CONFIRMAR_EDICION);
            await _whatsAppService.SendTextMessage(phoneNumber, mensaje);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client edit failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Maneja la edición del email
    /// </summary>
    private async Task HandleEditarEmail(string phoneNumber, WhatsAppSession session, string input)
    {
        var nuevoEmail = input.Trim();

        // Validar formato de email
        if (!EsEmailValido(nuevoEmail))
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ El formato del email no es válido. Por favor, inténtalo nuevamente:");
            return;
        }

        try
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente == null)
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "❌ Error al obtener tus datos.");
                return;
            }

            // Guardar cambios temporales para confirmación
            await _sessionService.SaveTemporaryData(phoneNumber, "nuevo_email", nuevoEmail);
            await _sessionService.SaveTemporaryData(phoneNumber, "email_anterior", cliente.Email);
            await _sessionService.SaveTemporaryData(phoneNumber, "campo_editado", "Email");

            var mensaje = $"✅ *Confirmar cambio*\n\n" +
                         $"Email actual: {cliente.Email}\n" +
                         $"Email nuevo: {nuevoEmail}\n\n" +
                         $"¿Confirmas el cambio?\n\n" +
                         $"Responde *SÍ* para confirmar o *NO* para cancelar.";

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.CONFIRMAR_EDICION);
            await _whatsAppService.SendTextMessage(phoneNumber, mensaje);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client edit failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Confirma y aplica los cambios en los datos del cliente
    /// </summary>
    private async Task HandleConfirmarEdicion(string phoneNumber, WhatsAppSession session, string input)
    {
        var respuesta = input.Trim().ToUpperInvariant();

        if (respuesta == "SI" || respuesta == "SÍ" || respuesta == "S")
        {
            await AplicarCambiosCliente(phoneNumber, session);
        }
        else if (respuesta == "NO" || respuesta == "N")
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ Cambios cancelados.\n\n" +
                "Tus datos no fueron modificados.\n\n" +
                "Volviendo al menú principal...");

            await Task.Delay(500);

            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente != null)
            {
                await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
                await ShowClienteMenu(phoneNumber, cliente.Nombre);
            }
        }
        else
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "⚠️ Por favor, responde *SÍ* para confirmar o *NO* para cancelar.");
        }
    }

    /// <summary>
    /// Aplica los cambios confirmados en los datos del cliente
    /// </summary>
    private async Task AplicarCambiosCliente(string phoneNumber, WhatsAppSession session)
    {
        try
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente == null)
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "❌ Error al obtener tus datos.");
                return;
            }

            var campoEditado = session.TemporaryData.GetValueOrDefault("campo_editado", "");
            string valorAnterior = "";
            string valorNuevo = "";

            // Aplicar cambios según el campo editado
            switch (campoEditado)
            {
                case "Nombre":
                    valorAnterior = cliente.Nombre;
                    valorNuevo = session.TemporaryData.GetValueOrDefault("nuevo_nombre", "");
                    cliente.Nombre = valorNuevo;
                    break;

                case "Apellido":
                    valorAnterior = cliente.Apellido;
                    valorNuevo = session.TemporaryData.GetValueOrDefault("nuevo_apellido", "");
                    cliente.Apellido = valorNuevo;
                    break;

                case "Email":
                    valorAnterior = cliente.Email;
                    valorNuevo = session.TemporaryData.GetValueOrDefault("nuevo_email", "");
                    cliente.Email = valorNuevo;
                    break;

                case "Preferencias":
                    valorAnterior = DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail);
                    cliente.NotificarPorWhatsApp = session.TemporaryData.GetValueOrDefault("NotificarPorWhatsApp") == "true";
                    cliente.NotificarPorEmail = session.TemporaryData.GetValueOrDefault("NotificarPorEmail") == "true";
                    cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
                    valorNuevo = DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail);
                    break;

                default:
                    await _whatsAppService.SendTextMessage(phoneNumber,
                        "❌ Error: Campo de edición no reconocido.");
                    return;
            }

            // Guardar cambios en la base de datos
            await _clienteService.ActualizarCliente(cliente);

            _logger.LogInformation("Client data updated");

            await _whatsAppService.SendTextMessage(phoneNumber,
                $"✅ *{campoEditado} actualizado correctamente*\n\n" +
                $"{campoEditado} anterior: {valorAnterior}\n" +
                $"{campoEditado} nuevo: {valorNuevo}\n\n" +
                $"Tus datos han sido actualizados exitosamente.\n\n" +
                $"Volviendo al menú principal...");

            // Limpiar datos temporales
            session.TemporaryData.Remove("nuevo_nombre");
            session.TemporaryData.Remove("nuevo_apellido");
            session.TemporaryData.Remove("nuevo_email");
            session.TemporaryData.Remove("nombre_anterior");
            session.TemporaryData.Remove("apellido_anterior");
            session.TemporaryData.Remove("email_anterior");
            session.TemporaryData.Remove("campo_editado");

            await Task.Delay(1000);

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
            await ShowClienteMenu(phoneNumber, cliente.Nombre);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client update failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Maneja la opción desde el estado MOSTRAR_DATOS
    /// </summary>
    private async Task HandleMostrarDatos(string phoneNumber, WhatsAppSession session, string input)
    {
        var opcion = input.Trim().ToLowerInvariant();

        if (opcion.Contains("editar") || opcion == "editar_datos")
        {
            await MostrarMenuEdicionDatos(phoneNumber, session);
        }
        else if (opcion.Contains("hablar") || opcion.Contains("personal") || opcion == "hablar_personal")
        {
            await HablarConPersonal(phoneNumber);
        }
        else if (opcion.Contains("menu") || opcion.Contains("principal") || opcion == "menu_principal")
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente != null)
            {
                await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
                await ShowClienteMenu(phoneNumber, cliente.Nombre);
            }
        }
        else
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú.");
        }
    }
}
