using Firebase.Models.WhatsApp;
using Google.Cloud.Firestore;

namespace Firebase.Services;

/// <summary>
/// Servicio para gestionar sesiones de conversación de WhatsApp en Firestore
/// </summary>
public class WhatsAppSessionService
{
    private readonly FirestoreDb _firestore;
    private readonly ILogger<WhatsAppSessionService> _logger;
    private const string SESSIONS_COLLECTION = "whatsapp_sessions";
    internal Func<Task>? AfterMissingSessionRead { get; set; }
    internal Func<Task>? AfterCleanupSnapshot { get; set; }
    internal Func<DateTime> CleanupUtcNow { get; set; } = () => DateTime.UtcNow;

    public WhatsAppSessionService(
        FirestoreDb firestore,
        ILogger<WhatsAppSessionService> logger)
    {
        _firestore = firestore;
        _logger = logger;
    }

    /// <summary>
    /// Obtiene o crea una sesión para un número de teléfono
    /// </summary>
    public async Task<WhatsAppSession> GetOrCreateSession(string phoneNumber)
    {
        try
        {
            var docRef = _firestore.Collection(SESSIONS_COLLECTION).Document(phoneNumber);
            var snapshot = await docRef.GetSnapshotAsync();

            if (snapshot.Exists)
            {
                var session = snapshot.ConvertTo<WhatsAppSession>();
                _logger.LogInformation("WhatsApp session found");
                return session;
            }

            if (AfterMissingSessionRead != null) await AfterMissingSessionRead();
            // Recheck inside the transaction: another writer may have created the session.
            return await _firestore.RunTransactionAsync(async transaction =>
            {
                var current = await transaction.GetSnapshotAsync(docRef);
                if (current.Exists)
                    return current.ConvertTo<WhatsAppSession>();

                var newSession = CreateSession(phoneNumber);
                transaction.Create(docRef, newSession);
                return newSession;
            });
        }
        catch (Exception ex)
        {
            _logger.LogError("WhatsApp session lookup failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    private static WhatsAppSession CreateSession(string phoneNumber) => new()
    {
        Id = phoneNumber,
        ClienteId = null,
        CurrentState = WhatsAppFlowStates.INICIO,
        TemporaryData = new Dictionary<string, string>(),
        LastInteraction = DateTime.UtcNow,
        CreatedAt = DateTime.UtcNow,
        IncarnationId = Guid.NewGuid().ToString("N")
    };

    // These primitives are isolated; legacy writers and flow callers remain unsafe until migrated.
    internal async Task<bool> TryUpdateState(string phone, string incarnation, long revision, string state)
    {
        if (string.IsNullOrWhiteSpace(incarnation) || revision < 0 || revision == long.MaxValue) return false;
        return await _firestore.RunTransactionAsync(async tx => {
            var prepared = await ReadStateUpdate(tx, phone, incarnation, revision, state);
            if (prepared == null) return false;
            StageStateUpdate(tx, prepared);
            return true;
        });
    }

    internal class StateUpdate
    {
        private readonly Transaction transaction;
        private readonly DocumentReference reference;
        private readonly string state;
        private readonly long revision;
        private readonly DateTime? interactionTime;
        internal string OriginalState { get; }
        private bool staged;
        protected StateUpdate(Transaction transaction, DocumentReference reference, string state, long revision,
            DateTime? interactionTime, string originalState)
        {
            (this.transaction, this.reference, this.state, this.revision, this.interactionTime, OriginalState) =
                (transaction, reference, state, revision, interactionTime, originalState);
        }

        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(tx, transaction)) throw new InvalidOperationException("Transaction mismatch");
            if (staged) throw new InvalidOperationException("Transition already staged");
            tx.Update(reference, new Dictionary<string, object> {
                ["CurrentState"] = state, ["Revision"] = revision + 1, ["LastInteraction"] = interactionTime ?? DateTime.UtcNow });
            staged = true;
        }

        internal static async Task<StateUpdate?> Read(WhatsAppSessionService service, Transaction tx, string phone,
            string incarnation, long revision, string state, DateTime? interactionTime = null, bool guarded = false)
        {
            if (interactionTime.HasValue && interactionTime.Value.Kind != DateTimeKind.Utc)
                throw new ArgumentException("Invalid interaction time.", nameof(interactionTime));
            if (string.IsNullOrWhiteSpace(incarnation) || revision < 0 || revision == long.MaxValue) return null;
            var reference = service._firestore.Collection(SESSIONS_COLLECTION).Document(phone);
            var snapshot = await tx.GetSnapshotAsync(reference);
            if (!snapshot.Exists) return null;
            var data = snapshot.ToDictionary();
            if (!data.TryGetValue("Id", out var id) || !Equals(id, phone) ||
                !data.TryGetValue("IncarnationId", out var storedIncarnation) || !Equals(storedIncarnation, incarnation) ||
                !data.TryGetValue("Revision", out var storedRevision) || !Equals(storedRevision, revision)) return null;
            var session = snapshot.ConvertTo<WhatsAppSession>();
            return guarded
                ? new GuardedStateUpdate(tx, reference, state, revision, interactionTime, session)
                : new StateUpdate(tx, reference, state, revision, interactionTime, session.CurrentState);
        }
    }

    internal sealed class GuardedStateUpdate : StateUpdate
    {
        internal string? OriginalClientId { get; }
        internal IReadOnlyDictionary<string, string> Draft { get; }
        internal GuardedStateUpdate(Transaction transaction, DocumentReference reference, string state, long revision,
            DateTime? interactionTime, WhatsAppSession session)
            : base(transaction, reference, state, revision, interactionTime, session.CurrentState)
        {
            OriginalClientId = session.ClienteId;
            Draft = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(session.TemporaryData));
        }
    }

