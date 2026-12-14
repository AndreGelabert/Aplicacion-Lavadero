using Firebase.Models;
using Firebase.Services;
using Google.Cloud.Firestore;

/// <summary>
/// Servicio para la gestión de clientes en Firestore.
/// </summary>
public class ClienteService
{
    private readonly FirestoreDb _firestore;

    public ClienteService(FirestoreDb firestore)
    {
        _firestore = firestore;
    }

    public async Task<List<Cliente>> ObtenerAsociadosVehiculo(Vehiculo vehiculo)
    {
        var ids = (vehiculo.ClientesIds ?? new List<string>()).Append(vehiculo.ClienteId)
            .Where(x => !string.IsNullOrEmpty(x)).Distinct();
        var clientes = new List<Cliente>();
        foreach (var clienteId in ids)
        {
            var cliente = await ObtenerCliente(clienteId);
            if (cliente != null) clientes.Add(cliente);
        }
        return clientes;
    }

    /// <summary>
    /// Obtiene una lista paginada y filtrada de clientes.
    /// </summary>
    public async Task<List<Cliente>> ObtenerClientes(
        string searchTerm,
        int pageNumber,
        int pageSize,
        string sortBy,
        string sortOrder,
        List<string> estados = null)
    {
        var clientesRef = _firestore.Collection("clientes");
        var snapshot = await clientesRef.GetSnapshotAsync();
        var clientes = snapshot.Documents.Select(d => d.ConvertTo<Cliente>()).ToList();

        clientes = AplicarFiltros(clientes, searchTerm, estados);

        // Ordenamiento
        clientes = sortOrder?.ToLower() == "desc"
            ? clientes.OrderByDescending(c => GetPropValue(c, sortBy)).ToList()
            : clientes.OrderBy(c => GetPropValue(c, sortBy)).ToList();

        // Paginación
        return clientes
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToList();
    }

    /// <summary>
    /// Obtiene el total de clientes que coinciden con el filtro para paginación.
    /// </summary>
    public async Task<int> ObtenerTotalClientes(string searchTerm, List<string> estados = null)
    {
        var clientesRef = _firestore.Collection("clientes");
        var snapshot = await clientesRef.GetSnapshotAsync();
        var clientes = snapshot.Documents.Select(d => d.ConvertTo<Cliente>()).ToList();

        return AplicarFiltros(clientes, searchTerm, estados).Count;
    }

    private static List<Cliente> AplicarFiltros(List<Cliente> clientes, string searchTerm, List<string> estados)
    {
        // Filtrado compartido del listado y su contador
        if (estados != null && estados.Any())
        {
            clientes = clientes.Where(c => estados.Contains(c.Estado)).ToList();
        }
        else
        {
            clientes = clientes.Where(c => c.Estado == "Activo").ToList();
        }

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            string term = searchTerm.ToLowerInvariant();
            clientes = clientes.Where(c =>
                c.Nombre.ToLowerInvariant().Contains(term) ||
                c.Apellido.ToLowerInvariant().Contains(term) ||
                c.NumeroDocumento.Contains(term) ||
                c.Email.ToLowerInvariant().Contains(term) ||
                (!string.IsNullOrEmpty(c.Telefono) && c.Telefono.Contains(term))
            ).ToList();
        }

