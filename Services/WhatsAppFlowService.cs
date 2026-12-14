using Firebase.Models;
using Firebase.Models.WhatsApp;
using System.Text.RegularExpressions;

namespace Firebase.Services;

/// <summary>
/// Servicio que maneja la lógica de flujos conversacionales de WhatsApp
/// </summary>
public partial class WhatsAppFlowService
{
    private readonly WhatsAppSessionService _sessionService;
    private readonly MetaWhatsAppService _whatsAppService;
    private readonly ClienteService _clienteService;
    private readonly VehiculoService _vehiculoService;
    private readonly TipoDocumentoService _tipoDocumentoService;
    private readonly TipoVehiculoService _tipoVehiculoService;
    private readonly LavaderoInfoService _lavaderoInfoService;
    private readonly ICarQueryService _carQueryService;
    private readonly ILogger<WhatsAppFlowService> _logger;
    private readonly Func<string, Task<WhatsAppSession>>? _testSession;
    private readonly Func<string, DateTime, Task<List<Turno>>>? _testTurnos;
    private readonly ITurnoConsultaService? _turnoConsulta;
    private readonly ITurnoSelectorService? _turnoSelector;
    private readonly Google.Cloud.Firestore.FirestoreDb? _firestore;
    internal Func<bool> BookingSchedulerEnabled { get; set; } = () => false;
    internal TurnoWhatsAppBookingAdapter? BookingAdapter { get; set; }
    internal Func<Task>? AfterOfferSessionRead { get; set; }

    internal WhatsAppFlowService(MetaWhatsAppService meta, Func<string, Task<WhatsAppSession>> session,
        Func<string, DateTime, Task<List<Turno>>> turnos)
        : this(null!, meta, null!, null!, null!, null!, null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<WhatsAppFlowService>.Instance)
    {
        _testSession = session;
        _testTurnos = turnos;
    }

    public WhatsAppFlowService(
        WhatsAppSessionService sessionService,
        MetaWhatsAppService whatsAppService,
        ClienteService clienteService,
        VehiculoService vehiculoService,
        TipoDocumentoService tipoDocumentoService,
        TipoVehiculoService tipoVehiculoService,
        LavaderoInfoService lavaderoInfoService,
        ICarQueryService carQueryService,
        ILogger<WhatsAppFlowService> logger,
        ITurnoConsultaService? turnoConsulta = null,
        Google.Cloud.Firestore.FirestoreDb? firestore = null,
        ITurnoSelectorService? turnoSelector = null)
    {
        _turnoSelector = turnoSelector;
        _firestore = firestore;
        _turnoConsulta = turnoConsulta;
        _sessionService = sessionService;
        _whatsAppService = whatsAppService;
        _clienteService = clienteService;
        _vehiculoService = vehiculoService;
        _tipoDocumentoService = tipoDocumentoService;
        _tipoVehiculoService = tipoVehiculoService;
        _lavaderoInfoService = lavaderoInfoService;
        _carQueryService = carQueryService;
        _logger = logger;
    }