    internal Task<StateUpdate?> ReadStateUpdate(Transaction tx, string phone, string incarnation, long revision, string state) =>
        StateUpdate.Read(this, tx, phone, incarnation, revision, state);

    internal async Task<StateUpdate?> ReadGuardedStateUpdate(Transaction tx, string phone, string incarnation, long revision, string state, DateTime now) =>
        await StateUpdate.Read(this, tx, phone, incarnation, revision, state, now, guarded: true);

    internal void StageStateUpdate(Transaction tx, StateUpdate prepared) => prepared.Stage(tx);

    internal sealed record BookingMutation(
        string? SelectionId,
        string? BookingRequest,
        int? BookingTolerance,
        Dictionary<string, string>? BookingChoices);

    internal sealed record CancellationMutation(
        string? SelectionId,
        string? AppointmentId,
        Timestamp? AppointmentVersion,
        Dictionary<string, string>? Choices);

    internal sealed class SessionMutationSpec
    {
        public string? NewState { get; init; }
        public string? NewClientId { get; init; }
        public IReadOnlyDictionary<string, string>? SetTempData { get; init; }
        public IEnumerable<string>? RemoveTempKeys { get; init; }
        public BookingMutation? Booking { get; init; }
        public CancellationMutation? Cancellation { get; init; }
        public bool DeleteSession { get; init; }
    }

    internal sealed class GuardedSessionMutation
    {
        private readonly Transaction transaction;
        private readonly DocumentReference reference;
        private readonly string phone;
        private readonly bool exists;
        private readonly string incarnationId;
        private readonly long revision;
        private readonly DateTime now;
        private bool staged;

        internal WhatsAppSession Snapshot { get; }
        internal string OriginalState => Snapshot.CurrentState;
        internal string? OriginalClientId => Snapshot.ClienteId;
        internal IReadOnlyDictionary<string, string> Draft { get; }

        private GuardedSessionMutation(Transaction transaction, DocumentReference reference, string phone,
            bool exists, string incarnationId, long revision, DateTime now, WhatsAppSession snapshot)
        {
            this.transaction = transaction;
            this.reference = reference;
            this.phone = phone;
            this.exists = exists;
            this.incarnationId = incarnationId;
            this.revision = revision;
            this.now = now;
            Snapshot = snapshot;
            Draft = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(snapshot.TemporaryData));
        }

        internal static async Task<GuardedSessionMutation?> Read(WhatsAppSessionService service, Transaction tx,
            string phone, string? expectedIncarnation, long expectedRevision, string? newIncarnationId, DateTime now)
        {
            if (now.Kind != DateTimeKind.Utc)
                throw new ArgumentException("Invalid interaction time.", nameof(now));
            if (string.IsNullOrWhiteSpace(phone)) return null;
            var reference = service._firestore.Collection(SESSIONS_COLLECTION).Document(phone);
            var snapshot = await tx.GetSnapshotAsync(reference);
            if (string.IsNullOrWhiteSpace(expectedIncarnation))
            {
                if (snapshot.Exists || string.IsNullOrWhiteSpace(newIncarnationId)) return null;
                var fresh = new WhatsAppSession
                {
                    Id = phone,
                    ClienteId = null,
                    CurrentState = WhatsAppFlowStates.INICIO,
                    Revision = 0,
                    TemporaryData = new Dictionary<string, string>(),
                    LastInteraction = now,
                    CreatedAt = now,
                    IncarnationId = newIncarnationId
                };
                return new GuardedSessionMutation(tx, reference, phone, false, newIncarnationId, 0, now, fresh);
            }
            if (expectedRevision < 0 || expectedRevision == long.MaxValue || !snapshot.Exists) return null;
            var data = snapshot.ToDictionary();
            if (!data.TryGetValue("Id", out var id) || !Equals(id, phone) ||
                !data.TryGetValue("IncarnationId", out var storedIncarnation) || !Equals(storedIncarnation, expectedIncarnation) ||
                !data.TryGetValue("Revision", out var storedRevision) || !Equals(storedRevision, expectedRevision))
                return null;
            var session = snapshot.ConvertTo<WhatsAppSession>();
            return new GuardedSessionMutation(tx, reference, phone, true, expectedIncarnation, expectedRevision, now, session);
        }

