using Firebase.Models;
using Firebase.Models.WhatsApp;

namespace Firebase.Services;

/// <summary>
/// Parte del servicio de flujos que maneja el registro de clientes
/// </summary>
public partial class WhatsAppFlowService
{
    internal async Task<bool> TryCompleteScopedRegistration(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        var identity = _clienteService.AllocateRegistrationIdentity();
        var key = VehiculoService.GenerarClaveAsociacion();
        var hash = VehiculoService.HashClaveAsociacion(key);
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
            var answer = (WhatsAppIncomingMessageText.Extract(message) ?? "").Trim().ToUpperInvariant();
            if (answer != "SI" && answer != "SÍ" && answer != "S") return false;
            var session = await _sessionService.ReadRegistrationAssociation(tx, sender, incarnation, revision, identity.ClientId, now);
            if (session == null || session.OriginalState != WhatsAppFlowStates.VEHICULO_CONFIRMACION ||
                session.Draft.GetValueOrDefault("RegistroInicial", "") != "true") return false;
            var draft = session.Draft;
            var client = new Cliente
            {
                Id = "", TipoDocumento = draft.GetValueOrDefault("TipoDocumento", ""),
                NumeroDocumento = draft.GetValueOrDefault("NumeroDocumento", ""),
                Nombre = draft.GetValueOrDefault("Nombre", ""), Apellido = draft.GetValueOrDefault("Apellido", ""),
                Telefono = PhoneNumberHelper.RemoveCountryCode(sender), Email = draft.GetValueOrDefault("Email", ""),
                NotificarPorWhatsApp = draft.GetValueOrDefault("NotificarPorWhatsApp", "false") == "true",
                NotificarPorEmail = draft.GetValueOrDefault("NotificarPorEmail", "true") == "true",
                VehiculosIds = new List<string>(), Estado = "Activo"
            };
            var vehicle = new Vehiculo
            {
                Id = "", Patente = draft.GetValueOrDefault("VehiculoPatente", "").ToUpperInvariant(),
                TipoVehiculo = draft.GetValueOrDefault("VehiculoTipo", ""), Marca = draft.GetValueOrDefault("VehiculoMarca", ""),
                Modelo = draft.GetValueOrDefault("VehiculoModelo", ""), Color = draft.GetValueOrDefault("VehiculoColor", ""),
                ClienteId = client.Id, ClienteNombreCompleto = client.NombreCompleto,
                ClientesIds = new List<string> { client.Id }, ClaveAsociacionHash = hash, Estado = "Activo"
            };
            var proposal = VehicleCatalogueProposal.FromSession(draft);
            if (proposal != null) proposal.CreadaEn = now;
            var inputs = _clienteService.BindRegistrationIdentity(identity, client, new() {
                new ClienteService.VinculoWeb { Nuevo = vehicle, HuerfanoEsperadoId = draft.GetValueOrDefault("VehiculoHuerfanoEsperadoId", ""), Propuesta = proposal }
            });
            if (inputs == null) return false;
            var registration = await _clienteService.ReadRegistration(tx, inputs);
            if (registration == null) return false;
            var text = $"✅ ¡Registro completado con éxito, {client.Nombre}!\n\n" +
                "Bienvenido al Lavadero AutoClean 🚗✨\n\n" +
                $"🚗 Vehículo registrado:\n   {vehicle.Marca} {vehicle.Modelo}\n   Patente: {vehicle.Patente}\n\n" +
                $"🔑 *Clave de asociación:* `{key}`\n\n" +
                "⚠️ *Importante:* Guarda esta clave en un lugar seguro.\n" +
                "Con ella, otras personas podrán vincularse a este vehículo (ej: familiares, pareja, etc.).\n\n" +
                "Esta clave se muestra *solo esta vez*.\n\nYa puedes disfrutar de nuestros servicios 🎉\n\n¿Qué deseas hacer hoy?";
            var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                BuildClientMenuPayload(sender, text));
            if (completion == null) return false;
            registration.Stage(tx);
            _sessionService.StageRegistrationAssociation(tx, session);
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
            return true;
        }));
    }

    internal async Task<bool> TryCompleteScopedAssociatedRegistration(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        var identity = _clienteService.AllocateRegistrationIdentity();
        var key = VehiculoService.GenerarClaveAsociacion();
        var hash = VehiculoService.HashClaveAsociacion(key);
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
            var answer = (WhatsAppIncomingMessageText.Extract(message) ?? "").Trim().ToUpperInvariant();
            if (answer != "SI" && answer != "SÍ" && answer != "S") return false;
            var session = await _sessionService.ReadRegistrationAssociation(tx, sender, incarnation, revision, identity.ClientId, now);
            if (session == null || session.OriginalState != WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION ||
                session.Draft.GetValueOrDefault("RegistroInicial", "") != "true") return false;
            var draft = session.Draft;
            var client = new Cliente
            {
                Id = "", TipoDocumento = draft.GetValueOrDefault("TipoDocumento", ""),
                NumeroDocumento = draft.GetValueOrDefault("NumeroDocumento", ""),
                Nombre = draft.GetValueOrDefault("Nombre", ""), Apellido = draft.GetValueOrDefault("Apellido", ""),
                Telefono = PhoneNumberHelper.RemoveCountryCode(sender), Email = draft.GetValueOrDefault("Email", ""),
                NotificarPorWhatsApp = draft.GetValueOrDefault("NotificarPorWhatsApp", "false") == "true",
                NotificarPorEmail = draft.GetValueOrDefault("NotificarPorEmail", "true") == "true",
                VehiculosIds = new List<string>(), Estado = "Activo"
            };
            var orphan = draft.GetValueOrDefault("AsociarSinDueno") == "true";
            var vehicleId = draft.GetValueOrDefault("AsociarVehiculoId", "");
            var inputs = _clienteService.BindAssociatedRegistrationIdentity(identity, client, vehicleId,
                orphan ? hash : draft.GetValueOrDefault("AsociarClaveHash", ""), orphan);
            if (inputs == null) return false;
            var registration = await _clienteService.ReadAssociatedRegistration(tx, inputs);
            if (registration == null) return false;
            var vehicleSnapshot = await tx.GetSnapshotAsync(_firestore.Collection("vehiculos").Document(vehicleId));
            var vehicle = vehicleSnapshot.ConvertTo<Vehiculo>();
            var text = orphan ? $"🔑 *Clave de asociación:* `{key}`\nGuarda esta clave en un lugar seguro; se muestra solo esta vez.\n\n" : "";
            text += $"✅ ¡Registro completado con éxito, {client.Nombre}!\n\n" +
                "Bienvenido al Lavadero AutoClean 🚗✨\n\n" +
                $"🔗 Te has vinculado al vehículo:\n   {vehicle.Marca} {vehicle.Modelo} - {vehicle.Patente}\n\n" +
                "Ya puedes disfrutar de nuestros servicios 🎉\n\n¿Qué deseas hacer hoy?";
            var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(_firestore, tx, account, sender, eventId, token, generation, now,
                BuildClientMenuPayload(sender, text));
            if (completion == null) return false;
            _clienteService.StageAssociatedRegistration(tx, registration);
            _sessionService.StageRegistrationAssociation(tx, session);
            WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
            return true;
        }));
    }

    /// <summary>
    /// Maneja la selección del tipo de documento
    /// </summary>
    private async Task HandleRegistroTipoDocumento(string phoneNumber, WhatsAppSession session, string input)
    {
        var tipoDocumento = input.Trim();

        // Validar que el tipo de documento exista activo
        var tiposDocumento = await _tipoDocumentoService.ObtenerTiposDocumentoCompletos(incluirInactivos: false);
        var matched = tiposDocumento.FirstOrDefault(t =>
            t.Nombre.Equals(tipoDocumento, StringComparison.OrdinalIgnoreCase) ||
            Firebase.Utils.NombreCatalogoNormalizer.SonEquivalentes(t.Nombre, tipoDocumento));
        if (matched == null)
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ Tipo de documento no válido. Por favor, selecciona uno de la lista.");
            return;
        }

        // Guardar tipo de documento y su formato
        await _sessionService.SaveTemporaryData(phoneNumber, "TipoDocumento", matched.Nombre);
        await _sessionService.SaveTemporaryData(phoneNumber, "TipoDocumentoFormato", matched.Formato ?? "");
        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.REGISTRO_NUM_DOCUMENTO);

        await _whatsAppService.SendTextMessage(phoneNumber,
            $"✅ Tipo de documento: *{matched.Nombre}*\n\n" +
            $"📝 Ingresa tu número de documento ({FormatearDescripcionFormatoDocumento(matched.Formato)}):");
    }

    /// <summary>
    /// Maneja el ingreso del número de documento
    /// </summary>
    private async Task HandleRegistroNumDocumento(string phoneNumber, WhatsAppSession session, string input)
    {
        var numeroDocumento = input.Trim();
        var tipoDoc = session.TemporaryData.GetValueOrDefault("TipoDocumento", "");
        var formato = session.TemporaryData.GetValueOrDefault("TipoDocumentoFormato", "");
        if (string.IsNullOrWhiteSpace(formato) && !string.IsNullOrWhiteSpace(tipoDoc))
            formato = (await _tipoDocumentoService.ObtenerTipoDocumentoPorNombre(tipoDoc))?.Formato ?? "";
        var normalized = formato.Contains('l') ? numeroDocumento.ToUpperInvariant() : numeroDocumento;

        if (!EsDocumentoValido(normalized, formato))
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                $"❌ El número de documento no coincide con el formato de *{tipoDoc}*.\n\n" +
                $"Debe respetar: {FormatearDescripcionFormatoDocumento(formato)}\n\nPor favor, inténtalo nuevamente:");
            return;
        }

        // Verificar si ya existe un cliente con este documento
        var clienteExistente = await _clienteService.ObtenerClientePorDocumento(tipoDoc, normalized);

        if (clienteExistente != null)
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "⚠️ Ya existe un cliente registrado con este documento.\n\n" +
                "Por favor, contacta al lavadero si crees que esto es un error.");

            // Reiniciar sesión
            await _sessionService.ClearSession(phoneNumber);
            return;
        }

        // Guardar número de documento
        await _sessionService.SaveTemporaryData(phoneNumber, "NumeroDocumento", normalized);
        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.REGISTRO_NOMBRE);

        await _whatsAppService.SendTextMessage(phoneNumber,
            "✅ Perfecto!\n\n" +
            "👤 ¿Cuál es tu nombre? (mínimo 3 letras, solo letras y acentos; puedes escribir más de un nombre):");
    }

    /// <summary>
    /// Maneja el ingreso del nombre
    /// </summary>
    private async Task HandleRegistroNombre(string phoneNumber, WhatsAppSession session, string input)
    {
        var nombre = input.Trim();

        // Validar que solo contenga letras y tenga mínimo 3 caracteres
        if (!EsTextoValido(nombre))
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ El nombre debe contener al menos 3 letras (solo letras y espacios permitidos). Por favor, inténtalo nuevamente:");
            return;
        }

        // Guardar nombre
        await _sessionService.SaveTemporaryData(phoneNumber, "Nombre", nombre);
        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.REGISTRO_APELLIDO);

        await _whatsAppService.SendTextMessage(phoneNumber,
            $"✅ Hola {nombre}! 👋\n\n" +
            $"👤 Ahora, ¿cuál es tu apellido?");
    }

    /// <summary>
    /// Maneja el ingreso del apellido
    /// </summary>
    private async Task HandleRegistroApellido(string phoneNumber, WhatsAppSession session, string input)
    {
        var apellido = input.Trim();

        // Validar que solo contenga letras y tenga mínimo 3 caracteres
        if (!EsTextoValido(apellido))
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ El apellido debe contener al menos 3 letras (solo letras y espacios permitidos). Por favor, inténtalo nuevamente:");
            return;
        }

        // Guardar apellido
        await _sessionService.SaveTemporaryData(phoneNumber, "Apellido", apellido);
        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.REGISTRO_EMAIL);

        await _whatsAppService.SendTextMessage(phoneNumber,
            "✅ Genial!\n\n" +
            "📧 Por último, ingresa tu correo electrónico:");
    }

    /// <summary>
    /// Maneja el ingreso del email
    /// </summary>
    private async Task HandleRegistroEmail(string phoneNumber, WhatsAppSession session, string input)
    {
        var email = input.Trim();

        // Validar formato de email
        if (!EsEmailValido(email))
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ El formato del email no es válido.\n\n" +
                "El email debe tener:\n" +
                "• Al menos 3 caracteres después del @\n" +
                "• Un dominio válido (ej: .com, .ar)\n\n" +
                "Por favor, inténtalo nuevamente:");
            return;
        }

        // Guardar email en minúsculas (después de validar)
        await _sessionService.SaveTemporaryData(phoneNumber, "Email", email.ToLowerInvariant());
        await _sessionService.SaveTemporaryData(phoneNumber, "NotificarPorWhatsApp", "false");
        await _sessionService.SaveTemporaryData(phoneNumber, "NotificarPorEmail", "true");
        await MostrarOpcionesPreferenciasRegistro(phoneNumber);
    }

    private async Task MostrarOpcionesPreferenciasRegistro(string phoneNumber)
    {
        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.REGISTRO_PREFERENCIAS);
        await _whatsAppService.SendButtonMessage(phoneNumber,
            "📬 ¿Cómo prefieres recibir las notificaciones del lavado?\n\n" +
            "Email queda seleccionado por defecto. Puedes elegir otro método.",
            new List<(string, string)>
            {
                ("notificacion_email", "📧 Solo email"),
                ("notificacion_whatsapp", "💬 Solo WhatsApp"),
                ("notificacion_ambos", "📧💬 Ambos")
            });
    }

    private async Task HandleRegistroPreferencias(string phoneNumber, WhatsAppSession session, string input)
    {
        if (!TryParseNotificationPreference(input, out var whatsapp, out var email))
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "⚠️ Opción no válida. Elige solo email, solo WhatsApp o ambos.");
            return;
        }

        await _sessionService.SaveTemporaryData(phoneNumber, "NotificarPorWhatsApp", whatsapp ? "true" : "false");
        await _sessionService.SaveTemporaryData(phoneNumber, "NotificarPorEmail", email ? "true" : "false");
        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.REGISTRO_CONFIRMACION);

        // Mostrar resumen para confirmación
        var tipoDoc = session.TemporaryData.GetValueOrDefault("TipoDocumento", "");
        var numDoc = session.TemporaryData.GetValueOrDefault("NumeroDocumento", "");
        var nombre = session.TemporaryData.GetValueOrDefault("Nombre", "");
        var apellido = session.TemporaryData.GetValueOrDefault("Apellido", "");

        var resumen = $"📋 *Resumen de tus datos:*\n\n" +
                      $"• Tipo de documento: {tipoDoc}\n" +
                      $"• Número: {numDoc}\n" +
                      $"• Nombre: {nombre} {apellido}\n" +
                      $"• Teléfono: {phoneNumber}\n" +
                      $"• Email: {email}\n" +
                      $"• Notificaciones: {DescribeNotificationPreference(whatsapp, email)}\n\n" +
                      $"¿Los datos son correctos?\n\n" +
                      $"Responde *SÍ* para confirmar o *NO* para cancelar.";

        await _whatsAppService.SendTextMessage(phoneNumber, resumen);
    }

    private static bool TryParseNotificationPreference(string input, out bool whatsapp, out bool email)
    {
        var option = input.Trim().ToLowerInvariant();
        whatsapp = option is "notificacion_whatsapp" || option.Contains("whatsapp");
        email = option is "notificacion_email" || option.Contains("email") || option.Contains("correo");
        if (option is "notificacion_ambos" || option.Contains("ambos"))
            whatsapp = email = true;
        return (whatsapp || email) &&
            (option.Contains("notificacion_") || option.Contains("whatsapp") || option.Contains("email") ||
             option.Contains("correo") || option.Contains("ambos"));
    }

    private static string DescribeNotificationPreference(bool whatsapp, bool email) =>
        whatsapp && email ? "Email y WhatsApp" : whatsapp ? "Solo WhatsApp" : "Solo email";

    /// <summary>
    /// Maneja la confirmación del registro
    /// </summary>
    private async Task HandleRegistroConfirmacion(string phoneNumber, WhatsAppSession session, string input)
    {
        var respuesta = input.Trim().ToUpperInvariant();

        if (respuesta == "SI" || respuesta == "SÍ" || respuesta == "S")
        {
            // Marcar datos del cliente como confirmados (NO crear cliente aún)
            await _sessionService.SaveTemporaryData(phoneNumber, "ClienteDatosConfirmados", "true");
            
            // Mostrar opciones de vehículo
            await MostrarOpcionesVehiculoRegistro(phoneNumber, session);
        }
        else if (respuesta == "NO" || respuesta == "N")
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "❌ Registro cancelado.\n\n" +
                "Si deseas registrarte nuevamente, envía cualquier mensaje.");

            await _sessionService.ClearSession(phoneNumber);
        }
        else
        {
            await _whatsAppService.SendTextMessage(phoneNumber,
                "⚠️ Por favor, responde *SÍ* para confirmar o *NO* para cancelar.");
        }
    }

    /// <summary>
    /// Muestra las opciones de vehículo durante el proceso de registro inicial
    /// </summary>
    private async Task MostrarOpcionesVehiculoRegistro(string phoneNumber, WhatsAppSession session)
    {
        var nombre = session.TemporaryData.GetValueOrDefault("Nombre", "");
        
        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.REGISTRO_VEHICULO_OPCION);
        
        var options = new List<(string, string, string)>
        {
            ("crear_vehiculo", "🚗 Registrar nuevo vehículo", "Registra un vehículo propio"),
            ("asociar_vehiculo", "🔗 Asociar vehículo existente", "Vincula un vehículo compartido")
        };

        await _whatsAppService.SendListMessage(phoneNumber,
            $"✅ ¡Perfecto {nombre}!\n\n" +
            "Ahora necesitamos registrar al menos un vehículo.\n\n" +
            "¿Qué deseas hacer?",
            "📋 Ver opciones",
            "Opciones de vehículo",
            options);
    }

    /// <summary>
    /// Maneja la selección de opción de vehículo durante el registro inicial
    /// </summary>
    private async Task HandleRegistroVehiculoOpcion(string phoneNumber, WhatsAppSession session, string input)
    {
        var opcion = input.Trim().ToLowerInvariant();

        if (opcion == "crear_vehiculo" || opcion.Contains("nuevo") || opcion.Contains("registrar"))
        {
            // Iniciar proceso de registro de vehículo nuevo (flujo de registro inicial)
            await _sessionService.SaveTemporaryData(phoneNumber, "RegistroInicial", "true");
            await IniciarRegistroVehiculo(phoneNumber);
        }
        else if (opcion == "asociar_vehiculo" || opcion.Contains("asociar") || opcion.Contains("existente"))
        {
            // Iniciar proceso de asociación de vehículo existente (flujo de registro inicial)
            await _sessionService.SaveTemporaryData(phoneNumber, "RegistroInicial", "true");
            await IniciarAsociacionVehiculoRegistro(phoneNumber);
        }
        else
        {
            // Volver a mostrar opciones
            await MostrarOpcionesVehiculoRegistro(phoneNumber, session);
        }
    }

    /// <summary>
    /// Inicia el proceso de asociación de vehículo durante el registro inicial (sin cliente creado aún)
    /// </summary>
    private async Task IniciarAsociacionVehiculoRegistro(string phoneNumber)
    {
        await _whatsAppService.SendTextMessage(phoneNumber,
            "🔗 *Asociar vehículo existente*\n\n" +
            "Este proceso te permite vincularte a un vehículo que ya está registrado " +
            "en nuestro sistema (ej: vehículo familiar, de pareja, etc.).\n\n" +
            "Necesitarás:\n" +
            "• La *patente* del vehículo\n" +
            "• La *clave de asociación* que te proporcionó el dueño\n\n" +
            "📝 Por favor, ingresa la *patente* del vehículo:");

        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.ASOCIAR_VEHICULO_PATENTE);
    }

    /// <summary>
    /// Crea el cliente y vehículo juntos al finalizar el proceso de registro inicial.
    /// Esta operación realiza múltiples pasos en secuencia:
    /// 1. Crea el cliente en la base de datos
    /// 2. Asocia el cliente a la sesión de WhatsApp
    /// 3. Crea el vehículo con clave de asociación
    /// 4. Actualiza la lista de vehículos del cliente
    /// 
    /// Nota: En caso de error en cualquier paso, se limpia la sesión pero no se
    /// revierten los datos parciales. En un escenario de producción crítico,
    /// se debería considerar implementar transacciones o compensaciones.
    /// </summary>
    private async Task CrearClienteYVehiculoDesdeSession(string phoneNumber, WhatsAppSession session)
    {
        try
        {
            // phoneNumber viene con código de país (ej: 543751590586)
            // Guardamos SIN código de país en la DB (ej: 3751590586)
            var telefonoParaDB = PhoneNumberHelper.RemoveCountryCode(phoneNumber);
            
            _logger.LogInformation("💾 Creando cliente y vehículo:");
            
            // 1. Crear cliente primero
            var cliente = new Cliente
            {
                Id = "",
                TipoDocumento = session.TemporaryData.GetValueOrDefault("TipoDocumento", ""),
                NumeroDocumento = session.TemporaryData.GetValueOrDefault("NumeroDocumento", ""),
                Nombre = session.TemporaryData.GetValueOrDefault("Nombre", ""),
                Apellido = session.TemporaryData.GetValueOrDefault("Apellido", ""),
                Telefono = telefonoParaDB, // Guardar SIN código de país
                Email = session.TemporaryData.GetValueOrDefault("Email", ""),
                NotificarPorWhatsApp = session.TemporaryData.GetValueOrDefault("NotificarPorWhatsApp", "false") == "true",
                NotificarPorEmail = session.TemporaryData.GetValueOrDefault("NotificarPorEmail", "true") == "true",
                VehiculosIds = new List<string>(),
                Estado = "Activo"
            };

            // Client and vehicle are created atomically below, before associating the session.

            // 3. Crear vehículo
            var claveAsociacion = VehiculoService.GenerarClaveAsociacion();
            var claveHash = VehiculoService.HashClaveAsociacion(claveAsociacion);

            var vehiculo = new Vehiculo
            {
                Id = "",
                Patente = session.TemporaryData.GetValueOrDefault("VehiculoPatente", "").ToUpperInvariant(),
                TipoVehiculo = session.TemporaryData.GetValueOrDefault("VehiculoTipo", ""),
                Marca = session.TemporaryData.GetValueOrDefault("VehiculoMarca", ""),
                Modelo = session.TemporaryData.GetValueOrDefault("VehiculoModelo", ""),
                Color = session.TemporaryData.GetValueOrDefault("VehiculoColor", ""),
                ClienteId = cliente.Id,
                ClienteNombreCompleto = cliente.NombreCompleto,
                ClientesIds = new List<string> { cliente.Id },
                ClaveAsociacionHash = claveHash,
                Estado = "Activo"
            };

            if (!await _clienteService.GuardarClienteConVehiculos(cliente, true,
                new() { new ClienteService.VinculoWeb { Nuevo = vehiculo, HuerfanoEsperadoId = session.TemporaryData.GetValueOrDefault("VehiculoHuerfanoEsperadoId", ""), Propuesta = VehicleCatalogueProposal.FromSession(session.TemporaryData) } }, new(), new(), permitirReclamarHuerfano: true))
            {
                await _whatsAppService.SendTextMessage(phoneNumber, "⚠️ La patente ya está registrada. Busquemos el vehículo para asociarlo.");
                await HandleVehiculoPatente(phoneNumber, session, vehiculo.Patente);
                return;
            }
            await _sessionService.AssociateClienteToSession(phoneNumber, cliente.Id);

            _logger.LogInformation("Vehicle created");

            // 5. Limpiar datos temporales
            LimpiarDatosTemporalesRegistro(session);

            // 6. Enviar mensajes de éxito
            await _whatsAppService.SendTextMessage(phoneNumber,
                $"✅ ¡Registro completado con éxito, {cliente.Nombre}!\n\n" +
                $"Bienvenido al Lavadero AutoClean 🚗✨");

            await Task.Delay(1000);

            await _whatsAppService.SendTextMessage(phoneNumber,
                $"🚗 Vehículo registrado:\n" +
                $"   {vehiculo.Marca} {vehiculo.Modelo}\n" +
                $"   Patente: {vehiculo.Patente}\n\n" +
                $"🔑 *Clave de asociación:* `{claveAsociacion}`\n\n" +
                $"⚠️ *Importante:* Guarda esta clave en un lugar seguro.\n" +
                $"Con ella, otras personas podrán vincularse a este vehículo " +
                $"(ej: familiares, pareja, etc.).\n\n" +
                $"Esta clave se muestra *solo esta vez*.");

            await Task.Delay(1500);

            await _whatsAppService.SendTextMessage(phoneNumber,
                $"Ya puedes disfrutar de nuestros servicios 🎉");

            await Task.Delay(1000);

            // 7. Mostrar menú principal
            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
            await ShowClienteMenu(phoneNumber, cliente.Nombre);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client and vehicle registration failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Asocia un vehículo existente al nuevo cliente durante el registro inicial.
    /// Esta operación realiza múltiples pasos en secuencia:
    /// 1. Crea el cliente en la base de datos
    /// 2. Asocia el cliente a la sesión de WhatsApp
    /// 3. Asocia el cliente al vehículo existente
    /// 4. Actualiza la lista de vehículos del cliente
    /// 
    /// Nota: En caso de error en cualquier paso, se limpia la sesión pero no se
    /// revierten los datos parciales. En un escenario de producción crítico,
    /// se debería considerar implementar transacciones o compensaciones.
    /// </summary>
    private async Task CrearClienteYAsociarVehiculoDesdeSession(string phoneNumber, WhatsAppSession session, string vehiculoId)
    {
        try
        {
            var telefonoParaDB = PhoneNumberHelper.RemoveCountryCode(phoneNumber);
            
            _logger.LogInformation("💾 Creando cliente y asociando vehículo:");
            
            // 1. Crear cliente primero
            var cliente = new Cliente
            {
                Id = "",
                TipoDocumento = session.TemporaryData.GetValueOrDefault("TipoDocumento", ""),
                NumeroDocumento = session.TemporaryData.GetValueOrDefault("NumeroDocumento", ""),
                Nombre = session.TemporaryData.GetValueOrDefault("Nombre", ""),
                Apellido = session.TemporaryData.GetValueOrDefault("Apellido", ""),
                Telefono = telefonoParaDB,
                Email = session.TemporaryData.GetValueOrDefault("Email", ""),
                NotificarPorWhatsApp = session.TemporaryData.GetValueOrDefault("NotificarPorWhatsApp", "false") == "true",
                NotificarPorEmail = session.TemporaryData.GetValueOrDefault("NotificarPorEmail", "true") == "true",
                VehiculosIds = new List<string>(),
                Estado = "Activo"
            };

            var sinDueno = session.TemporaryData.GetValueOrDefault("AsociarSinDueno") == "true";
            var nuevaClave = sinDueno ? VehiculoService.GenerarClaveAsociacion() : "";
            var exitoso = await _clienteService.CrearClienteYVincular(cliente, vehiculoId,
                sinDueno ? VehiculoService.HashClaveAsociacion(nuevaClave) : session.TemporaryData.GetValueOrDefault("AsociarClaveHash", ""),
                sinDueno);
            if (!exitoso)
            {
                await _whatsAppService.SendTextMessage(phoneNumber, "❌ Error al asociar el vehículo. Por favor, intenta nuevamente.");
                return;
            }
            if (sinDueno)
                await _whatsAppService.SendTextMessage(phoneNumber, $"🔑 *Clave de asociación:* `{nuevaClave}`\nGuarda esta clave en un lugar seguro; se muestra solo esta vez.");
            await _sessionService.AssociateClienteToSession(phoneNumber, cliente.Id);

            var vehiculo = await _vehiculoService.ObtenerVehiculo(vehiculoId);
            var vehiculoInfo = vehiculo != null 
                ? $"{vehiculo.Marca} {vehiculo.Modelo} - {vehiculo.Patente}" 
                : "Vehículo asociado";

            _logger.LogInformation("Client linked to vehicle");

            // 5. Limpiar datos temporales
            LimpiarDatosTemporalesRegistro(session);

            // 6. Enviar mensajes de éxito
            await _whatsAppService.SendTextMessage(phoneNumber,
                $"✅ ¡Registro completado con éxito, {cliente.Nombre}!\n\n" +
                $"Bienvenido al Lavadero AutoClean 🚗✨\n\n" +
                $"🔗 Te has vinculado al vehículo:\n" +
                $"   {vehiculoInfo}\n\n" +
                $"Ya puedes disfrutar de nuestros servicios 🎉");

            await Task.Delay(1000);

            // 7. Mostrar menú principal
            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
            await ShowClienteMenu(phoneNumber, cliente.Nombre);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client and vehicle association failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Limpia los datos temporales del registro
    /// </summary>
    private void LimpiarDatosTemporalesRegistro(WhatsAppSession session)
    {
        // Datos del cliente
        session.TemporaryData.Remove("TipoDocumento");
        session.TemporaryData.Remove("NumeroDocumento");
        session.TemporaryData.Remove("Nombre");
        session.TemporaryData.Remove("Apellido");
        session.TemporaryData.Remove("Email");
        session.TemporaryData.Remove("NotificarPorWhatsApp");
        session.TemporaryData.Remove("NotificarPorEmail");
        session.TemporaryData.Remove("ClienteDatosConfirmados");
        session.TemporaryData.Remove("RegistroInicial");

        // Datos del vehículo
        session.TemporaryData.Remove("VehiculoPatente");
        session.TemporaryData.Remove("VehiculoHuerfanoEsperadoId");
        session.TemporaryData.Remove("VehiculoTipo");
        session.TemporaryData.Remove("VehiculoMarca");
        session.TemporaryData.Remove("VehiculoMarcaId");
        session.TemporaryData.Remove("VehiculoModelo");
        session.TemporaryData.Remove("VehiculoColor");
        session.TemporaryData.Remove("MarcasDisponibles");
        session.TemporaryData.Remove("ModelosDisponibles");
        session.TemporaryData.Remove("ColoresDisponibles");

        // Datos de asociación
        session.TemporaryData.Remove("AsociarVehiculoId");
        session.TemporaryData.Remove("AsociarVehiculoPatente");
        session.TemporaryData.Remove("AsociarVehiculoInfo");
    }
}