    /// <summary>
    /// Procesa un mensaje entrante y devuelve la respuesta
    /// </summary>
    public async Task ProcessMessage(string phoneNumber, string messageBody)
    {
        try
        {
            _logger.LogInformation("🔄 Procesando mensaje entrante (longitud: {MessageLength})", messageBody.Length);

            // Obtener o crear sesión
            var session = _testSession != null ? await _testSession(phoneNumber) : await _sessionService.GetOrCreateSession(phoneNumber);

            _logger.LogInformation("WhatsApp session loaded");

            // Si es respuesta directa a botón de oferta de adelanto
            if (messageBody.StartsWith("oferta_si_", StringComparison.OrdinalIgnoreCase) ||
                messageBody.StartsWith("oferta_no_", StringComparison.OrdinalIgnoreCase))
            {
                if (AfterOfferSessionRead != null) await AfterOfferSessionRead();
                await HandleRespuestaOfertaBoton(phoneNumber, session, messageBody);
                return;
            }

            // Si es el PRIMER mensaje (estado INICIO), verificar si el cliente ya existe
            if (session.CurrentState == WhatsAppFlowStates.INICIO)
            {
                await HandleInitialContact(phoneNumber, session);
                return;
            }

            // COMANDO ESPECIAL: Si el usuario escribe "INICIO" o "MENU", reiniciar al menú inicial
            if (IsMenuCommand(messageBody))
            {
                _logger.LogInformation("🔄 Usuario solicitó reinicio de sesión");
                
                // Reiniciar sesión
                await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.INICIO);
                
                // Procesar como primer contacto
                var freshSession = await _sessionService.GetOrCreateSession(phoneNumber);
                await HandleInitialContact(phoneNumber, freshSession);
                return;
            }

            // Procesar según el estado actual
            await ProcessByState(phoneNumber, session, messageBody);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("WhatsApp flow failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Maneja el primer contacto del usuario
    /// </summary>
    private async Task HandleInitialContact(string phoneNumber, WhatsAppSession session)
    {
        try
        {
            _logger.LogInformation("WhatsApp initial contact");
            
            // Buscar si ya existe un cliente con este teléfono
            var clienteExistente = await BuscarClientePorTelefono(phoneNumber);

            if (clienteExistente != null)
            {
                // ✅ CLIENTE REGISTRADO → Iniciar sesión automáticamente
                _logger.LogInformation("Existing client found");

                await _sessionService.AssociateClienteToSession(phoneNumber, clienteExistente.Id);

                var nombreLavadero = await _lavaderoInfoService.ObtenerNombreLavadero();
                
                await _whatsAppService.SendTextMessage(phoneNumber,
                    $"¡Hola {clienteExistente.Nombre}! 👋\n\n" +
                    $"Bienvenido de vuelta a {nombreLavadero} 🚗✨");

                await Task.Delay(500); // Pequeña pausa para mejor UX

                await ShowClienteMenu(phoneNumber, clienteExistente.Nombre);
            }
            else
            {
                // ❌ CLIENTE NO REGISTRADO → Iniciar proceso de registro
                _logger.LogInformation("📝 Cliente nuevo detectado, iniciando registro");

                var nombreLavadero = await _lavaderoInfoService.ObtenerNombreLavadero();

                await _whatsAppService.SendTextMessage(phoneNumber,
                    $"¡Hola! 👋 Bienvenido a {nombreLavadero} 🚗✨\n\n" +
                    "Veo que es tu primer contacto con nosotros.\n\n" +
                    "Para brindarte un mejor servicio, necesito registrarte. " +
                    "El proceso es rápido y sencillo. ¿Empezamos? 😊");

                await Task.Delay(800);

                // Iniciar proceso de registro
                await IniciarRegistroCliente(phoneNumber);
            }
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Initial contact failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Busca un cliente por número de teléfono
    /// </summary>
    private async Task<Cliente?> BuscarClientePorTelefono(string phoneNumber)
    {
        try
        {
            // phoneNumber viene de WhatsApp con código de país (ej: 5493751590586)
            // En la DB está sin código de país ni 9 (ej: 3751590586)
            
            var telefonoNormalizado = PhoneNumberHelper.NormalizePhoneNumber(phoneNumber);
            var telefonoSinCodigo = PhoneNumberHelper.RemoveCountryCode(telefonoNormalizado);
            
            _logger.LogInformation("Looking up WhatsApp client");

            // Obtener todos los clientes activos
            var clientes = await _clienteService.ObtenerClientes("", 1, 1000, "Nombre", "asc", new List<string> { "Activo" });

            // Buscar por teléfono usando el comparador mejorado
            var cliente = clientes.FirstOrDefault(c =>
            {
                var esIgual = PhoneNumberHelper.AreEqual(c.Telefono, phoneNumber);
                
                if (esIgual)
                {
                    _logger.LogInformation("WhatsApp client found");
                }
                
                return esIgual;
            });

            if (cliente == null)
            {
                _logger.LogInformation("WhatsApp client not found");
            }

            return cliente;
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client lookup failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Muestra el menú principal para clientes autenticados
    /// </summary>
    private async Task ShowClienteMenu(string phoneNumber, string nombreCliente)
    {
        // Como tenemos 4 opciones, usamos lista desplegable (WhatsApp permite máximo 3 botones)
        var options = new List<(string id, string title, string description)>
        {
            ("turnos", "📅 Gestionar turnos", "Reservar, consultar o cancelar turnos"),
            ("vehiculos", "🚗 Gestionar vehículos", "Agregar o modificar vehículos"),
            ("datos", "👤 Mis datos", "Ver o editar mi información"),
            ("sobre_nosotros", "ℹ️ Sobre nosotros", "Información del lavadero"),
            ("ayuda", "❓ Ayuda", "Comandos y contacto")
        };

        await _whatsAppService.SendListMessage(phoneNumber,
            $"¡Hola {nombreCliente}! 👋\n\n¿Qué deseas hacer hoy?",
            "📋 Ver menú",
            "Opciones disponibles",
            options);
    }

    /// <summary>
    /// Inicia el proceso de registro de cliente
    /// </summary>
    private async Task IniciarRegistroCliente(string phoneNumber)
    {
        try
        {
            // Obtener tipos de documento activos con su formato
            var tiposDocumento = await _tipoDocumentoService.ObtenerTiposDocumentoCompletos(incluirInactivos: false);

            if (tiposDocumento == null || !tiposDocumento.Any())
            {
                await _whatsAppService.SendTextMessage(phoneNumber,
                    "⚠️ Lo siento, hubo un problema al cargar los tipos de documento. " +
                    "Por favor, contacta al lavadero directamente.");
                return;
            }

            await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.REGISTRO_TIPO_DOCUMENTO);

            var options = tiposDocumento.Take(10).Select(tipo => (
                tipo.Nombre,
                tipo.Nombre,
                !string.IsNullOrWhiteSpace(tipo.Formato) ? $"Formato: {tipo.Formato}" : "Documento de identidad"
            )).ToList();

            await _whatsAppService.SendListMessage(phoneNumber,
                "📄 Primero, ¿qué tipo de documento tienes?",
                "Ver opciones",
                "Tipos de documento",
                options);
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("Client registration failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Procesa el mensaje según el estado actual de la sesión
    /// </summary>
    private async Task ProcessByState(string phoneNumber, WhatsAppSession session, string messageBody)
    {
        var state = session.CurrentState;

        try
        {
            switch (state)
            {
                // ========== FLUJO DE REGISTRO DE CLIENTE ==========
                case WhatsAppFlowStates.REGISTRO_TIPO_DOCUMENTO:
                    await HandleRegistroTipoDocumento(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.REGISTRO_NUM_DOCUMENTO:
                    await HandleRegistroNumDocumento(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.REGISTRO_NOMBRE:
                    await HandleRegistroNombre(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.REGISTRO_APELLIDO:
                    await HandleRegistroApellido(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.REGISTRO_EMAIL:
                    await HandleRegistroEmail(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.REGISTRO_PREFERENCIAS:
                    await HandleRegistroPreferencias(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.REGISTRO_CONFIRMACION:
                    await HandleRegistroConfirmacion(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.REGISTRO_VEHICULO_OPCION:
                    await HandleRegistroVehiculoOpcion(phoneNumber, session, messageBody);
                    break;

                // ========== MENÚ CLIENTE AUTENTICADO ==========
                case WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO:
                    await HandleMenuClienteAutenticado(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.MENU_TURNOS:
                    await HandleMenuTurnos(phoneNumber, session, messageBody);
                    break;

                case "TURNO_RESERVA_CONFIRMAR":
                    await HandleReservaConfirmar(phoneNumber, session, messageBody);
                    break;

                case "TURNO_RESERVA_FECHA":
                    await HandleReservaFecha(phoneNumber, session, messageBody);
                    break;

                case "TURNO_RESERVA_ADELANTO":
                    await HandleReservaAdelanto(phoneNumber, session, messageBody);
                    break;

                case "TURNO_RESERVA_CUPON":
                    await HandleReservaCupon(phoneNumber, session, messageBody);
                    break;

                case "TURNO_RESERVA_SERVICIO":
                    await HandleReservaServicio(phoneNumber, session, messageBody);
                    break;

                case "TURNO_RESERVA_MODALIDAD":
                    await HandleReservaModalidad(phoneNumber, session, messageBody);
                    break;

                case "TURNO_RESERVA_VEHICULO":
                    await HandleReservaVehiculo(phoneNumber, session, messageBody);
                    break;

                case "TURNO_OFERTA_RESPUESTA":
                    if (AfterOfferSessionRead != null) await AfterOfferSessionRead();
                    await HandleRespuestaOferta(phoneNumber, session, messageBody);
                    break;

                case "TURNO_OFERTA_SELECCIONAR":
                    await HandleSeleccionOferta(phoneNumber, session, messageBody);
                    break;

                case "TURNO_SELECCIONAR":
                    await HandleSeleccionCancelacion(phoneNumber, session, messageBody);
                    break;
                case "TURNO_CONFIRMAR":
                    await HandleConfirmacionCancelacion(phoneNumber, session, messageBody);
                    break;

                // ========== FLUJO DE AGREGAR VEHÍCULO ==========
                case WhatsAppFlowStates.VEHICULO_TIPO:
                    await HandleVehiculoTipo(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.VEHICULO_PATENTE:
                    await HandleVehiculoPatente(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.VEHICULO_MARCA:
                    await HandleVehiculoMarca(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.VEHICULO_MODELO:
                    await HandleVehiculoModelo(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.VEHICULO_MARCA_MANUAL:
                case WhatsAppFlowStates.VEHICULO_MODELO_MANUAL:
                    await HandleVehiculoManualConfirmation(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.VEHICULO_COLOR:
                    await HandleVehiculoColor(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.VEHICULO_CONFIRMACION:
                    await HandleVehiculoConfirmacion(phoneNumber, session, messageBody);
                    break;

                // ========== CONSULTAS Y GESTIÓN ==========
                case WhatsAppFlowStates.MOSTRAR_DATOS:
                    await HandleMostrarDatos(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.MENU_VEHICULOS:
                    await HandleMenuVehiculos(phoneNumber, session, messageBody);
                    break;

                // ========== EDICIÓN DE DATOS DEL CLIENTE ==========
                case WhatsAppFlowStates.EDITAR_DATOS_MENU:
                    await HandleMenuEdicionDatos(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.EDITAR_NOMBRE:
                    await HandleEditarNombre(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.EDITAR_APELLIDO:
                    await HandleEditarApellido(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.EDITAR_EMAIL:
                    await HandleEditarEmail(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.EDITAR_PREFERENCIAS:
                    await HandleEditarPreferencias(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.CONFIRMAR_EDICION:
                    await HandleConfirmarEdicion(phoneNumber, session, messageBody);
                    break;

                // ========== GESTIÓN DE VEHÍCULOS ==========
                case WhatsAppFlowStates.SELECCIONAR_VEHICULO_MODIFICAR:
                    await HandleSeleccionVehiculoModificar(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.MODIFICAR_VEHICULO_MENU:
                    await HandleMenuModificarVehiculo(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.MODIFICAR_VEHICULO_MODELO:
                    await HandleModificarVehiculoModelo(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.MODIFICAR_VEHICULO_COLOR:
                    await HandleModificarVehiculoColor(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.CONFIRMAR_ELIMINAR_VEHICULO:
                    await HandleConfirmarEliminarVehiculo(phoneNumber, session, messageBody);
                    break;

                // ========== ASOCIACIÓN DE VEHÍCULOS (MÚLTIPLES DUEÑOS) ==========
                case WhatsAppFlowStates.ASOCIAR_VEHICULO_PATENTE:
                    await HandleAsociarVehiculoPatente(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.ASOCIAR_VEHICULO_CLAVE:
                    await HandleAsociarVehiculoClave(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.ASOCIAR_VEHICULO_CONFIRMACION:
                    await HandleAsociarVehiculoConfirmacion(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.MOSTRAR_CLAVE_VEHICULO:
                    await HandleMostrarClaveVehiculo(phoneNumber, session, messageBody);
                    break;

                case WhatsAppFlowStates.CONFIRMAR_REGENERAR_CLAVE:
                    await HandleConfirmarRegenerarClave(phoneNumber, session, messageBody);
                    break;

                default:
                    _logger.LogWarning("Unknown WhatsApp session state");
                    await _sessionService.UpdateSessionState(phoneNumber, WhatsAppFlowStates.INICIO);
                    var resetSession = await _sessionService.GetOrCreateSession(phoneNumber);
                    await HandleInitialContact(phoneNumber, resetSession);
                    break;
            }
        }
        catch (Exception ex) when (ex is not WhatsAppOperationException)
        {
            _logger.LogError("WhatsApp state processing failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    // ========================================================================
    // MÉTODOS AUXILIARES DE VALIDACIÓN
    // ========================================================================

    internal static bool IsCancelCommand(string? input) =>
        (input ?? "").Trim().ToLowerInvariant() is "cancelar" or "cancelar_operacion" or "salir";

    internal static bool IsMenuCommand(string? input) =>
        (input ?? "").Trim().ToUpperInvariant() is "INICIO" or "MENU" or "MENÚ";

    private static bool HasControlOrOuterWhitespace(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return true;
        if (texto.Contains('\n') || texto.Contains('\r') || texto.Contains('\t')) return true;
        return false;
    }

    /// <summary>
    /// Valida nombres y apellidos: solo letras (con acentos, ñ, ü) y espacios simples entre palabras, mínimo 3 letras.
    /// </summary>
    internal static bool EsTextoValido(string texto)
    {
        if (HasControlOrOuterWhitespace(texto)) return false;
        var trimmed = texto.Trim();
        if (trimmed.Length > 80 || IsCancelCommand(trimmed) || IsMenuCommand(trimmed)) return false;
        if (!Regex.IsMatch(trimmed, @"^[a-zA-ZáéíóúÁÉÍÓÚüÜñÑ]+(?: [a-zA-ZáéíóúÁÉÍÓÚüÜñÑ]+)*$")) return false;
        return trimmed.Count(char.IsLetter) >= 3;
    }

    /// <summary>
    /// Valida color de vehículo: solo letras (con acentos, ñ, ü) y espacios simples entre palabras, mínimo 3 letras.
    /// </summary>
    internal static bool EsColorVehiculoValido(string texto)
    {
        if (HasControlOrOuterWhitespace(texto)) return false;
        var trimmed = texto.Trim();
        if (trimmed.Length > 40 || IsCancelCommand(trimmed) || IsMenuCommand(trimmed)) return false;
        if (!Regex.IsMatch(trimmed, @"^[a-zA-ZáéíóúÁÉÍÓÚüÜñÑ]+(?: [a-zA-ZáéíóúÁÉÍÓÚüÜñÑ]+)*$")) return false;
        return trimmed.Count(char.IsLetter) >= 3;
    }

    /// <summary>
    /// Valida marca de vehículo manual: alfanumérico con acentos, espacios simples o guiones; sin emojis ni símbolos raros.
    /// </summary>
    internal static bool EsMarcaVehiculoValida(string texto)
    {
        if (HasControlOrOuterWhitespace(texto)) return false;
        var trimmed = texto.Trim();
        if (trimmed.Length > 50 || IsCancelCommand(trimmed) || IsMenuCommand(trimmed)) return false;
        if (!Regex.IsMatch(trimmed, @"^[a-zA-ZáéíóúÁÉÍÓÚüÜñÑ0-9]+(?:[ -][a-zA-ZáéíóúÁÉÍÓÚüÜñÑ0-9]+)*$")) return false;
        return trimmed.Count(char.IsLetterOrDigit) >= 2;
    }

    /// <summary>
    /// Valida modelo de vehículo (alta manual y edición): alfanumérico con acentos, espacios simples, puntos o guiones; sin emojis ni símbolos raros.
    /// </summary>
    internal static bool EsModeloVehiculoValido(string texto)
    {
        if (HasControlOrOuterWhitespace(texto)) return false;
        var trimmed = texto.Trim();
        if (trimmed.Length > 60 || IsCancelCommand(trimmed) || IsMenuCommand(trimmed)) return false;
        if (!Regex.IsMatch(trimmed, @"^[a-zA-ZáéíóúÁÉÍÓÚüÜñÑ0-9]+(?:[ .-][a-zA-ZáéíóúÁÉÍÓÚüÜñÑ0-9]+)*$")) return false;
        return trimmed.Count(char.IsLetterOrDigit) >= 2;
    }

    /// <summary>
    /// Valida formato de email sin espacios ni emojis.
    /// </summary>
    internal static bool EsEmailValido(string email)
    {
        if (HasControlOrOuterWhitespace(email)) return false;
        var trimmed = email.Trim();
        if (trimmed.Any(char.IsWhiteSpace)) return false;
        return Regex.IsMatch(trimmed, @"^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]{3,}\.[a-zA-Z]{2,}$");
    }

    /// <summary>
    /// Valida que un texto solo contenga números
    /// </summary>
    private static bool EsNumeroValido(string texto)
    {
        return !string.IsNullOrEmpty(texto) && Regex.IsMatch(texto, @"^\d+$");
    }

    internal static bool EsDocumentoValido(string valor, string? formato)
    {
        if (string.IsNullOrWhiteSpace(valor) || valor.Any(char.IsWhiteSpace)) return false;
        if (!string.IsNullOrWhiteSpace(formato) && Regex.IsMatch(formato.Trim(), @"^[nl.\-]{3,}$"))
        {
            var pattern = new TipoDocumento { Id = "", Nombre = "", Formato = formato.Trim() }.ObtenerRegexPattern();
            return Regex.IsMatch(valor, pattern);
        }
        return EsNumeroValido(valor);
    }

    internal static string FormatearEjemploDocumento(string formato)
    {
        var sb = new System.Text.StringBuilder(formato.Length);
        var digitIndex = 1;
        var letterIndex = 0;
        foreach (var ch in formato)
        {
            if (ch == 'n')
            {
                sb.Append((char)('0' + (digitIndex % 10)));
                digitIndex++;
            }
            else if (ch == 'l')
            {
                sb.Append((char)('A' + (letterIndex % 26)));
                letterIndex++;
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    internal static string FormatearDescripcionFormatoDocumento(string? formato)
    {
        if (!string.IsNullOrWhiteSpace(formato) && Regex.IsMatch(formato.Trim(), @"^[nl.\-]{3,}$"))
        {
            var clean = formato.Trim();
            return $"formato {clean} (ej: {FormatearEjemploDocumento(clean)})";
        }
        return "solo números";
    }

    /// <summary>
    /// Valida formato de patente según el modelo.
    /// Debe contener letras y/o números, puede tener espacios y guiones.
    /// Mínimo 5 caracteres (ej: "ABC12" o "AB 123 CD")
    /// </summary>
    private bool EsPatenteValida(string patente)
    {
        // Debe cumplir el formato básico
        if (!Regex.IsMatch(patente, @"^[a-zA-Z0-9\s-]+$"))
            return false;
        
        // Remover espacios y guiones para contar caracteres alfanuméricos
        var soloAlfanumerico = Regex.Replace(patente, @"[\s-]", "");
        
        // Mínimo 5 caracteres alfanuméricos (patentes argentinas: viejas=6, nuevas=7)
        if (soloAlfanumerico.Length < 5)
            return false;
        
        // Debe contener al menos una letra Y al menos un número
        return Regex.IsMatch(soloAlfanumerico, @"[a-zA-Z]") && 
               Regex.IsMatch(soloAlfanumerico, @"\d");
    }
}