        internal void Stage(Transaction tx, SessionMutationSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            if (!ReferenceEquals(tx, transaction)) throw new InvalidOperationException("Transaction mismatch");
            if (staged) throw new InvalidOperationException("Mutation already staged");
            staged = true;

            if (spec.DeleteSession)
            {
                if (exists) tx.Delete(reference);
                return;
            }

            if (!exists)
            {
                var temp = new Dictionary<string, string>();
                if (spec.SetTempData != null)
                {
                    foreach (var kv in spec.SetTempData) temp[kv.Key] = kv.Value;
                }
                var created = new WhatsAppSession
                {
                    Id = phone,
                    ClienteId = spec.NewClientId,
                    CurrentState = spec.NewState ?? WhatsAppFlowStates.INICIO,
                    Revision = 0,
                    IncarnationId = incarnationId,
                    SelectionId = spec.Booking?.SelectionId ?? spec.Cancellation?.SelectionId,
                    BookingRequest = spec.Booking?.BookingRequest,
                    BookingTolerance = spec.Booking?.BookingTolerance,
                    BookingChoices = spec.Booking?.BookingChoices != null ? new Dictionary<string, string>(spec.Booking.BookingChoices) : null,
                    CancellationAppointmentId = spec.Cancellation?.AppointmentId,
                    CancellationChoices = spec.Cancellation?.Choices != null ? new Dictionary<string, string>(spec.Cancellation.Choices) : null,
                    TemporaryData = temp,
                    LastInteraction = now,
                    CreatedAt = now
                };
                tx.Create(reference, created);
                return;
            }

            var changes = new Dictionary<string, object>
            {
                ["Revision"] = revision + 1,
                ["LastInteraction"] = now
            };
            if (spec.NewState != null) changes["CurrentState"] = spec.NewState;
            if (spec.NewClientId != null) changes["ClienteId"] = spec.NewClientId;
            if (spec.SetTempData != null || spec.RemoveTempKeys != null)
            {
                var temp = new Dictionary<string, string>(Snapshot.TemporaryData);
                if (spec.SetTempData != null)
                {
                    foreach (var kv in spec.SetTempData) temp[kv.Key] = kv.Value;
                }
                if (spec.RemoveTempKeys != null)
                {
                    foreach (var key in spec.RemoveTempKeys) temp.Remove(key);
                }
                changes["TemporaryData"] = temp;
            }
            if (spec.Booking is { } booking)
            {
                changes["SelectionId"] = booking.SelectionId == null ? FieldValue.Delete : booking.SelectionId;
                changes["BookingRequest"] = booking.BookingRequest == null ? FieldValue.Delete : booking.BookingRequest;
                changes["BookingTolerance"] = booking.BookingTolerance == null ? FieldValue.Delete : booking.BookingTolerance.Value;
                changes["BookingChoices"] = booking.BookingChoices == null ? FieldValue.Delete : new Dictionary<string, string>(booking.BookingChoices);
            }
            if (spec.Cancellation is { } cancellation)
            {
                changes["SelectionId"] = cancellation.SelectionId == null ? FieldValue.Delete : cancellation.SelectionId;
                changes["CancellationAppointmentId"] = cancellation.AppointmentId == null ? FieldValue.Delete : cancellation.AppointmentId;
                changes["CancellationAppointmentVersion"] = cancellation.AppointmentVersion == null ? FieldValue.Delete : cancellation.AppointmentVersion;
                changes["CancellationChoices"] = cancellation.Choices == null ? FieldValue.Delete : new Dictionary<string, string>(cancellation.Choices);
            }
            tx.Update(reference, changes);
        }
    }

    internal Task<GuardedSessionMutation?> ReadGuardedSessionMutation(Transaction tx, string phone,
        string? expectedIncarnation, long expectedRevision, string? newIncarnationId, DateTime now) =>
        GuardedSessionMutation.Read(this, tx, phone, expectedIncarnation, expectedRevision, newIncarnationId, now);

    internal void StageGuardedSessionMutation(Transaction tx, GuardedSessionMutation prepared, SessionMutationSpec spec) =>
        prepared.Stage(tx, spec);

    internal async Task<bool> TryAssociateClient(string phone, string incarnation, long revision, string client)
    {
        if (string.IsNullOrWhiteSpace(incarnation) || revision < 0 || revision == long.MaxValue) return false;
        return await _firestore.RunTransactionAsync(async tx => {
            var prepared = await ReadClientAssociation(tx, phone, incarnation, revision, client);
            if (prepared == null) return false;
            StageClientAssociation(tx, prepared);
            return true;
        });
    }

    internal sealed class ClientAssociation
    {
        private readonly Transaction transaction;
        private readonly DocumentReference reference;
        private readonly string client;
        private readonly long revision;
        private readonly DateTime? registrationTime;
        internal IReadOnlyDictionary<string, string> Draft { get; }
        internal string OriginalState { get; }
        internal string? OriginalClientId { get; }
        private bool staged;
        private ClientAssociation(Transaction transaction, DocumentReference reference, string client, long revision,
            DateTime? registrationTime, WhatsAppSession session)
        {
            (this.transaction, this.reference, this.client, this.revision, this.registrationTime) = (transaction, reference, client, revision, registrationTime);
            OriginalState = session.CurrentState;
            OriginalClientId = session.ClienteId;
            Draft = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(registrationTime.HasValue ? new Dictionary<string, string>(session.TemporaryData) : new());
        }

        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(tx, transaction)) throw new InvalidOperationException("Transaction mismatch");
            if (staged) throw new InvalidOperationException("Transition already staged");
            var changes = new Dictionary<string, object> {
                ["ClienteId"] = client, ["CurrentState"] = WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO,
                ["Revision"] = revision + 1, ["LastInteraction"] = registrationTime ?? DateTime.UtcNow };
            if (registrationTime.HasValue)
            {
                var remaining = Draft.ToDictionary(x => x.Key, x => x.Value);
                foreach (var key in new[] { "TipoDocumento", "NumeroDocumento", "Nombre", "Apellido", "Email", "NotificarPorWhatsApp", "NotificarPorEmail", "ClienteDatosConfirmados", "RegistroInicial", "VehiculoPatente", "VehiculoHuerfanoEsperadoId", "VehiculoTipo", "VehiculoMarca", "VehiculoMarcaId", "VehiculoModelo", "VehiculoColor", "MarcasDisponibles", "ModelosDisponibles", "ColoresDisponibles", "AsociarVehiculoId", "AsociarVehiculoPatente", "AsociarVehiculoInfo" })
                    remaining.Remove(key);
                changes["TemporaryData"] = remaining;
            }
            tx.Update(reference, changes);
            staged = true;
        }

        internal static async Task<ClientAssociation?> Read(WhatsAppSessionService service, Transaction tx, string phone,
            string incarnation, long revision, string client, DateTime? registrationTime = null)
        {
            if (string.IsNullOrWhiteSpace(incarnation) || revision < 0 || revision == long.MaxValue) return null;
            var reference = service._firestore.Collection(SESSIONS_COLLECTION).Document(phone);
            var snapshot = await tx.GetSnapshotAsync(reference);
            if (!snapshot.Exists) return null;
            var data = snapshot.ToDictionary();
            if (!data.TryGetValue("Id", out var id) || !Equals(id, phone) ||
                !data.TryGetValue("IncarnationId", out var storedIncarnation) || !Equals(storedIncarnation, incarnation) ||
                !data.TryGetValue("Revision", out var storedRevision) || !Equals(storedRevision, revision)) return null;
            var session = snapshot.ConvertTo<WhatsAppSession>();
            return new ClientAssociation(tx, reference, client, revision, registrationTime, session);
        }
    }

    internal Task<ClientAssociation?> ReadClientAssociation(Transaction tx, string phone, string incarnation, long revision, string client) =>
        ClientAssociation.Read(this, tx, phone, incarnation, revision, client);

    internal void StageClientAssociation(Transaction tx, ClientAssociation prepared) => prepared.Stage(tx);

    internal Task<ClientAssociation?> ReadRegistrationAssociation(Transaction tx, string phone, string incarnation, long revision, string client, DateTime now) =>
        ClientAssociation.Read(this, tx, phone, incarnation, revision, client, now);

    internal void StageRegistrationAssociation(Transaction tx, ClientAssociation prepared) => prepared.Stage(tx);

    internal Task<bool> TrySaveTemporaryData(string phone, string incarnation, long revision, string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        return TrySessionMutation(phone, incarnation, revision, session => {
            session.TemporaryData[key] = value;
            return new() { ["TemporaryData"] = session.TemporaryData };
        });
    }

    internal Task<bool> TryDeleteSession(string phone, string incarnation, long revision) =>
        TrySessionMutation(phone, incarnation, revision, null);

    private async Task<bool> TrySessionMutation(string phone, string incarnation, long revision,
        Func<WhatsAppSession, Dictionary<string, object>>? update)
    {
        if (string.IsNullOrWhiteSpace(incarnation) || revision < 0 || revision == long.MaxValue) return false;
        var reference = _firestore.Collection(SESSIONS_COLLECTION).Document(phone);
        return await _firestore.RunTransactionAsync(async tx => {
            var snapshot = await tx.GetSnapshotAsync(reference);
            if (!snapshot.Exists) return false;
            var data = snapshot.ToDictionary();
            if (!data.TryGetValue("Id", out var id) || !Equals(id, phone) ||
                !data.TryGetValue("IncarnationId", out var storedIncarnation) || !Equals(storedIncarnation, incarnation) ||
                !data.TryGetValue("Revision", out var storedRevision) || !Equals(storedRevision, revision)) return false;
            if (update == null) tx.Delete(reference);
            else {
                var changes = update(snapshot.ConvertTo<WhatsAppSession>());
                changes["Revision"] = revision + 1;
                changes["LastInteraction"] = DateTime.UtcNow;
                tx.Update(reference, changes);
            }
            return true;
        });
    }

    // The selection mapping and confirmation are written only after comparing the entire
    // conversation identity, including its incarnation, in the same transaction.
    internal async Task<bool> TryCancellationTransition(string phone, WhatsAppSession expected, string state,
        string? selection, string? appointment, Dictionary<string, string>? choices, Timestamp? appointmentVersion = null)
    {
        if (string.IsNullOrEmpty(expected.IncarnationId) || expected.Revision < 0 || expected.Revision == long.MaxValue ||
            string.IsNullOrWhiteSpace(expected.ClienteId)) return false;
        var reference = _firestore.Collection(SESSIONS_COLLECTION).Document(phone);
        return await _firestore.RunTransactionAsync(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(reference);
            if (!snapshot.Exists) return false;
            var data = snapshot.ToDictionary();
            if (!data.TryGetValue("Id", out var id) || !Equals(id, phone) ||
                !data.TryGetValue("ClienteId", out var client) || !Equals(client, expected.ClienteId) ||
                !data.TryGetValue("IncarnationId", out var incarnation) || !Equals(incarnation, expected.IncarnationId) ||
                !data.TryGetValue("Revision", out var revision) || !Equals(revision, expected.Revision) ||
                !data.TryGetValue("CurrentState", out var current) || !Equals(current, expected.CurrentState) ||
                (data.TryGetValue("SelectionId", out var prior) ? !Equals(prior, expected.SelectionId) : expected.SelectionId != null)) return false;
            tx.Update(reference, new Dictionary<string, object> {
                ["Revision"] = expected.Revision + 1, ["CurrentState"] = state,
                ["SelectionId"] = selection == null ? FieldValue.Delete : selection,
                ["CancellationAppointmentId"] = appointment == null ? FieldValue.Delete : appointment,
                ["CancellationAppointmentVersion"] = appointmentVersion == null ? FieldValue.Delete : appointmentVersion,
                ["CancellationChoices"] = choices == null ? FieldValue.Delete : choices,
                ["LastInteraction"] = DateTime.UtcNow });
            return true;
        });
    }

    // Internal capability transition; it does not reserve an appointment.
    internal async Task<bool> TryBookingTransition(string phone, WhatsAppSession expected, string state,
        string? selection, string? draft, int? tolerance, Dictionary<string, string>? choices)
    {
        if (!ValidBookingArguments(phone, expected, state, selection, draft, tolerance, choices)) return false;
        return await _firestore.RunTransactionAsync(async tx => {
            var prepared = await ReadBookingTransition(tx, phone, expected, state, selection, draft, tolerance, choices);
            if (prepared == null) return false;
            StageBookingTransition(tx, prepared);
            return true;
        });
    }

    internal sealed class BookingTransition
    {
        private readonly Transaction transaction;
        private readonly DocumentReference reference;
        private readonly Dictionary<string, object> changes;
        private bool staged;
        private BookingTransition(Transaction transaction, DocumentReference reference, Dictionary<string, object> changes)
            => (this.transaction, this.reference, this.changes) = (transaction, reference, changes);
        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(tx, transaction)) throw new InvalidOperationException("Transaction mismatch");
            if (staged) throw new InvalidOperationException("Transition already staged");
            tx.Update(reference, changes);
            staged = true;
        }
        internal static async Task<BookingTransition?> Read(WhatsAppSessionService service, Transaction tx, string phone, WhatsAppSession expected, string state,
            string? selection, string? draft, int? tolerance, Dictionary<string, string>? choices)
        {
            if (!ValidBookingArguments(phone, expected, state, selection, draft, tolerance, choices)) return null;
            var reference = service._firestore.Collection(SESSIONS_COLLECTION).Document(phone);
            var snapshot = await tx.GetSnapshotAsync(reference);
            if (!snapshot.Exists) return null;
            var data = snapshot.ToDictionary();
            if (!data.TryGetValue("Id", out var id) || !Equals(id, phone) ||
                !data.TryGetValue("ClienteId", out var client) || !Equals(client, expected.ClienteId) ||
                !data.TryGetValue("IncarnationId", out var incarnation) || !Equals(incarnation, expected.IncarnationId) ||
                !data.TryGetValue("Revision", out var revision) || !Equals(revision, expected.Revision) ||
                !data.TryGetValue("CurrentState", out var current) || !Equals(current, expected.CurrentState) ||
                (data.TryGetValue("SelectionId", out var prior) ? !Equals(prior, expected.SelectionId) : expected.SelectionId != null) ||
                !data.TryGetValue("TemporaryData", out var temp) || temp is not Dictionary<string, object> entries || entries.Values.Any(v => v is not string) ||
                !data.TryGetValue("CreatedAt", out var created) || created is not Timestamp ||
                !data.TryGetValue("LastInteraction", out var last) || last is not Timestamp ||
                (data.TryGetValue("BookingRequest", out var request) && request is not null && (request is not string s || !ValidBookingString(s))) ||
                !Equals(request, expected.BookingRequest) ||
                (data.TryGetValue("BookingTolerance", out var storedTolerance) && storedTolerance is not null && (storedTolerance is not long t || t < 0 || t > 525600)) ||
                (storedTolerance is long storedMinutes ? storedMinutes != expected.BookingTolerance : expected.BookingTolerance != null) ||
                (data.TryGetValue("BookingChoices", out var storedChoices) && storedChoices is not null &&
                    (storedChoices is not Dictionary<string, object> map || map.Any(x => !ValidTransitionToken(x.Key) || x.Value is not string v || string.IsNullOrWhiteSpace(v) || !ValidBookingString(v)))) ||
                (storedChoices is Dictionary<string, object> storedMap
                    ? expected.BookingChoices == null || storedMap.Count != expected.BookingChoices.Count || storedMap.Any(x => !expected.BookingChoices.TryGetValue(x.Key, out var v) || !Equals(x.Value, v))
                    : expected.BookingChoices != null)) return null;
            return new BookingTransition(tx, reference, new Dictionary<string, object> {
                ["Revision"] = expected.Revision + 1, ["CurrentState"] = state,
                ["SelectionId"] = selection == null ? FieldValue.Delete : selection,
                ["BookingRequest"] = draft == null ? FieldValue.Delete : draft,
                ["BookingTolerance"] = tolerance == null ? FieldValue.Delete : tolerance.Value,
                ["BookingChoices"] = choices == null ? FieldValue.Delete : new Dictionary<string, string>(choices),
                ["LastInteraction"] = DateTime.UtcNow });
        }
    }

    internal void StageBookingTransition(Transaction tx, BookingTransition prepared) => prepared.Stage(tx);

    internal Task<BookingTransition?> ReadBookingTransition(Transaction tx, string phone, WhatsAppSession expected, string state,
        string? selection, string? draft, int? tolerance, Dictionary<string, string>? choices) =>
        BookingTransition.Read(this, tx, phone, expected, state, selection, draft, tolerance, choices);

    private static bool ValidBookingArguments(string phone, WhatsAppSession expected, string state, string? selection,
        string? draft, int? tolerance, Dictionary<string, string>? choices) =>
        !(phone is null || !PhoneNumberHelper.IsValidPhoneNumber(phone) || phone.Any(c => c is < '0' or > '9') ||
            expected == null || !ValidTransitionToken(expected.IncarnationId) || !ValidTransitionToken(expected.CurrentState) ||
            !ValidTransitionToken(state) || string.IsNullOrWhiteSpace(expected.ClienteId) || expected.Revision < 0 ||
            expected.Revision == long.MaxValue || (expected.SelectionId != null && !ValidTransitionToken(expected.SelectionId)) ||
            (selection != null && !ValidTransitionToken(selection)) || tolerance is < 0 or > 525600 ||
            !ValidBookingString(draft) ||
            (choices != null && choices.Any(x => !ValidTransitionToken(x.Key) || string.IsNullOrWhiteSpace(x.Value) || !ValidBookingString(x.Value))));

    /// <summary>
    /// Transición aislada: otros escritores anteriores no participan en este control.
    /// La selección es un identificador opaco suministrado por el llamador.
    /// </summary>
    internal async Task<bool> TryTransition(string phoneNumber, string? expectedIncarnation, long expectedRevision, string expectedState,
        string? expectedSelectionId, string newState, string? newSelectionId)
    {
        if (phoneNumber is null || !PhoneNumberHelper.IsValidPhoneNumber(phoneNumber) ||
            phoneNumber.Any(c => c is < '0' or > '9') ||
            expectedRevision < 0 || expectedRevision == long.MaxValue ||
            !ValidTransitionToken(expectedState) || !ValidTransitionToken(newState) ||
            (expectedSelectionId != null && !ValidTransitionToken(expectedSelectionId)) ||
            (newSelectionId != null && !ValidTransitionToken(newSelectionId)))
            throw new ArgumentException("Invalid transition");

        if (string.IsNullOrWhiteSpace(expectedIncarnation)) return false;
        return await _firestore.RunTransactionAsync(async transaction =>
        {
            var prepared = await ReadTransition(transaction, phoneNumber, expectedIncarnation, expectedRevision, expectedState, expectedSelectionId, newState, newSelectionId);
            if (prepared == null) return false;
            StageTransition(transaction, prepared);
            return true;
        });
    }

    internal sealed class Transition
    {
        private readonly Transaction transaction;
        private readonly DocumentReference reference;
        private readonly Dictionary<string, object> changes;
        private bool staged;
        private Transition(Transaction transaction, DocumentReference reference, Dictionary<string, object> changes)
            => (this.transaction, this.reference, this.changes) = (transaction, reference, changes);
        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(tx, transaction)) throw new InvalidOperationException("Transaction mismatch");
            if (staged) throw new InvalidOperationException("Transition already staged");
            tx.Update(reference, changes);
            staged = true;
        }
        internal static async Task<Transition?> Read(WhatsAppSessionService service, Transaction transaction, string phoneNumber, string? expectedIncarnation, long expectedRevision,
        string expectedState, string? expectedSelectionId, string newState, string? newSelectionId)
    {
        if (phoneNumber is null || !PhoneNumberHelper.IsValidPhoneNumber(phoneNumber) ||
            phoneNumber.Any(c => c is < '0' or > '9') || expectedRevision < 0 || expectedRevision == long.MaxValue ||
            !ValidTransitionToken(expectedState) || !ValidTransitionToken(newState) ||
            (expectedSelectionId != null && !ValidTransitionToken(expectedSelectionId)) ||
            (newSelectionId != null && !ValidTransitionToken(newSelectionId))) throw new ArgumentException("Invalid transition");
        if (string.IsNullOrWhiteSpace(expectedIncarnation)) return null;
        var docRef = service._firestore.Collection(SESSIONS_COLLECTION).Document(phoneNumber);
        var snapshot = await transaction.GetSnapshotAsync(docRef);
        if (!snapshot.Exists) return null;
            var data = snapshot.ToDictionary();
            if (!data.TryGetValue("IncarnationId", out var incarnation) || !Equals(incarnation, expectedIncarnation) ||
                !data.TryGetValue("Id", out var id) || id is not string storedId || storedId != phoneNumber ||
                !data.TryGetValue("CurrentState", out var state) || state is not string storedState || !ValidTransitionToken(storedState) ||
                !data.TryGetValue("TemporaryData", out var temp) || temp is not Dictionary<string, object> tempData || tempData.Values.Any(v => v is not string) ||
                !data.TryGetValue("CreatedAt", out var created) || created is not Timestamp ||
                !data.TryGetValue("LastInteraction", out var last) || last is not Timestamp ||
                (data.TryGetValue("ClienteId", out var client) && client is not null && client is not string) ||
                (data.TryGetValue("Revision", out var revisionValue) && (revisionValue is not long r || r < 0)) ||
                (data.TryGetValue("SelectionId", out var selectionValue) && selectionValue is not null &&
                    (selectionValue is not string s || !ValidTransitionToken(s)))) return null;
            var revision = data.TryGetValue("Revision", out var value) ? (long)value : 0;
            var selection = data.TryGetValue("SelectionId", out var selected) ? (string?)selected : null;
            if (revision != expectedRevision || storedState != expectedState || selection != expectedSelectionId) return null;
            return new Transition(transaction, docRef, new Dictionary<string, object>
            {
                ["Revision"] = expectedRevision + 1,
                ["CurrentState"] = newState,
                ["SelectionId"] = newSelectionId!,
                ["LastInteraction"] = DateTime.UtcNow
            });
    }

    }

    internal void StageTransition(Transaction tx, Transition prepared) => prepared.Stage(tx);

    internal Task<Transition?> ReadTransition(Transaction transaction, string phoneNumber, string? expectedIncarnation, long expectedRevision,
        string expectedState, string? expectedSelectionId, string newState, string? newSelectionId) =>
        Transition.Read(this, transaction, phoneNumber, expectedIncarnation, expectedRevision, expectedState, expectedSelectionId, newState, newSelectionId);

    // Firestore's maximum UTF-8 string field value is 1 MiB minus 89 bytes.
    private static bool ValidBookingString(string? value)
    {
        if (value == null) return true;
        try { return new System.Text.UTF8Encoding(false, true).GetByteCount(value) <= 1048487; }
        catch (System.Text.EncoderFallbackException) { return false; }
    }

    private static bool ValidTransitionToken(string? value) => value is { Length: > 0 and <= 512 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.' or '=');

    /// <summary>
    /// Actualiza el estado y la última interacción en una transacción que incrementa la revisión.
    /// La sesión debe existir; una revisión inválida o agotada provoca un error.
    /// </summary>
    public async Task UpdateSessionState(string phoneNumber, string newState)
    {
        try
        {
            var docRef = _firestore.Collection(SESSIONS_COLLECTION).Document(phoneNumber);
            await UpdateWithRevision(docRef, new Dictionary<string, object>
            {
                { "CurrentState", newState },
                { "LastInteraction", DateTime.UtcNow }
            });

            _logger.LogInformation("WhatsApp session state updated");
        }
        catch (Exception ex)
        {
            _logger.LogError("WhatsApp session update failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Guarda un dato temporal en la sesión
    /// </summary>
    public async Task SaveTemporaryData(string phoneNumber, string key, string value)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(key);
            var docRef = _firestore.Collection(SESSIONS_COLLECTION).Document(phoneNumber);
            await _firestore.RunTransactionAsync(async transaction =>
            {
                var snapshot = await transaction.GetSnapshotAsync(docRef);
                if (!snapshot.Exists)
                {
                    var session = CreateSession(phoneNumber);
                    session.TemporaryData[key] = value;
                    session.LastInteraction = DateTime.UtcNow;
                    session.Revision = 1;
                    transaction.Create(docRef, session);
                    return;
                }

                var data = snapshot.ToDictionary();
                var revision = 0L;
                if (data.TryGetValue("Revision", out var storedRevision))
                {
                    if (storedRevision is not long r || r < 0 || r == long.MaxValue)
                        throw new InvalidOperationException("Invalid session revision");
                    revision = r;
                }
                var sessionData = snapshot.ConvertTo<WhatsAppSession>().TemporaryData;
                sessionData[key] = value;
                transaction.Update(docRef, new Dictionary<string, object>
                {
                    ["TemporaryData"] = sessionData,
                    ["Revision"] = revision + 1,
                    ["LastInteraction"] = DateTime.UtcNow
                });
            });

            _logger.LogInformation("WhatsApp session data saved");
        }
        catch (Exception ex)
        {
            _logger.LogError("WhatsApp session data save failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Asocia un ClienteId y actualiza el estado y la última interacción en una transacción que incrementa la revisión.
    /// La sesión debe existir; una revisión inválida o agotada provoca un error.
    /// </summary>
    public async Task AssociateClienteToSession(string phoneNumber, string clienteId)
    {
        try
        {
            var docRef = _firestore.Collection(SESSIONS_COLLECTION).Document(phoneNumber);
            await UpdateWithRevision(docRef, new Dictionary<string, object>
            {
                { "ClienteId", clienteId },
                { "CurrentState", WhatsAppFlowStates.MENU_CLIENTE_AUTENTICADO },
                { "LastInteraction", DateTime.UtcNow }
            });

            _logger.LogInformation("Client associated with WhatsApp session");
        }
        catch (Exception ex)
        {
            _logger.LogError("WhatsApp session association failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    private async Task UpdateWithRevision(DocumentReference docRef, Dictionary<string, object> updates)
    {
        await _firestore.RunTransactionAsync(async transaction =>
        {
            var snapshot = await transaction.GetSnapshotAsync(docRef);
            var revision = 0L;
            if (snapshot.Exists && snapshot.ToDictionary().TryGetValue("Revision", out var storedRevision))
            {
                if (storedRevision is not long r || r < 0 || r == long.MaxValue)
                    throw new InvalidOperationException("Invalid session revision");
                revision = r;
            }
            updates["Revision"] = revision + 1;
            transaction.Update(docRef, updates);
        });
    }

    /// <summary>
    /// Limpia la sesión (útil para reiniciar el flujo)
    /// </summary>
    public async Task ClearSession(string phoneNumber)
    {
        try
        {
            var docRef = _firestore.Collection(SESSIONS_COLLECTION).Document(phoneNumber);
            await docRef.DeleteAsync();

            _logger.LogInformation("WhatsApp session deleted");
        }
        catch (Exception ex)
        {
            _logger.LogError("WhatsApp session deletion failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    private static bool TryGetCleanupActivity(DocumentSnapshot snapshot, out DateTime lastInteraction)
    {
        lastInteraction = default;
        var data = snapshot.ToDictionary();
        if (!data.TryGetValue("Id", out var id) || id is not string ||
            !data.TryGetValue("CurrentState", out var state) || state is not string ||
            !data.TryGetValue("CreatedAt", out var created) || created is not Timestamp ||
            !data.TryGetValue("LastInteraction", out var last) || last is not Timestamp timestamp ||
            (data.TryGetValue("TemporaryData", out var temp) && (temp is not Dictionary<string, object> entries || entries.Values.Any(v => v is not string))) ||
            (data.TryGetValue("ClienteId", out var client) && client is not null && client is not string) ||
            (data.TryGetValue("Revision", out var revision) && revision is not long) ||
            (data.TryGetValue("SelectionId", out var selection) && selection is not null && selection is not string))
            return false;
        lastInteraction = timestamp.ToDateTime();
        return true;
    }

    /// <summary>
    /// Limpia sesiones inactivas (más de 30 minutos sin actividad)
    /// </summary>
    public async Task CleanupInactiveSessions()
    {
        try
        {
            var thirtyMinutesAgo = CleanupUtcNow().AddMinutes(-30);
            var snapshot = await _firestore.Collection(SESSIONS_COLLECTION).GetSnapshotAsync();
            if (AfterCleanupSnapshot != null) await AfterCleanupSnapshot();

            foreach (var doc in snapshot.Documents)
            {
                if (TryGetCleanupActivity(doc, out var lastInteraction) && lastInteraction < thirtyMinutesAgo)
                {
                    var deleted = await _firestore.RunTransactionAsync(async transaction =>
                    {
                        var current = await transaction.GetSnapshotAsync(doc.Reference);
                        if (!current.Exists || !doc.UpdateTime.HasValue || current.UpdateTime != doc.UpdateTime ||
                            !TryGetCleanupActivity(current, out var currentActivity) || currentActivity >= thirtyMinutesAgo)
                            return false;
                        transaction.Delete(doc.Reference);
                        return true;
                    });
                    if (deleted) _logger.LogInformation("Inactive WhatsApp session deleted");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("WhatsApp session cleanup failed: {ExceptionType}", ex.GetType().Name);
            throw;
        }
    }
}
