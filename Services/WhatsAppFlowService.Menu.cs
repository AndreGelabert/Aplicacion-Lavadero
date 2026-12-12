using Firebase.Models;
using Firebase.Models.WhatsApp;

namespace Firebase.Services;

/// <summary>
/// Parte del servicio de flujos que maneja el menú y consultas
/// </summary>
public partial class WhatsAppFlowService
{
    /// <summary>
    /// Maneja las opciones del menú de cliente autenticado
    /// </summary>
    private async Task HandleMenuClienteAutenticado(string phoneNumber, WhatsAppSession session, string input)
    {
        var opcion = input.Trim().ToLowerInvariant();

        if (opcion == "turnos" || opcion == "gestionar_turnos" || opcion == "gestionar turnos")
        {
            await MostrarMenuTurnos(phoneNumber, session);
        }
        else if (opcion == "ofertas_turno" || opcion == "ofertas turno")
        {
            await IniciarOfertasTurno(phoneNumber, session);
        }
        else if (opcion == "reservar_turno" || opcion == "reservar turno")
        {
            await IniciarReservaTurno(phoneNumber, session);
        }
        else if (opcion == "mis_turnos" || opcion == "mis turnos")
        {
            await MostrarMisTurnos(phoneNumber, session);
        }
        else if (opcion == "cancelar_turno" || opcion == "cancelar turno")
        {
            await IniciarCancelacionTurno(phoneNumber, session);
        }
        else if (opcion.Contains("vehiculo") || opcion == "vehiculos")
        {
            // Opción: Gestionar vehículos
            await MostrarMenuVehiculos(phoneNumber, session);
        }
        else if (opcion.Contains("datos") || opcion == "datos")
        {
            // Opción: Mis datos
            await MostrarDatosCliente(phoneNumber, session);
        }
        else if (opcion.Contains("sobre") || opcion == "sobre_nosotros")
        {
            // Opción: Sobre nosotros
            await MostrarSobreNosotros(phoneNumber);
        }
        else if (opcion.Contains("ayuda") || opcion == "ayuda")
        {
            // Opción: Ayuda
            await MostrarAyuda(phoneNumber);
        }
        else if (opcion == "menu" || opcion == "menú")
        {
            // Volver a mostrar el menú
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente != null)
            {
                await ShowClienteMenu(phoneNumber, cliente.Nombre);
            }
        }
        else
        {
            // Opción no reconocida
            await _whatsAppService.SendTextMessage(phoneNumber,
                "⚠️ Opción no reconocida.\n\n" +
                "Por favor, selecciona una de las opciones del menú o escribe *MENÚ* para verlas nuevamente.");
        }
    }

    private async Task IniciarCancelacionTurno(string phone, WhatsAppSession session)
    {
        if (string.IsNullOrWhiteSpace(session.ClienteId) || session.ClienteId.Contains('/') ||
            string.IsNullOrEmpty(session.IncarnationId) || _turnoConsulta == null || _firestore == null)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ No se puede iniciar la cancelación. Reinicia la conversación.");
            return;
        }
        var turnos = (await _turnoConsulta.ProximosDeCliente(session.ClienteId, DateTime.UtcNow))
            .Where(t => t.ClienteId == session.ClienteId && !string.IsNullOrWhiteSpace(t.Id) && !t.Id.Contains('/'))
            .Take(10).ToList();
        if (turnos.Count == 0)
        {
            await _whatsAppService.SendTextMessage(phone, "📭 No tienes próximos turnos.");
            await FinalizarConMenuTurnos(phone, session);
            return;
        }
        var identificados = new List<(Turno Turno, string Identificador)>();
        foreach (var turno in turnos)
        {
            var identificador = await IdentificadorCancelacion(turno, session.ClienteId);
            if (identificador != null) identificados.Add((turno, identificador));
        }
        if (identificados.Count != turnos.Count || identificados.Select(x => x.Identificador).Distinct().Count() != identificados.Count)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ No se pueden distinguir tus turnos. Contacta al lavadero para cancelarlos.");
            await FinalizarConMenuTurnos(phone, session);
            return;
        }
        var choices = identificados.ToDictionary(_ => Guid.NewGuid().ToString("N"), x => x.Turno.Id);
        if (!await _sessionService.TryCancellationTransition(phone, session, "TURNO_SELECCIONAR", null, null, choices))
        { await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente."); return; }
        var rows = choices.Zip(identificados, (choice, item) => (choice.Key, Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(item.Turno.InicioUtc), item.Identificador)).ToList();
        await _whatsAppService.SendListMessage(phone, "Selecciona el turno que deseas cancelar:", "Ver turnos", "Tus turnos", rows);
    }

    private async Task HandleSeleccionCancelacion(string phone, WhatsAppSession session, string input)
    {
        if (session.CancellationChoices == null || !session.CancellationChoices.TryGetValue(input, out var id) ||
            string.IsNullOrWhiteSpace(id) || id.Contains('/'))
        { await _whatsAppService.SendTextMessage(phone, "⚠️ Selección inválida. Reinicia la conversación."); return; }
        if (_firestore == null || string.IsNullOrWhiteSpace(session.ClienteId)) return;
        var appointment = await _firestore.Collection("turnos").Document(id).GetSnapshotAsync();
        if (!appointment.Exists || !appointment.UpdateTime.HasValue ||
            !appointment.TryGetValue<string>("ClienteId", out var owner) || owner != session.ClienteId ||
            !appointment.TryGetValue<string>("Estado", out var state) || state != "Pendiente" ||
            !appointment.TryGetValue<DateTime>("InicioUtc", out var start) ||
            !appointment.TryGetValue<DateTime>("FinUtc", out var end) || end <= start)
        { await _whatsAppService.SendTextMessage(phone, "⚠️ El turno ya no está disponible. Intenta nuevamente."); return; }
        var identificador = await IdentificadorCancelacion(appointment.ConvertTo<Turno>(), session.ClienteId);
        if (identificador == null)
        { await _whatsAppService.SendTextMessage(phone, "⚠️ No se puede identificar el turno. Contacta al lavadero."); return; }
        var token = Guid.NewGuid().ToString("N");
        if (!await _sessionService.TryCancellationTransition(phone, session, "TURNO_CONFIRMAR", token, id, null, appointment.UpdateTime))
        { await _whatsAppService.SendTextMessage(phone, "⚠️ La sesión cambió. Intenta nuevamente."); return; }
        await _whatsAppService.SendButtonMessage(phone, $"¿Confirmas la cancelación del turno del {Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(start)} hasta {Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(end)} ({identificador})?",

            new List<(string id, string title)> { ("confirmar_" + token, "Sí, cancelar"), ("rechazar_" + token, "No") });
    }

    private async Task<string?> IdentificadorCancelacion(Turno turno, string owner)
    {
        var id = turno.Vehiculos?.Count == 1 ? turno.Vehiculos[0]?.VehiculoId : null;
        if (!string.IsNullOrWhiteSpace(id) && !id.Contains('/'))
        {
            var vehicle = await _firestore!.Collection("vehiculos").Document(id).GetSnapshotAsync();
            if (vehicle.Exists &&
                ((vehicle.TryGetValue<string>("ClienteId", out var principal) && principal == owner) ||
                 (vehicle.TryGetValue<List<string>>("ClientesIds", out var owners) && owners.Contains(owner))) &&
                vehicle.TryGetValue<string>("Patente", out var plate) &&
                System.Text.RegularExpressions.Regex.IsMatch(plate, @"^[a-zA-Z0-9 -]{1,60}$"))
                return "Patente: " + plate;
        }
        // Only expose a bounded, persisted appointment identifier belonging to the session owner.
        return turno.ClienteId == owner && System.Text.RegularExpressions.Regex.IsMatch(turno.Id ?? "", @"^[a-zA-Z0-9_-]{1,60}$")
            ? "Turno: " + turno.Id : null;
    }

    private async Task HandleConfirmacionCancelacion(string phone, WhatsAppSession session, string input)
    {
        if (string.IsNullOrEmpty(session.SelectionId) || string.IsNullOrEmpty(session.IncarnationId) ||
            string.IsNullOrEmpty(session.ClienteId) || string.IsNullOrEmpty(session.CancellationAppointmentId))
        { await _whatsAppService.SendTextMessage(phone, "⚠️ Confirmación inválida. Reinicia la conversación."); return; }
        if (input == "rechazar_" + session.SelectionId)
        {
            if (await _sessionService.TryCancellationTransition(phone, session, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO, null, null, null))
            {
                await _whatsAppService.SendTextMessage(phone, "No se canceló el turno.");
                await FinalizarConMenuTurnos(phone, session);
            }
            return;
        }
        if (input != "confirmar_" + session.SelectionId || _firestore == null)
        { await _whatsAppService.SendTextMessage(phone, "⚠️ Confirmación inválida. Reinicia la conversación."); return; }
        try
        {
            await new TurnoService(_firestore).CancelarWhatsApp(session.CancellationAppointmentId, session.ClienteId, phone,
                session.IncarnationId, session.Revision, session.SelectionId);
            await _whatsAppService.SendTextMessage(phone, "✅ Tu turno fue cancelado.");
        }
        catch (InvalidOperationException)
        {
            await _whatsAppService.SendTextMessage(phone, "⚠️ No se pudo cancelar el turno. Intenta nuevamente.");
        }
    }

    /// <summary>
    /// Muestra el menú de gestión de vehículos
    /// </summary>
    private async Task MostrarMenuVehiculos(string phoneNumber, WhatsAppSession session)
    {
        try
        {
            if (string.IsNullOrEmpty(session.ClienteId))
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "❌ Error: No se pudo identificar tu usuario.");
                return;
            }

            var vehiculos = await _vehiculoService.ObtenerVehiculosPorCliente(session.ClienteId);
            var vehiculosActivos = vehiculos?.Where(v => v.Estado == "Activo").ToList();
            
            if (vehiculosActivos == null)
                vehiculosActivos = new List<Vehiculo>();

            // Mostrar lista de vehículos
            if (vehiculosActivos.Any())
            {
                var mensaje = "🚗 *Tus vehículos registrados:*\n\n";

                var index = 1;
                foreach (var vehiculo in vehiculosActivos)
                {
                    mensaje += $"{index}. *{vehiculo.Patente}*\n" +
                              $"   {vehiculo.Marca} {vehiculo.Modelo}\n" +
                              $"   {vehiculo.TipoVehiculo} - {vehiculo.Color}\n\n";
                    index++;
                }

                await _whatsAppService.SendTextMessage(phoneNumber, mensaje);
            }
            else
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "📭 No tienes vehículos registrados actualmente.");
            }

            await Task.Delay(500);

            // Mostrar opciones del submenú (usando lista para más opciones)
            var options = new List<(string id, string title, string description)>
            {
                ("agregar_vehiculo", "➕ Agregar nuevo", "Registrar un vehículo nuevo"),
                ("asociar_vehiculo", "🔗 Asociar existente", "Vincular vehículo con clave"),
                ("modificar_vehiculo", "✏️ Editar vehículo", "Modificar o eliminar"),
                ("menu_principal", "⬅️ Menú principal", "Volver al inicio")
            };

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_VEHICULOS);
            await _whatsAppService.SendListMessage(phoneNumber,
                "¿Qué deseas hacer?",
                "📋 Ver opciones",
                "Gestión de vehículos",
                options);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Vehicle menu failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Maneja las opciones del submenú de vehículos
    /// </summary>
    private async Task HandleMenuVehiculos(string phoneNumber, WhatsAppSession session, string input)
    {
        var opcion = input.Trim().ToLowerInvariant();

        if (opcion.Contains("agregar") || opcion == "agregar_vehiculo")
        {
            // Iniciar proceso de agregar vehículo nuevo
            await IniciarRegistroVehiculo(phoneNumber);
        }
        else if (opcion.Contains("asociar") || opcion == "asociar_vehiculo")
        {
            // Iniciar proceso de asociar vehículo existente
            await IniciarAsociacionVehiculo(phoneNumber);
        }
        else if (opcion.Contains("modificar") || opcion.Contains("editar") || opcion == "modificar_vehiculo")
        {
            // Mostrar lista de vehículos para modificar
            await MostrarVehiculosParaModificar(phoneNumber, session);
        }
        else if (opcion.Contains("menu") || opcion.Contains("principal") || opcion == "menu_principal")
        {
            // Volver al menú principal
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

    /// <summary>
    /// Muestra el submenú de gestión de turnos
    /// </summary>
    private async Task MostrarMenuTurnos(string phoneNumber, WhatsAppSession session)
    {
        try
        {
            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_TURNOS);

            var menu = CrearMenuTurnos();
            await _whatsAppService.SendListMessage(phoneNumber, menu.body, menu.button, menu.section, menu.options);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Turnos menu failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    internal async Task<bool> TryCompleteScopedTurnosMenu(string account, string sender, string eventId,
        string token, long generation, DateTime now, string incarnation, long revision)
    {
        var operation = PrepareTurnosMenu(sender, incarnation, revision, account, eventId, token, generation, now);
        return await _firestore!.RunTransactionAsync(async tx =>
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
            if (message.Type != "text") return false;
            var input = WhatsAppIncomingMessageText.Extract(message)?.Trim().ToLowerInvariant();
            if (input != "turnos" && input != "gestionar_turnos" && input != "gestionar turnos") return false;
            var plan = await operation.Read(tx);
            if (plan == null || plan.OriginalState != WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO) return false;
            plan.Stage(tx);
            return true;
        });
    }

    internal PreparedTurnosMenu PrepareTurnosMenu(string phone, string incarnation, long revision,
        string account, string eventId, string token, long generation, DateTime now)
        => PreparedTurnosMenu.Create(_firestore!, _sessionService, phone, incarnation, revision, account, eventId, token, generation, now);

    internal sealed class PreparedTurnosMenu
    {
        private readonly Google.Cloud.Firestore.FirestoreDb db;
        private readonly WhatsAppSessionService sessions;
        private readonly string phone, incarnation, account, eventId, token;
        private readonly long revision, generation;
        private readonly DateTime now;
        private readonly WhatsAppOutboxPersistence.PreparedInteractivePayload payload;

        private PreparedTurnosMenu(Google.Cloud.Firestore.FirestoreDb db, WhatsAppSessionService sessions,
            string phone, string incarnation, long revision, string account, string eventId, string token,
            long generation, DateTime now, WhatsAppOutboxPersistence.PreparedInteractivePayload payload)
        {
            this.db = db; this.sessions = sessions; this.phone = phone; this.incarnation = incarnation;
            this.revision = revision; this.account = account; this.eventId = eventId; this.token = token;
            this.generation = generation; this.now = now; this.payload = payload;
        }

        internal static PreparedTurnosMenu Create(Google.Cloud.Firestore.FirestoreDb db, WhatsAppSessionService sessions,
            string phone, string incarnation, long revision, string account, string eventId, string token, long generation, DateTime now)
        {
            var menu = CrearMenuTurnos();
            var payload = WhatsAppOutboxPersistence.PreparedInteractivePayload.List(new WhatsAppInteractiveMessage
            {
                To = PhoneNumberHelper.PrepareForMetaAPI(phone),
                Interactive = new WhatsAppInteractive
                {
                    Type = "list", Body = new WhatsAppInteractiveBody { Text = menu.body },
                    Action = new WhatsAppInteractiveAction { Button = menu.button, Sections = new() { new WhatsAppSection
                    {
                        Title = menu.section, Rows = menu.options.Take(10).Select(o => new WhatsAppRow
                        {
                            Id = o.id, Title = o.title.Length > 24 ? o.title[..24] : o.title,
                            Description = o.description.Length > 72 ? o.description[..72] : o.description
                        }).ToList()
                    } } }
                }
            });
            return new PreparedTurnosMenu(db, sessions, phone, incarnation, revision, account, eventId, token, generation, now, payload);
        }

        internal Task<Plan?> Read(Google.Cloud.Firestore.Transaction tx) => Plan.Read(this, tx);

        internal sealed class Plan
        {
            private readonly Google.Cloud.Firestore.Transaction transaction;
            private readonly WhatsAppSessionService sessions;
            private readonly WhatsAppSessionService.StateUpdate state;
            private readonly WhatsAppWebhookInbox.ScopedInteractiveResponseCompletion completion;
            private bool staged;
            internal string OriginalState => state.OriginalState;

            private Plan(Google.Cloud.Firestore.Transaction transaction, WhatsAppSessionService sessions,
                WhatsAppSessionService.StateUpdate state, WhatsAppWebhookInbox.ScopedInteractiveResponseCompletion completion)
                => (this.transaction, this.sessions, this.state, this.completion) = (transaction, sessions, state, completion);

            internal static async Task<Plan?> Read(PreparedTurnosMenu operation, Google.Cloud.Firestore.Transaction tx)
            {
                var state = await operation.sessions.ReadStateUpdate(tx, operation.phone, operation.incarnation, operation.revision, WhatsAppFlowStates.MENU_TURNOS);
                if (state == null) return null;
                var completion = await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(operation.db, tx, operation.account, operation.phone, operation.eventId, operation.token, operation.generation, operation.now, operation.payload);
                return completion == null ? null : new Plan(tx, operation.sessions, state, completion);
            }

            internal void Stage(Google.Cloud.Firestore.Transaction tx)
            {
                if (!ReferenceEquals(tx, transaction)) throw new InvalidOperationException("Transaction mismatch");
                if (staged) throw new InvalidOperationException("Menu already staged");
                sessions.StageStateUpdate(tx, state);
                WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, completion);
                staged = true;
            }
        }
    }

    private static (string body, string button, string section, List<(string id, string title, string description)> options) CrearMenuTurnos() =>
        ("📅 *Gestión de Turnos*\n\n¿Qué deseas hacer?", "📋 Ver opciones", "Opciones de turnos", new()
        {
            ("reservar_turno", "📅 Pedir turno", "Reservar un nuevo turno"),
            ("mis_turnos", "📋 Mis turnos", "Consultar próximos turnos agendados"),
            ("cancelar_turno", "❌ Cancelar turno", "Cancelar un turno pendiente"),
            ("ofertas_turno", "⚡ Ofertas de adelanto", "Consultar turnos más tempranos"),
            ("menu_principal", "🏠 Menú principal", "Volver al menú anterior")
        });

    /// <summary>
    /// Maneja las opciones del submenú de turnos
    /// </summary>
    private async Task HandleMenuTurnos(string phoneNumber, WhatsAppSession session, string input)
    {
        var opcion = input.Trim().ToLowerInvariant();

        if (opcion == "reservar_turno" || opcion == "reservar turno" || opcion.Contains("pedir") || opcion.Contains("reservar"))
        {
            await IniciarReservaTurno(phoneNumber, session);
        }
        else if (opcion == "mis_turnos" || opcion == "mis turnos" || opcion == "turnos" || opcion.Contains("proximos") || opcion.Contains("próximos"))
        {
            await MostrarMisTurnos(phoneNumber, session);
        }
        else if (opcion == "cancelar_turno" || opcion == "cancelar turno" || opcion.Contains("cancelar"))
        {
            await IniciarCancelacionTurno(phoneNumber, session);
        }
        else if (opcion == "ofertas_turno" || opcion == "ofertas_adelanto" || opcion.Contains("oferta") || opcion.Contains("adelanto"))
        {
            await IniciarOfertasTurno(phoneNumber, session);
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
                "⚠️ Opción no reconocida. Por favor, selecciona una de las opciones del menú de turnos o escribe *MENÚ* para volver.");
        }
    }

    /// <summary>
    /// Muestra los datos del cliente con opción de editar
    /// </summary>
    private async Task MostrarDatosCliente(string phoneNumber, WhatsAppSession session)
    {
        try
        {
            if (string.IsNullOrEmpty(session.ClienteId))
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "❌ Error: No se pudo identificar tu usuario.");
                return;
            }

            var cliente = await _clienteService.ObtenerCliente(session.ClienteId);

            if (cliente == null)
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "❌ Error: No se pudieron cargar tus datos.");
                return;
            }

            // Construir mensaje con los datos del cliente
            var mensaje = "👤 *Tus datos registrados:*\n\n" +
                         $"• Nombre: {cliente.Nombre}\n" +
                         $"• Apellido: {cliente.Apellido}\n" +
                         $"• Documento: {cliente.TipoDocumento} {cliente.NumeroDocumento}\n" +
                         $"• Teléfono: {cliente.Telefono}\n" +
                         $"• Email: {cliente.Email}\n" +
                         $"• Notificaciones: {DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail)}\n" +
                         $"• Vehículos: {cliente.VehiculosIds.Count}\n" +
                         $"• Estado: {cliente.Estado}\n\n" +
                         $"📝 Puedes editar tu nombre, apellido y email.";

            await _whatsAppService.SendTextMessage(phoneNumber, mensaje);

            await Task.Delay(500);

            // Mostrar opciones
            var buttons = new List<(string id, string title)>
            {
                ("editar_datos", "✏️ Editar datos"),
                ("menu_principal", "⬅️ Menú principal")
            };

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MOSTRAR_DATOS);
            await _whatsAppService.SendButtonMessage(phoneNumber,
                "¿Qué deseas hacer?",
                buttons);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client data display failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Muestra opciones para editar datos del cliente
    /// </summary>
    private async Task MostrarMenuEdicionDatos(string phoneNumber, WhatsAppSession session)
    {
        try
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId!);
            if (cliente == null) return;

            var mensaje = "✏️ *Editar mis datos*\n\n" +
                         $"Datos actuales:\n" +
                         $"• Nombre: {cliente.Nombre}\n" +
                         $"• Apellido: {cliente.Apellido}\n" +
                         $"• Email: {cliente.Email}\n" +
                         $"• Notificaciones: {DescribeNotificationPreference(cliente.PrefiereWhatsApp, cliente.PrefiereEmail)}\n\n" +
                         $"¿Qué dato deseas modificar?";

            await _whatsAppService.SendTextMessage(phoneNumber, mensaje);

            await Task.Delay(300);

            var options = new List<(string id, string title, string description)>
            {
                ("editar_nombre", "👤 Nombre", "Cambiar nombre"),
                ("editar_apellido", "👤 Apellido", "Cambiar apellido"),
                ("editar_email", "📧 Email", "Cambiar correo"),
                ("editar_preferencias", "📬 Notificaciones", "Elegir email, WhatsApp o ambos")
            };

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.EDITAR_DATOS_MENU);
            await _whatsAppService.SendListMessage(phoneNumber,
                "Selecciona una opción:",
                "📋 Ver opciones", "Editar datos", options);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client edit menu failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    private async Task FinalizarConMenuTurnos(string phoneNumber, WhatsAppSession session)
    {
        if (_sessionService == null) return;
        await Task.Delay(300);
        await MostrarMenuTurnos(phoneNumber, session);
    }

    private async Task MostrarMisTurnos(string phoneNumber, WhatsAppSession session)
    {
        if (string.IsNullOrWhiteSpace(session.ClienteId) || session.ClienteId.Contains('/'))
        {
            await _whatsAppService.SendTextMessage(phoneNumber, "❌ Error: No se pudo identificar tu usuario.");
            return;
        }

        var turnos = _testTurnos != null
            ? await _testTurnos(session.ClienteId, DateTime.UtcNow)
            : await (_turnoConsulta ?? throw new InvalidOperationException("Consulta de turnos no disponible"))
                .ProximosDeCliente(session.ClienteId, DateTime.UtcNow);

        if (turnos.Count == 0)
        {
            await _whatsAppService.SendTextMessage(phoneNumber, "📭 No tienes próximos turnos.");
            await FinalizarConMenuTurnos(phoneNumber, session);
            return;
        }

        var visibles = turnos.Take(10).ToList();
        var docs = await CargarReferenciasTurnos(visibles);
        var bloques = visibles.Select(t => FormatearTurnoDetalle(t, docs));
        var mensaje = "📅 *Tus próximos turnos:*\n\n" + string.Join("\n\n", bloques) +
            (turnos.Count > 10 ? "\n\nMostrando los primeros 10 turnos." : "");

        await _whatsAppService.SendTextMessage(phoneNumber, mensaje);
        await FinalizarConMenuTurnos(phoneNumber, session);
    }

    private async Task<Dictionary<string, Google.Cloud.Firestore.DocumentSnapshot>> CargarReferenciasTurnos(List<Turno> turnos)
    {
        var resultado = new Dictionary<string, Google.Cloud.Firestore.DocumentSnapshot>(StringComparer.Ordinal);
        if (_firestore == null) return resultado;

        var refs = new HashSet<Google.Cloud.Firestore.DocumentReference>();
        void Agregar(string coleccion, string? id)
        {
            if (!string.IsNullOrWhiteSpace(id) && !id.Contains('/'))
                refs.Add(_firestore.Collection(coleccion).Document(id));
        }

        foreach (var t in turnos)
        {
            foreach (var v in t.Vehiculos)
            {
                Agregar("vehiculos", v.VehiculoId);
                foreach (var s in v.Servicios)
                {
                    Agregar("servicios", s.ServicioId);
                    Agregar("paquetes_servicios", s.PaqueteId);
                }
            }
        }

        foreach (var lote in refs.Chunk(100))
        {
            foreach (var snap in await _firestore.GetAllSnapshotsAsync(lote))
                resultado[snap.Reference.Path] = snap;
        }
        return resultado;
    }

    private string FormatearTurnoDetalle(Turno t, Dictionary<string, Google.Cloud.Firestore.DocumentSnapshot> docs)
    {
        string? Campo(string coleccion, string? id, string campo)
        {
            if (_firestore == null || string.IsNullOrWhiteSpace(id) || id.Contains('/')) return null;
            var path = _firestore.Collection(coleccion).Document(id).Path;
            return docs.TryGetValue(path, out var snap) && snap.Exists &&
                   snap.TryGetValue<string>(campo, out var val) && !string.IsNullOrWhiteSpace(val)
                ? val.Trim()
                : null;
        }

        var inicio = Firebase.Utils.TimeZoneHelper.FormatearFechaHoraApp(t.InicioUtc);
        var horario = t.FinUtc > t.InicioUtc
            ? $"• *{inicio}* (hasta {TimeZoneInfo.ConvertTimeFromUtc(t.FinUtc, Firebase.Utils.TimeZoneHelper.ArgentinaZone):HH:mm})"
            : $"• *{inicio}*";

        var lines = new List<string> { horario };

        var v0 = t.Vehiculos.FirstOrDefault();
        var patente = !string.IsNullOrWhiteSpace(v0?.Patente) ? v0.Patente
            : !string.IsNullOrWhiteSpace(t.VehiculoPatente) ? t.VehiculoPatente
            : Campo("vehiculos", v0?.VehiculoId, "Patente");
        var tipo = !string.IsNullOrWhiteSpace(v0?.TipoVehiculo) ? v0.TipoVehiculo
            : !string.IsNullOrWhiteSpace(t.TipoVehiculo) ? t.TipoVehiculo
            : Campo("vehiculos", v0?.VehiculoId, "TipoVehiculo");
        var marca = Campo("vehiculos", v0?.VehiculoId, "Marca");
        var modelo = Campo("vehiculos", v0?.VehiculoId, "Modelo");
        var descModelo = string.Join(" ", new[] { marca, modelo }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var vehiculoTexto = string.Join(" - ", new[] { tipo, patente }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (!string.IsNullOrWhiteSpace(descModelo))
            vehiculoTexto = string.IsNullOrWhiteSpace(vehiculoTexto) ? descModelo : $"{vehiculoTexto} ({descModelo})";
        if (!string.IsNullOrWhiteSpace(vehiculoTexto))
            lines.Add($"  🚗 {vehiculoTexto}");

        var servicios = t.Vehiculos.SelectMany(v => v.Servicios).ToList();
        if (servicios.Count > 0)
        {
            var nombres = servicios.Select(s =>
            {
                var nombre = Campo("servicios", s.ServicioId, "Nombre") ?? s.ServicioId;
                var paquete = Campo("paquetes_servicios", s.PaqueteId, "Nombre");
                return !string.IsNullOrWhiteSpace(paquete) ? $"{nombre} ({paquete})" : nombre;
            });
            lines.Add($"  🧼 Servicios: {string.Join(", ", nombres)}");
        }

        if (t.PrecioAcordado > 0)
            lines.Add($"  💰 Total: ${t.PrecioAcordado.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("es-AR"))}");

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Muestra información "Sobre nosotros" del lavadero
    /// </summary>
    private async Task MostrarSobreNosotros(string phoneNumber)
    {
        var mensaje = await _lavaderoInfoService.ObtenerMensajeSobreNosotros();
        await _whatsAppService.SendTextMessage(phoneNumber, mensaje);

        await Task.Delay(1000);

        // Volver al menú principal
        var session = await _sessionService.GetOrCreateSession(phoneNumber);
        if (!string.IsNullOrEmpty(session.ClienteId))
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId);
            if (cliente != null)
            {
                await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
                await ShowClienteMenu(phoneNumber, cliente.Nombre);
            }
        }
    }

    /// <summary>
    /// Muestra ayuda al usuario con opción de hablar con personal
    /// </summary>
    private async Task MostrarAyuda(string phoneNumber)
    {
        var mensaje = "❓ *Ayuda - Comandos disponibles:*\n\n" +
                     "• *MENÚ* - Volver al menú principal\n" +
                     "• *REINICIAR* - Reiniciar la conversación\n\n" +
                     "¿Necesitas ayuda adicional?";

        await _whatsAppService.SendTextMessage(phoneNumber, mensaje);

        await Task.Delay(300);

        var buttons = new List<(string id, string title)>
        {
            ("hablar_personal", "👤 Hablar con personal"),
            ("menu_principal", "⬅️ Volver al menú")
        };

        await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MOSTRAR_DATOS);
        await _whatsAppService.SendButtonMessage(phoneNumber,
            "Selecciona una opción:",
            buttons);
    }

    /// <summary>
    /// Maneja la opción de hablar con el personal
    /// </summary>
    private async Task HablarConPersonal(string phoneNumber)
    {
        var nombreLavadero = await _lavaderoInfoService.ObtenerNombreLavadero();
        
        var mensaje = $"👤 *Solicitud de atención personal*\n\n" +
                     $"Hemos registrado tu solicitud de hablar con nuestro personal.\n\n" +
                     $"Un miembro del equipo de {nombreLavadero} se pondrá en contacto contigo a través de este WhatsApp lo antes posible.\n\n" +
                     $"Horario de atención: Lunes a Sábado\n\n" +
                     $"Mientras tanto, puedes seguir usando el menú automático. 😊";

        await _whatsAppService.SendTextMessage(phoneNumber, mensaje);

        await Task.Delay(1000);

        // Volver al menú principal
        var session = await _sessionService.GetOrCreateSession(phoneNumber);
        if (!string.IsNullOrEmpty(session.ClienteId))
        {
            var cliente = await _clienteService.ObtenerCliente(session.ClienteId);
            if (cliente != null)
            {
                await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO);
                await ShowClienteMenu(phoneNumber, cliente.Nombre);
            }
        }
    }
}