        return clientes;
    }

    /// <summary>
    /// Cambia el estado de un cliente (Activar/Desactivar)
    /// </summary>
    public async Task CambiarEstadoCliente(string id, string nuevoEstado)
    {
        var cliente = await ObtenerCliente(id);
        if (cliente == null) throw new Exception("Cliente no encontrado");

        cliente.Estado = nuevoEstado;
        await ActualizarCliente(cliente);
    }

    public async Task<Cliente?> ObtenerCliente(string id)
    {
        var doc = await _firestore.Collection("clientes").Document(id).GetSnapshotAsync();
        return doc.Exists ? doc.ConvertTo<Cliente>() : null;
    }

    public async Task<Cliente?> ObtenerClientePorDocumento(string tipo, string numero)
    {
        var query = _firestore.Collection("clientes")
            .WhereEqualTo("TipoDocumento", tipo)
            .WhereEqualTo("NumeroDocumento", numero);

        var snapshot = await query.GetSnapshotAsync();
        return snapshot.Documents.Count > 0 ? snapshot.Documents[0].ConvertTo<Cliente>() : null;
    }

    public async Task<Cliente?> ObtenerClientePorTelefono(string telefono)
    {
        if (string.IsNullOrWhiteSpace(telefono)) return null;

        var telefonoLimpio = PhoneNumberHelper.RemoveCountryCode(PhoneNumberHelper.NormalizePhoneNumber(telefono));

        var query = _firestore.Collection("clientes")
            .WhereEqualTo("Telefono", telefonoLimpio);

        var snapshot = await query.GetSnapshotAsync();
        if (snapshot.Documents.Count > 0)
        {
            return snapshot.Documents[0].ConvertTo<Cliente>();
        }

        if (telefonoLimpio != telefono.Trim())
        {
            var fallbackQuery = _firestore.Collection("clientes")
                .WhereEqualTo("Telefono", telefono.Trim());
            var fallbackSnapshot = await fallbackQuery.GetSnapshotAsync();
            if (fallbackSnapshot.Documents.Count > 0)
            {
                return fallbackSnapshot.Documents[0].ConvertTo<Cliente>();
            }
        }

        return null;
    }

    public async Task CrearCliente(Cliente cliente)
    {
        cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
        var docRef = _firestore.Collection("clientes").Document();
        cliente.Id = docRef.Id;
        await docRef.SetAsync(cliente);
    }

    public async Task<bool> CrearClienteAsociado(Cliente cliente, string vehiculoId, string claveAsociacion)
    {
        cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
        var clienteRef = _firestore.Collection("clientes").Document();
        var vehiculoRef = _firestore.Collection("vehiculos").Document(vehiculoId);
        cliente.Id = clienteRef.Id;

        return await _firestore.RunTransactionAsync(async transaction =>
        {
            var snapshot = await transaction.GetSnapshotAsync(vehiculoRef);
            if (!snapshot.Exists) return false;

            var vehiculo = snapshot.ConvertTo<Vehiculo>();
            if (vehiculo.Estado != "Activo" ||
                !VehiculoService.ValidarClaveAsociacion(claveAsociacion, vehiculo.ClaveAsociacionHash))
                return false;

            transaction.Set(clienteRef, cliente);
            transaction.Update(vehiculoRef, new Dictionary<string, object>
            {
                ["ClientesIds"] = FieldValue.ArrayUnion(cliente.Id)
            });
            return true;
        });
    }

    public async Task<bool> CrearClienteYVincular(Cliente cliente, string vehiculoId, string hash, bool sinDueno)
    {
        var inputs = CreateAssociatedRegistrationInputs(cliente, vehiculoId, hash, sinDueno);
        if (inputs == null) return false;
        var result = await _firestore.RunTransactionAsync(async tx =>
        {
            var plan = await ReadAssociatedRegistration(tx, inputs);
            if (plan == null) return false;
            StageAssociatedRegistration(tx, plan);
            return true;
        });
        if (result)
        {
            cliente.Id = inputs.ClientId;
            cliente.VehiculosIds = new List<string> { vehiculoId };
            cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
        }
        return result;
    }

    internal sealed class AssociatedRegistrationInputs
    {
        private readonly Cliente client;
        private readonly DocumentReference clientRef, vehicleRef;
        private readonly string hash;
        private readonly bool orphan;
        internal string ClientId => clientRef.Id;
        private AssociatedRegistrationInputs(Cliente client, DocumentReference clientRef, DocumentReference vehicleRef, string hash, bool orphan)
        { this.client = client; this.clientRef = clientRef; this.vehicleRef = vehicleRef; this.hash = hash; this.orphan = orphan; }
        internal static AssociatedRegistrationInputs? Create(ClienteService service, Cliente client, string vehicleId, string hash, bool orphan, RegistrationIdentity? identity = null)
        {
            client = CopiarCliente(client);
            client.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
            if (string.IsNullOrWhiteSpace(vehicleId)) return null;
            var clientRef = identity?.ClientReference ?? service._firestore.Collection("clientes").Document();
            client.Id = clientRef.Id;
            client.VehiculosIds = new List<string> { vehicleId };
            return new AssociatedRegistrationInputs(client, clientRef, service._firestore.Collection("vehiculos").Document(vehicleId), hash, orphan);
        }
        internal Task<PreparedAssociatedRegistration?> Read(Transaction tx) => PreparedAssociatedRegistration.Read(tx, client, clientRef, vehicleRef, hash, orphan);
    }

    internal sealed class PreparedAssociatedRegistration
    {
        private readonly Transaction transaction;
        private readonly Cliente client;
        private readonly Vehiculo vehicle;
        private readonly DocumentReference clientRef, vehicleRef;
        private bool used;
        private PreparedAssociatedRegistration(Transaction transaction, Cliente client, Vehiculo vehicle, DocumentReference clientRef, DocumentReference vehicleRef)
        { this.transaction = transaction; this.client = client; this.vehicle = vehicle; this.clientRef = clientRef; this.vehicleRef = vehicleRef; }
        internal static async Task<PreparedAssociatedRegistration?> Read(Transaction tx, Cliente initial, DocumentReference clientRef, DocumentReference vehicleRef, string hash, bool orphan)
        {
            var snapshot = await tx.GetSnapshotAsync(vehicleRef);
            if (!snapshot.Exists) return null;
            var client = CopiarCliente(initial);
            var vehicle = snapshot.ConvertTo<Vehiculo>();
            if (orphan)
            {
                if (!VehiculoService.EsHuerfanoReclamable(vehicle) || string.IsNullOrWhiteSpace(hash)) return null;
                vehicle.ClienteId = client.Id;
                vehicle.ClienteNombreCompleto = client.NombreCompleto;
                vehicle.ClientesIds = new List<string> { client.Id };
                vehicle.Estado = "Activo";
                vehicle.ClaveAsociacionHash = hash;
            }
            else
            {
                if (vehicle.Estado != "Activo" || string.IsNullOrEmpty(hash) || !string.Equals(hash, vehicle.ClaveAsociacionHash, StringComparison.OrdinalIgnoreCase)) return null;
                vehicle.ClientesIds ??= new List<string>();
                if (!vehicle.ClientesIds.Contains(client.Id)) vehicle.ClientesIds.Add(client.Id);
            }
            return new PreparedAssociatedRegistration(tx, client, vehicle, clientRef, vehicleRef);
        }
        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(transaction, tx) || used) throw new InvalidOperationException("Invalid registration transaction or already staged.");
            used = true;
            tx.Create(clientRef, client);
            tx.Set(vehicleRef, vehicle);
        }
    }

    internal AssociatedRegistrationInputs? CreateAssociatedRegistrationInputs(Cliente client, string vehicleId, string hash, bool orphan) => AssociatedRegistrationInputs.Create(this, client, vehicleId, hash, orphan);
    internal AssociatedRegistrationInputs? BindAssociatedRegistrationIdentity(RegistrationIdentity identity, Cliente client, string vehicleId, string hash, bool orphan) =>
        AssociatedRegistrationInputs.Create(this, client, vehicleId, hash, orphan, identity);
    internal Task<PreparedAssociatedRegistration?> ReadAssociatedRegistration(Transaction tx, AssociatedRegistrationInputs inputs) => inputs.Read(tx);
    internal void StageAssociatedRegistration(Transaction tx, PreparedAssociatedRegistration plan) => plan.Stage(tx);

    public sealed class VinculoWeb
    {
        public string Id { get; set; } = "";
        public string Patente { get; set; } = "";
        public string Clave { get; set; } = "";
        public bool Asociacion { get; set; }
        public string NuevaClaveHash { get; set; } = "";
        public string HuerfanoEsperadoId { get; set; } = "";
        public Vehiculo? Nuevo { get; set; }
        public Firebase.Services.VehicleCatalogueProposal? Propuesta { get; set; }
        public string Color { get; set; } = "";
        public string Tipo { get; set; } = "";
    }

    public sealed record AuditoriaVehiculo(string Accion, string Id, Dictionary<string, string> Antes, Dictionary<string, string> Despues, string Nombre);
    public sealed record AuditoriaCliente(Dictionary<string, string> Antes, Dictionary<string, string> Despues, string Nombre);

    public async Task<bool> GuardarClienteConVehiculos(Cliente cliente, bool crear, List<VinculoWeb> solicitados, List<AuditoriaVehiculo> auditorias, List<AuditoriaCliente> auditoriasCliente, bool conservarExistentes = false, bool permitirReclamarHuerfano = false)
    {
        var inputs = CreateRegistrationInputs(cliente, solicitados, crear, conservarExistentes, permitirReclamarHuerfano);
        if (inputs == null) return false;
        var clienteOriginal = cliente;
        var solicitadosOriginales = solicitados;
        var resultado = await _firestore.RunTransactionAsync(async tx =>
        {
            var prepared = await ReadRegistration(tx, inputs);
            return prepared?.Stage(tx);
        });
        var guardado = resultado != null;
        if (resultado is { } confirmado)
        {
            (cliente, solicitados, var auditoriasResultado, var auditoriasClienteResultado) = confirmado;

            clienteOriginal.Id = cliente.Id;
            clienteOriginal.NotificarPorWhatsApp = cliente.NotificarPorWhatsApp;
            clienteOriginal.NotificarPorEmail = cliente.NotificarPorEmail;
            if (!conservarExistentes) { clienteOriginal.VehiculosIds = cliente.VehiculosIds; clienteOriginal.Estado = cliente.Estado; }
            for (var i = 0; i < solicitados.Count; i++)
            {
                var original = solicitadosOriginales[i]; var copia = solicitados[i];
                if (original.Nuevo != null && copia.Nuevo != null)
                {
                    original.Nuevo.Id = copia.Nuevo.Id; original.Nuevo.Patente = copia.Nuevo.Patente;
                    original.Nuevo.ClienteId = copia.Nuevo.ClienteId; original.Nuevo.ClientesIds = copia.Nuevo.ClientesIds;
                    original.Nuevo.ClienteNombreCompleto = copia.Nuevo.ClienteNombreCompleto; original.Nuevo.Estado = copia.Nuevo.Estado;
                }
                if (original.Propuesta != null && copia.Propuesta != null) original.Propuesta.VehiculoId = copia.Propuesta.VehiculoId;
            }
            auditorias.AddRange(auditoriasResultado);
            auditoriasCliente.AddRange(auditoriasClienteResultado);
        }
        return guardado;
    }

    internal sealed class RegistrationIdentity
    {
        internal DocumentReference ClientReference { get; }
        internal string ClientId => ClientReference.Id;
        internal string VehicleId { get; }
        private RegistrationIdentity(DocumentReference clientReference, string vehicleId) => (ClientReference, VehicleId) = (clientReference, vehicleId);
        internal static RegistrationIdentity Allocate(ClienteService service) => new(service._firestore.Collection("clientes").Document(), service._firestore.Collection("vehiculos").Document().Id);
    }

    internal RegistrationIdentity AllocateRegistrationIdentity() => RegistrationIdentity.Allocate(this);
    internal string AllocateVehicleId() => _firestore.Collection("vehiculos").Document().Id;
    internal RegistrationInputs? BindExistingClientVehicleIdentity(string vehicleId, Cliente cliente, List<VinculoWeb> solicitados) =>
        !string.IsNullOrWhiteSpace(vehicleId) && solicitados.Count == 1 && solicitados[0].Nuevo != null
            ? RegistrationInputs.Create(this, cliente, solicitados, false, true, true, preallocatedVehicleId: vehicleId) : null;
    internal RegistrationInputs? BindRegistrationIdentity(RegistrationIdentity identity, Cliente cliente, List<VinculoWeb> solicitados) =>
        solicitados.Count == 1 && solicitados[0].Nuevo != null
            ? RegistrationInputs.Create(this, cliente, solicitados, true, false, true, identity) : null;

    internal sealed class RegistrationInputs
    {
        private readonly Cliente cliente;
        private readonly List<VinculoWeb> solicitados;
        private readonly DocumentReference clienteRef;
        internal string ClientId => clienteRef.Id;
        private readonly List<string> patentes;
        private readonly bool? whatsapp, email;
        private readonly bool crear, conservar, reclamar;
        private RegistrationInputs(Cliente cliente, List<VinculoWeb> solicitados, DocumentReference clienteRef, List<string> patentes, bool? whatsapp, bool? email, bool crear, bool conservar, bool reclamar)
        { this.cliente = cliente; this.solicitados = solicitados; this.clienteRef = clienteRef; this.patentes = patentes; this.whatsapp = whatsapp; this.email = email; this.crear = crear; this.conservar = conservar; this.reclamar = reclamar; }
        internal Task<PreparedRegistration?> Read(ClienteService service, Transaction tx) => PreparedRegistration.Read(service, tx, cliente, solicitados, crear, conservar, reclamar, clienteRef, patentes, whatsapp, email);
        internal static RegistrationInputs? Create(ClienteService service, Cliente cliente, List<VinculoWeb> solicitados, bool crear, bool conservarExistentes, bool permitirReclamarHuerfano, RegistrationIdentity? identity = null, string? preallocatedVehicleId = null)
        {
        var _firestore = service._firestore;
        if (solicitados.Count == 0) return null;
        cliente = CopiarCliente(cliente);
        solicitados = solicitados.Select(CopiarVinculo).ToList();
        cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
        var preferenciasWhatsApp = cliente.NotificarPorWhatsApp;
        var preferenciasEmail = cliente.NotificarPorEmail;
        var patentesNuevas = solicitados.Where(x => x.Nuevo != null).Select(x => x.Nuevo!.Patente.Trim().ToUpperInvariant()).ToList();
        if (patentesNuevas.Distinct().Count() != patentesNuevas.Count) return null;
        var clienteRef = crear ? identity?.ClientReference ?? _firestore.Collection("clientes").Document() : _firestore.Collection("clientes").Document(cliente.Id);
        if (crear) cliente.Id = clienteRef.Id;
        foreach (var item in solicitados.Where(x => x.Nuevo != null))
        {
            item.Nuevo!.Id = identity?.VehicleId ?? preallocatedVehicleId ?? _firestore.Collection("vehiculos").Document().Id;
            item.Nuevo.ClienteId = cliente.Id;
            item.Nuevo.ClientesIds = new List<string> { cliente.Id };
        }
        return new RegistrationInputs(cliente, solicitados, clienteRef, patentesNuevas, preferenciasWhatsApp, preferenciasEmail, crear, conservarExistentes, permitirReclamarHuerfano);
        }
    }

    internal RegistrationInputs? CreateRegistrationInputs(Cliente cliente, List<VinculoWeb> solicitados, bool crear, bool conservarExistentes, bool permitirReclamarHuerfano) => RegistrationInputs.Create(this, cliente, solicitados, crear, conservarExistentes, permitirReclamarHuerfano);
    internal Task<PreparedRegistration?> ReadRegistration(Transaction tx, RegistrationInputs inputs) => inputs.Read(this, tx);

    private static Cliente CopiarCliente(Cliente c) => new() { Id = c.Id, TipoDocumento = c.TipoDocumento, NumeroDocumento = c.NumeroDocumento, Nombre = c.Nombre, Apellido = c.Apellido, Telefono = c.Telefono, Email = c.Email, Estado = c.Estado, VehiculosIds = c.VehiculosIds?.ToList()!, NotificarPorWhatsApp = c.NotificarPorWhatsApp, NotificarPorEmail = c.NotificarPorEmail };
    private static VinculoWeb CopiarVinculo(VinculoWeb x) => new() {
            Id = x.Id, Patente = x.Patente, Clave = x.Clave, Asociacion = x.Asociacion, NuevaClaveHash = x.NuevaClaveHash, HuerfanoEsperadoId = x.HuerfanoEsperadoId, Color = x.Color, Tipo = x.Tipo,
            Nuevo = x.Nuevo is { } v ? new Vehiculo { Id = v.Id, Patente = v.Patente, TipoVehiculo = v.TipoVehiculo, Marca = v.Marca, Modelo = v.Modelo, Color = v.Color, ClienteId = v.ClienteId, ClienteNombreCompleto = v.ClienteNombreCompleto, ClientesIds = v.ClientesIds?.ToList()!, ClaveAsociacionHash = v.ClaveAsociacionHash, Estado = v.Estado } : null,
            Propuesta = x.Propuesta is { } p ? new Firebase.Services.VehicleCatalogueProposal { VehiculoId = p.VehiculoId, TipoVehiculo = p.TipoVehiculo, Marca = p.Marca, MarcaId = p.MarcaId, Modelo = p.Modelo, MarcaManual = p.MarcaManual, ModeloManual = p.ModeloManual, Estado = p.Estado, CreadaEn = p.CreadaEn } : null
        };

    internal sealed class PreparedRegistration
    {
        private readonly Transaction transaction;
        private readonly Func<(Cliente, List<VinculoWeb>, List<AuditoriaVehiculo>, List<AuditoriaCliente>)> stage;
        private bool used;
        private PreparedRegistration(Transaction transaction, Func<(Cliente, List<VinculoWeb>, List<AuditoriaVehiculo>, List<AuditoriaCliente>)> stage) { this.transaction = transaction; this.stage = stage; }
        public (Cliente, List<VinculoWeb>, List<AuditoriaVehiculo>, List<AuditoriaCliente>) Stage(Transaction tx)
        {
            if (!ReferenceEquals(transaction, tx) || used) throw new InvalidOperationException("Invalid registration transaction or already staged.");
            used = true;
            return stage();
        }

        internal static async Task<PreparedRegistration?> Read(ClienteService service, Transaction tx, Cliente clienteInicial, List<VinculoWeb> solicitadosIniciales, bool crear, bool conservarExistentes, bool permitirReclamarHuerfano, DocumentReference clienteRef, List<string> patentesNuevas, bool? preferenciasWhatsApp, bool? preferenciasEmail)
        {
            var _firestore = service._firestore;
            var cliente = CopiarCliente(clienteInicial);
            var solicitados = solicitadosIniciales.Select(CopiarVinculo).ToList();
            var idsGuardados = new Dictionary<VinculoWeb, string>();
            var auditoriasIntento = new List<AuditoriaVehiculo>();
            var auditoriasClienteIntento = new List<AuditoriaCliente>();
            var clienteSnapshot = await tx.GetSnapshotAsync(clienteRef);
            if (!crear && !clienteSnapshot.Exists) return null;
            var collection = _firestore.Collection("vehiculos");
            var vehiculos = new Dictionary<string, Vehiculo>();
            void Include(QuerySnapshot snapshot)
            {
                foreach (var doc in snapshot.Documents) vehiculos[doc.Id] = doc.ConvertTo<Vehiculo>();
            }
            // Discover inverse relationships even when the client's cached list is stale.
            Include(await tx.GetSnapshotAsync(collection.WhereEqualTo("ClienteId", cliente.Id)));
            Include(await tx.GetSnapshotAsync(collection.WhereArrayContains("ClientesIds", cliente.Id)));
            foreach (var id in solicitados.Where(x => x.Nuevo == null && !x.Asociacion)
                         .Select(x => x.Id).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct())
            {
                var doc = await tx.GetSnapshotAsync(collection.Document(id));
                if (doc.Exists) vehiculos[doc.Id] = doc.ConvertTo<Vehiculo>();
            }
            var guards = patentesNuevas.OrderBy(x => x, StringComparer.Ordinal)
                .Select(plate => VehiclePlateGuard.Reference(_firestore, plate)).ToList();
            foreach (var guard in guards) await tx.GetSnapshotAsync(guard);
            foreach (var plate in solicitados.Where(x => x.Nuevo != null || x.Asociacion)
                         .Select(x => VehiclePlateGuard.Normalize(x.Nuevo?.Patente ?? x.Patente)).Distinct())
                Include(await tx.GetSnapshotAsync(collection.WhereEqualTo("Patente", plate)));
            // Re-read each candidate document through the transaction before authorizing reuse.
            // Keep eligibility tied to this attempt's document version, not discovery state.
            foreach (var id in vehiculos.Values.Where(v => solicitados.Any(item => item.Nuevo != null &&
                         VehiclePlateGuard.Normalize(item.Nuevo.Patente) == v.Patente)).Select(v => v.Id).ToList())
            {
                var actual = await tx.GetSnapshotAsync(collection.Document(id));
                if (!actual.Exists) return null;
                vehiculos[id] = actual.ConvertTo<Vehiculo>();
            }
            if (conservarExistentes && clienteSnapshot.Exists)
            {
                cliente = clienteSnapshot.ConvertTo<Cliente>();
                cliente.NotificarPorWhatsApp = preferenciasWhatsApp ?? cliente.NotificarPorWhatsApp;
                cliente.NotificarPorEmail = preferenciasEmail ?? cliente.NotificarPorEmail;
                cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
            }
            var seleccion = new Dictionary<string, VinculoWeb>();
            var reutilizados = new HashSet<string>();
            if (conservarExistentes)
                foreach (var v in vehiculos.Values.Where(v => v.ClienteId == cliente.Id || (v.ClientesIds?.Contains(cliente.Id) ?? false)))
                    seleccion[v.Id] = new VinculoWeb { Id = v.Id, Color = v.Color, Tipo = v.TipoVehiculo };
            foreach (var item in solicitados)
            {
                if (item.Nuevo != null)
                {
                    item.Nuevo.Patente = VehiclePlateGuard.Normalize(item.Nuevo.Patente);
                    var coincidencias = vehiculos.Values.Where(v => v.Patente == item.Nuevo.Patente).ToList();
                    if (!string.IsNullOrEmpty(item.HuerfanoEsperadoId) &&
                        (coincidencias.Count != 1 || coincidencias[0].Id != item.HuerfanoEsperadoId)) return null;
                    if (coincidencias.Count > 0)
                    {
                        if (!permitirReclamarHuerfano || coincidencias.Count != 1 || !VehiculoService.EsHuerfanoReclamable(coincidencias[0]) || string.IsNullOrEmpty(item.Nuevo.ClaveAsociacionHash)) return null;
                        var existente = coincidencias[0];
                        if (!seleccion.TryAdd(existente.Id, item)) return null;
                        reutilizados.Add(existente.Id);
                    }
                    else if (!seleccion.TryAdd(item.Nuevo.Id, item)) return null;
                    continue;
                }
                var v = item.Asociacion ? vehiculos.Values.FirstOrDefault(v => v.Patente == item.Patente.Trim().ToUpperInvariant()) : vehiculos.GetValueOrDefault(item.Id);
                if (v == null || !seleccion.TryAdd(v.Id, item)) return null;
                if (item.Asociacion)
                {
                    if (string.IsNullOrWhiteSpace(item.Clave))
                    {
                        if (!VehiculoService.EsHuerfanoReclamable(v) || string.IsNullOrEmpty(item.NuevaClaveHash)) return null;
                    }
                    else if (v.Estado != "Activo" || !VehiculoService.ValidarClaveAsociacion(item.Clave, v.ClaveAsociacionHash ?? "")) return null;
                }
                else if (v.ClienteId != cliente.Id && !(v.ClientesIds?.Contains(cliente.Id) ?? false)) return null;
            }
            var removidos = vehiculos.Values.Where(v => (v.ClienteId == cliente.Id || (v.ClientesIds?.Contains(cliente.Id) ?? false)) && !seleccion.ContainsKey(v.Id)).ToList();
            if (removidos.Any(v => v.ClienteId == cliente.Id && (v.ClientesIds?.Any(id => !string.IsNullOrWhiteSpace(id) && id != cliente.Id) ?? false))) return null;
            (Cliente, List<VinculoWeb>, List<AuditoriaVehiculo>, List<AuditoriaCliente>) StageWrites()
            {
                foreach (var guard in guards) VehiclePlateGuard.Touch(tx, guard);
                foreach (var v in removidos)
                {
                    var antesVehiculo = AuditCampos.CapturarVehiculo(v);
                    v.ClientesIds ??= new List<string>();
                    v.ClientesIds.RemoveAll(id => id == cliente.Id);
                    if (v.ClienteId == cliente.Id)
                    {
                        v.ClienteId = "";
                        v.ClienteNombreCompleto = null;
                    }
                    if (string.IsNullOrEmpty(v.ClienteId) && !v.ClientesIds.Any()) { v.Estado = "Inactivo"; v.ClaveAsociacionHash = null; }
                    auditoriasIntento.Add(new AuditoriaVehiculo("Vehiculo desvinculado de cliente", v.Id, antesVehiculo, AuditCampos.CapturarVehiculo(v), v.Patente));
                    tx.Set(_firestore.Collection("vehiculos").Document(v.Id), v);
                }
                foreach (var (id, item) in seleccion)
                {
                    if (item.Nuevo != null) idsGuardados[item] = id;
                    var reutilizado = reutilizados.Contains(id);
                    var v = reutilizado ? vehiculos[id] : item.Nuevo ?? vehiculos[id];
                    var antesVehiculo = item.Nuevo != null && !reutilizado ? new Dictionary<string, string>() : AuditCampos.CapturarVehiculo(v);
                    if (reutilizado)
                    {
                        v.Marca = item.Nuevo!.Marca; v.Modelo = item.Nuevo.Modelo;
                        v.Color = item.Nuevo.Color; v.TipoVehiculo = item.Nuevo.TipoVehiculo;
                        v.ClaveAsociacionHash = item.Nuevo.ClaveAsociacionHash;
                    }
                    else if (item.Asociacion && string.IsNullOrWhiteSpace(item.Clave)) v.ClaveAsociacionHash = item.NuevaClaveHash;
                    v.ClientesIds ??= new List<string>();
                    if (!v.ClientesIds.Contains(cliente.Id)) v.ClientesIds.Add(cliente.Id);
                    if (string.IsNullOrEmpty(v.ClienteId)) { v.ClienteId = cliente.Id; v.Estado = "Activo"; }
                    if (v.ClienteId == cliente.Id) v.ClienteNombreCompleto = cliente.NombreCompleto;
                    if (!item.Asociacion && item.Nuevo == null) { v.Color = item.Color; v.TipoVehiculo = item.Tipo; }
                    if (item.Nuevo != null || item.Asociacion)
                        auditoriasIntento.Add(new AuditoriaVehiculo(item.Nuevo != null ? "Creacion de vehiculo" : "Asociacion de cliente a vehiculo compartido", id, antesVehiculo, AuditCampos.CapturarVehiculo(v), v.Patente));
                    var vref = _firestore.Collection("vehiculos").Document(id);
                    if (item.Nuevo != null && !reutilizado) tx.Create(vref, v); else tx.Set(vref, v);
                    if (item.Propuesta != null)
                    {
                        item.Propuesta.VehiculoId = id;
                        if (reutilizado) tx.Set(_firestore.Collection("vehicleCatalogueProposals").Document(id), item.Propuesta);
                        else tx.Create(_firestore.Collection("vehicleCatalogueProposals").Document(id), item.Propuesta);
                    }
                }
                cliente.VehiculosIds = seleccion.Keys.ToList();
                if (!crear) cliente.Estado = clienteSnapshot.ConvertTo<Cliente>().Estado;
                auditoriasClienteIntento.Add(new AuditoriaCliente(crear ? new() : AuditCampos.CapturarCliente(clienteSnapshot.ConvertTo<Cliente>()), AuditCampos.CapturarCliente(cliente), cliente.NombreCompleto));
                if (crear) tx.Create(clienteRef, cliente); else tx.Set(clienteRef, cliente);
                foreach (var (item, id) in idsGuardados) item.Nuevo!.Id = id;
                return (cliente, solicitados, auditoriasIntento, auditoriasClienteIntento);
            }
            return new PreparedRegistration(tx, StageWrites);
        }
    }

    internal sealed class ClientUpdateInputs
    {
        private readonly Cliente cliente;
        private readonly DocumentReference reference;
        private ClientUpdateInputs(Cliente cliente, DocumentReference reference) { this.cliente = cliente; this.reference = reference; }
        internal static ClientUpdateInputs Create(ClienteService service, Cliente original)
        {
            var copy = CopiarCliente(original);
            copy.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
            return new ClientUpdateInputs(copy, service._firestore.Collection("clientes").Document(copy.Id));
        }
        internal PreparedClientUpdate Bind(Transaction tx) => PreparedClientUpdate.Create(tx, reference, cliente);
        internal void Publish(Cliente original) { original.NotificarPorWhatsApp = cliente.NotificarPorWhatsApp; original.NotificarPorEmail = cliente.NotificarPorEmail; }
    }

    internal sealed class PreparedClientUpdate
    {
        private readonly Transaction transaction;
        private readonly DocumentReference reference;
        private readonly Cliente cliente;
        private bool used;
        private PreparedClientUpdate(Transaction transaction, DocumentReference reference, Cliente cliente) { this.transaction = transaction; this.reference = reference; this.cliente = cliente; }
        internal static PreparedClientUpdate Create(Transaction tx, DocumentReference reference, Cliente original)
        {
            var cliente = CopiarCliente(original);
            cliente.NormalizarPreferenciasNotificacion(solicitudExplicita: true);
            if (reference.Id != cliente.Id) throw new ArgumentException("Client ID does not match reference.");
            return new PreparedClientUpdate(tx, reference, cliente);
        }
        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(transaction, tx) || used) throw new InvalidOperationException("Invalid client update transaction or already staged.");
            used = true;
            tx.Set(reference, cliente, SetOptions.Overwrite);
        }
    }

    internal ClientUpdateInputs CreateClientUpdateInputs(Cliente cliente) => ClientUpdateInputs.Create(this, cliente);
    internal PreparedClientUpdate BindClientUpdate(Transaction tx, ClientUpdateInputs inputs) => inputs.Bind(tx);
    internal void StageClientUpdate(Transaction tx, PreparedClientUpdate plan) => plan.Stage(tx);

    public async Task ActualizarCliente(Cliente cliente)
    {
        var inputs = CreateClientUpdateInputs(cliente);
        await _firestore.RunTransactionAsync(tx => { StageClientUpdate(tx, BindClientUpdate(tx, inputs)); return Task.FromResult(true); });
        inputs.Publish(cliente);
    }

    public async Task EliminarCliente(string id)
    {
        await _firestore.Collection("clientes").Document(id).DeleteAsync();
    }

    /// <summary>
    /// Verifica si un tipo de documento está siendo usado por algún cliente.
    /// Útil para prevenir la eliminación de tipos en uso.
    /// </summary>
    /// <param name="tipoDocumento">Nombre del tipo de documento a verificar</param>
    /// <returns>True si hay al menos un cliente usando este tipo de documento</returns>
    public async Task<bool> ExisteTipoDocumentoEnUso(string tipoDocumento)
    {
        if (string.IsNullOrWhiteSpace(tipoDocumento))
            return false;

        var clientesRef = _firestore.Collection("clientes");
        var query = clientesRef.WhereEqualTo("TipoDocumento", tipoDocumento).Limit(1);
        var snapshot = await query.GetSnapshotAsync();
        return snapshot.Count > 0;
    }

    private object GetPropValue(object src, string propName)
    {
        if (src == null) return null;
        if (string.IsNullOrEmpty(propName)) return null;

        if (propName == "NombreCompleto") return ((Cliente)src).NombreCompleto;

        return src.GetType().GetProperty(propName)?.GetValue(src, null);
    }
}
