using Firebase.Models;
using Firebase.Services;
using Google.Cloud.Firestore;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Servicio para la gestión de vehículos en Firestore.
/// Soporta vehículos con múltiples clientes asociados mediante clave de asociación.
/// </summary>
public class VehiculoService
{
    // Preserve the current availability branch order, including the early orphan result.
    public async Task<object> EvaluarDisponibilidadPatente(string patente, string marca, string modelo)
    {
            if (string.IsNullOrWhiteSpace(patente))
            {
                return (new { existe = false });
            }

            var vehiculoExistente = await ObtenerVehiculoPorPatente(patente.ToUpper());

            // CASO 1: No existe ningún vehículo con esa patente → OK, puede crear
            if (vehiculoExistente == null)
            {
                return (new { existe = false });
            }

            if (VehiculoService.EsHuerfanoReclamable(vehiculoExistente))
                return (new { existe = false, asociable = true });

            // CASO 2: Existe vehículo ACTIVO → ERROR, patente duplicada
            if (vehiculoExistente.Estado == "Activo")
            {
                return (new
                {
                    existe = false,
                    asociable = TieneClientesAsignados(vehiculoExistente),
                    error = $"Ya existe un vehículo activo con la patente {vehiculoExistente.Patente} ({vehiculoExistente.TipoVehiculo} - {vehiculoExistente.Marca} {vehiculoExistente.Modelo}). No se pueden registrar patentes duplicadas."
                });
            }

            // CASO 3: Existe vehículo INACTIVO pero CON DUEÑO → ERROR, no se puede reasignar
            if (TieneClientesAsignados(vehiculoExistente))
            {
                return (new
                {
                    existe = false,
                    error = $"Ya existe un vehículo con la patente {vehiculoExistente.Patente} asignado al cliente {vehiculoExistente.ClienteNombreCompleto}. No se pueden registrar patentes duplicadas."
                });
            }

            // CASO 4: Existe vehículo INACTIVO, SIN DUEÑO, con misma marca y modelo → REASIGNACIÓN
            if (VehiculoService.EsHuerfanoReclamable(vehiculoExistente) && vehiculoExistente.Marca.Equals(marca, StringComparison.OrdinalIgnoreCase) &&
                vehiculoExistente.Modelo.Equals(modelo, StringComparison.OrdinalIgnoreCase))
            {
                return (new
                {
                    existe = true,
                    vehiculo = new
                    {
                        id = vehiculoExistente.Id,
                        patente = vehiculoExistente.Patente,
                        marca = vehiculoExistente.Marca,
                        modelo = vehiculoExistente.Modelo,
                        color = vehiculoExistente.Color,
                        tipoVehiculo = vehiculoExistente.TipoVehiculo
                    }
                });
            }

            // CASO 5: Existe vehículo INACTIVO, SIN DUEÑO, pero DIFERENTE marca/modelo → ERROR
            // Esto indica que la misma patente perteneció a un vehículo distinto
            return (new
            {
                existe = false,
                error = $"Ya existe un vehículo registrado con la patente {vehiculoExistente.Patente}, pero es un {vehiculoExistente.TipoVehiculo} {vehiculoExistente.Marca} {vehiculoExistente.Modelo}. Está ingresando datos de un {marca} {modelo}. Verifique la patente."
            });
    }

    public async Task<object> EvaluarClaveAsociacion(string patente, string claveAsociacion)
    {
            if (string.IsNullOrWhiteSpace(patente))
            {
                return (new {
                    valida = false,
                    error = "La patente y la clave de asociación son obligatorias."
                });
            }

            var vehiculo = await ValidarClaveYObtenerVehiculo(
                patente.ToUpper(),
                claveAsociacion ?? ""
            );

            if (vehiculo == null)
            {
                return (new {
                    valida = false,
                    error = "La clave de asociación no es válida para este vehículo."
                });
            }

            return (new
            {
                valida = true,
                esHuerfano = VehiculoService.EsHuerfanoReclamable(vehiculo),
                vehiculo = new
                {
                    id = vehiculo.Id,
                    patente = vehiculo.Patente,
                    marca = vehiculo.Marca,
                    modelo = vehiculo.Modelo,
                    color = vehiculo.Color,
                    tipoVehiculo = vehiculo.TipoVehiculo,
                    clienteNombreCompleto = vehiculo.ClienteNombreCompleto
                }
            });
    }

    public async Task<(Vehiculo Vehiculo, Dictionary<string, string> CamposAntes)> EliminarConCaptura(string id)
    {
        var vehiculo = await ObtenerVehiculo(id);
        var antes = AuditCampos.CapturarVehiculo(vehiculo);
        await EliminarVehiculo(id);
        return (vehiculo, antes);
    }

    public async Task<Vehiculo> PrepararEdicion(Vehiculo vehiculo)
    {
        var original = await ObtenerVehiculo(vehiculo.Id);
        if (original == null) return null;

        vehiculo.Patente = original.Patente;
        vehiculo.TipoVehiculo = original.TipoVehiculo;
        vehiculo.Marca = original.Marca;
        vehiculo.ClienteId = original.ClienteId;
        vehiculo.ClienteNombreCompleto = original.ClienteNombreCompleto;
        vehiculo.ClientesIds = original.ClientesIds;
        vehiculo.ClaveAsociacionHash = original.ClaveAsociacionHash;
        vehiculo.Estado = original.Estado;
        return original;
    }

    public record ResultadoDesactivacion(string Error, Vehiculo Antes = null,
        Vehiculo Despues = null, Dictionary<string, string> CamposAntes = null);

    public async Task<ResultadoDesactivacion> DesactivarSinClientes(string id)
    {
        var vehiculo = await ObtenerVehiculo(id);
        if (vehiculo == null)
            return new("Vehículo no encontrado.");
        if (TieneClientesAsignados(vehiculo))
            return new($"No se puede desactivar el vehículo porque está asignado al cliente: {vehiculo.ClienteNombreCompleto}. Para desactivarlo, primero remuévalo del cliente desde la edición del cliente.");

        var antes = AuditCampos.CapturarVehiculo(vehiculo);
        await CambiarEstadoVehiculo(id, "Inactivo");
        var despues = await ObtenerVehiculo(id);
        return new(null, vehiculo, despues, antes);
    }

    private static bool TieneClientesAsignados(Vehiculo vehiculo) =>
        !string.IsNullOrEmpty(vehiculo.ClienteId) || (vehiculo.ClientesIds?.Any() ?? false);

    private readonly FirestoreDb _firestore;

    public VehiculoService(FirestoreDb firestore)
    {
        _firestore = firestore;
    }

    /// <summary>
    /// Genera una clave de asociación aleatoria de 8 caracteres alfanuméricos.
    /// Formato: XXXX-XXXX (letras mayúsculas y números, sin caracteres confusos como O, 0, I, 1, L).
    /// </summary>
    /// <returns>La clave en texto plano (debe mostrarse solo una vez al usuario).</returns>
    public static string GenerarClaveAsociacion()
    {
        // Caracteres sin ambigüedades (sin O, 0, I, 1, L)
        const string chars = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        using var rng = RandomNumberGenerator.Create();
        var bytes = new byte[8];
        rng.GetBytes(bytes);
        
        var result = new StringBuilder(9); // 8 chars + 1 hyphen
        for (int i = 0; i < 8; i++)
        {
            if (i == 4) result.Append('-');
            result.Append(chars[bytes[i] % chars.Length]);
        }
        return result.ToString();
    }

    /// <summary>
    /// Genera el hash SHA256 de una clave de asociación.
    /// </summary>
    /// <param name="claveTextoPlano">La clave en texto plano.</param>
    /// <returns>El hash SHA256 en formato hexadecimal.</returns>
    public static string HashClaveAsociacion(string claveTextoPlano)
    {
        if (string.IsNullOrEmpty(claveTextoPlano)) return string.Empty;
        
        // Normalizar: quitar guiones y convertir a mayúsculas
        var claveNormalizada = claveTextoPlano.Replace("-", "").ToUpperInvariant();
        
        using var sha256 = SHA256.Create();
        var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(claveNormalizada));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    /// <summary>
    /// Verifica si una clave de asociación coincide con el hash almacenado.
    /// </summary>
    /// <param name="claveTextoPlano">La clave ingresada por el usuario.</param>
    /// <param name="hashAlmacenado">El hash almacenado en el vehículo.</param>
    /// <returns>True si la clave es válida.</returns>
    public static bool ValidarClaveAsociacion(string claveTextoPlano, string hashAlmacenado)
    {
        if (string.IsNullOrEmpty(claveTextoPlano) || string.IsNullOrEmpty(hashAlmacenado))
            return false;
        
        var hashCalculado = HashClaveAsociacion(claveTextoPlano);
        return string.Equals(hashCalculado, hashAlmacenado, StringComparison.OrdinalIgnoreCase);
    }

    public static bool EsHuerfanoReclamable(Vehiculo v) => v.Estado == "Inactivo" &&
        string.IsNullOrEmpty(v.ClienteId) && !(v.ClientesIds?.Any() ?? false) && string.IsNullOrEmpty(v.ClaveAsociacionHash);

    public async Task<List<Vehiculo>> ObtenerVehiculos(
        string searchTerm,
        List<string> tiposVehiculo,
        List<string> marcas,
        List<string> colores,
        int pageNumber,
        int pageSize,
        string sortBy,
        string sortOrder,
        List<string> estados = null)
    {
        var vehiculosRef = _firestore.Collection("vehiculos");
        var snapshot = await vehiculosRef.GetSnapshotAsync();
        var vehiculos = snapshot.Documents.Select(d => d.ConvertTo<Vehiculo>()).ToList();
        await ActualizarNombresTitulares(vehiculos);

        vehiculos = FiltrarVehiculos(vehiculos, searchTerm, tiposVehiculo, marcas, colores, estados);

        // Ordenamiento
        vehiculos = sortOrder?.ToLower() == "desc"
            ? vehiculos.OrderByDescending(v => GetPropValue(v, sortBy)).ToList()
            : vehiculos.OrderBy(v => GetPropValue(v, sortBy)).ToList();

        // Paginación
        return vehiculos
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToList();
    }

    public async Task<int> ObtenerTotalVehiculos(string searchTerm, List<string> tiposVehiculo, List<string> marcas, List<string> colores, List<string> estados = null)
    {
        var vehiculosRef = _firestore.Collection("vehiculos");
        var snapshot = await vehiculosRef.GetSnapshotAsync();
        var vehiculos = snapshot.Documents.Select(d => d.ConvertTo<Vehiculo>()).ToList();
        await ActualizarNombresTitulares(vehiculos);

        vehiculos = FiltrarVehiculos(vehiculos, searchTerm, tiposVehiculo, marcas, colores, estados);

        return vehiculos.Count;
    }

    private static List<Vehiculo> FiltrarVehiculos(List<Vehiculo> vehiculos, string searchTerm, List<string> tiposVehiculo, List<string> marcas, List<string> colores, List<string> estados)
    {
        // Filtrado por estado
        if (estados != null && estados.Any())
        {
            vehiculos = vehiculos.Where(v => estados.Contains(v.Estado)).ToList();
        }
        else
        {
            vehiculos = vehiculos.Where(v => v.Estado == "Activo").ToList();
        }

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            string term = searchTerm.ToLowerInvariant();
            vehiculos = vehiculos.Where(v =>
                v.Patente.ToLowerInvariant().Contains(term) ||
                v.Marca.ToLowerInvariant().Contains(term) ||
                v.Modelo.ToLowerInvariant().Contains(term) ||
                (v.ClienteNombreCompleto != null && v.ClienteNombreCompleto.ToLowerInvariant().Contains(term))
            ).ToList();
        }

        if (tiposVehiculo != null && tiposVehiculo.Any())
        {
            vehiculos = vehiculos.Where(v => tiposVehiculo.Contains(v.TipoVehiculo)).ToList();
        }

        if (marcas != null && marcas.Any())
        {
            vehiculos = vehiculos.Where(v => marcas.Contains(v.Marca)).ToList();
        }

        if (colores != null && colores.Any())
        {
            vehiculos = vehiculos.Where(v => colores.Contains(v.Color)).ToList();
        }

        return vehiculos;
    }

    public async Task<List<string>> ObtenerMarcasUnicas()
    {
        var snapshot = await _firestore.Collection("vehiculos").GetSnapshotAsync();
        var marcas = snapshot.Documents
            .Select(d => d.ConvertTo<Vehiculo>().Marca?.Trim())
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m!)
            .Distinct()
            .OrderBy(m => m)
            .ToList();
        return marcas;
    }

    public async Task<List<string>> ObtenerColoresUnicos()
    {
        var snapshot = await _firestore.Collection("vehiculos").GetSnapshotAsync();
        var colores = snapshot.Documents
            .Select(d => d.ConvertTo<Vehiculo>().Color?.Trim())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!)
            .Distinct()
            .OrderBy(c => c)
            .ToList();
        return colores;
    }

    public async Task<Vehiculo?> ObtenerVehiculo(string id)
    {
        var doc = await _firestore.Collection("vehiculos").Document(id).GetSnapshotAsync();
        if (!doc.Exists) return null;
        var vehiculo = doc.ConvertTo<Vehiculo>();
        await ActualizarNombresTitulares(new() { vehiculo });
        return vehiculo;
    }

    public async Task<Vehiculo?> ObtenerVehiculoPorPatente(string patente)
    {
        var query = _firestore.Collection("vehiculos").WhereEqualTo("Patente", patente);
        var snapshot = await query.GetSnapshotAsync();
        if (snapshot.Documents.Count == 0) return null;
        var vehiculo = snapshot.Documents[0].ConvertTo<Vehiculo>();
        await ActualizarNombresTitulares(new() { vehiculo });
        return vehiculo;
    }

    public async Task<List<Vehiculo>> ObtenerVehiculosPorCliente(string clienteId)
    {
        // Buscar vehículos donde el cliente es el dueño principal o está en la lista de clientes asociados
        var snapshot = await _firestore.Collection("vehiculos").GetSnapshotAsync();
        var vehiculos = snapshot.Documents
            .Select(d => d.ConvertTo<Vehiculo>())
            .Where(v => v.ClienteId == clienteId || 
                       (v.ClientesIds != null && v.ClientesIds.Contains(clienteId)))
            .ToList();
        await ActualizarNombresTitulares(vehiculos);
        return vehiculos;
    }

    /// <summary>
    /// Obtiene todos los vehículos activos disponibles para asociación (para dropdown de asociación).
    /// </summary>
    public async Task<List<Vehiculo>> ObtenerVehiculosParaAsociacion()
    {
        var snapshot = await _firestore.Collection("vehiculos").GetSnapshotAsync();
        var vehiculos = snapshot.Documents
            .Select(d => d.ConvertTo<Vehiculo>())
            .Where(v => (v.Estado == "Activo" && !string.IsNullOrEmpty(v.ClaveAsociacionHash)) || EsHuerfanoReclamable(v))
            .ToList();
        await ActualizarNombresTitulares(vehiculos);
        return vehiculos;
    }

    /// <summary>
    /// Valida la clave de asociación para un vehículo específico.
    /// </summary>
    /// <param name="patente">La patente del vehículo.</param>
    /// <param name="claveTextoPlano">La clave de asociación ingresada.</param>
    /// <returns>El vehículo si la clave es válida, null en caso contrario.</returns>
    public async Task<Vehiculo?> ValidarClaveYObtenerVehiculo(string patente, string claveTextoPlano)
    {
        var vehiculo = await ObtenerVehiculoPorPatente(patente);
        if (vehiculo == null) return null;
        
        if (string.IsNullOrWhiteSpace(claveTextoPlano)) return EsHuerfanoReclamable(vehiculo) ? vehiculo : null;
        if (vehiculo.Estado != "Activo" || !ValidarClaveAsociacion(claveTextoPlano, vehiculo.ClaveAsociacionHash ?? "")) return null;
        
        return vehiculo;
    }

    /// <summary>
    /// Asocia un cliente a un vehículo existente.
    /// </summary>
    /// <param name="vehiculoId">ID del vehículo.</param>
    /// <param name="clienteId">ID del cliente a asociar.</param>
    /// <returns>True si la asociación fue exitosa.</returns>
    public async Task<bool> ReclamarVehiculoSinDueno(string vehiculoId, Cliente cliente, string nuevaClave = "")
    {
        if (string.IsNullOrWhiteSpace(nuevaClave)) return false;
        return await VincularCliente(vehiculoId, cliente.Id, HashClaveAsociacion(nuevaClave), true);
    }

    public async Task<bool> AsociarClienteAVehiculo(string vehiculoId, string clienteId, string clave = "") =>
        await VincularCliente(vehiculoId, clienteId, HashClaveAsociacion(clave), false);

    public async Task<bool> AsociarClienteConHash(string vehiculoId, string clienteId, string hash) =>
        await VincularCliente(vehiculoId, clienteId, hash, false);

    private async Task<bool> VincularCliente(string vehiculoId, string clienteId, string? clave, bool sinDueno)
    {
        if (string.IsNullOrWhiteSpace(vehiculoId) || string.IsNullOrWhiteSpace(clienteId)) return false;
        return await _firestore.RunTransactionAsync(async tx =>
        {
            var plan = await ReadVehicleLink(tx, vehiculoId, clienteId, clave, sinDueno);
            if (plan == null) return false;
            StageVehicleLink(tx, plan);
            return true;
        });
    }

    internal sealed class PreparedVehicleLink
    {
        private readonly Transaction transaction;
        private readonly DocumentReference vehicleRef, clientRef;
        private readonly Vehiculo vehicle;
        private readonly string vehicleId;
        private bool used;
        internal string Patente => vehicle.Patente;
        internal string VehicleInfo => $"{vehicle.Marca} {vehicle.Modelo} - {vehicle.Color}";
        private PreparedVehicleLink(Transaction tx, DocumentReference vehicleRef, DocumentReference clientRef, Vehiculo vehicle, string vehicleId)
        { transaction = tx; this.vehicleRef = vehicleRef; this.clientRef = clientRef; this.vehicle = vehicle; this.vehicleId = vehicleId; }

        internal static async Task<PreparedVehicleLink?> Read(VehiculoService service, Transaction tx, string vehicleId, string clientId, string? hash, bool claimMode)
        {
            if (string.IsNullOrWhiteSpace(vehicleId) || string.IsNullOrWhiteSpace(clientId)) return null;
            var vehicleRef = service._firestore.Collection("vehiculos").Document(vehicleId);
            var clientRef = service._firestore.Collection("clientes").Document(clientId);
            var vehicleSnapshot = await tx.GetSnapshotAsync(vehicleRef);
            var clientSnapshot = await tx.GetSnapshotAsync(clientRef);
            if (!vehicleSnapshot.Exists || !clientSnapshot.Exists) return null;
            var vehicle = vehicleSnapshot.ConvertTo<Vehiculo>();
            _ = clientSnapshot.ConvertTo<Cliente>();
            if (claimMode)
            {
                if (!EsHuerfanoReclamable(vehicle) || string.IsNullOrWhiteSpace(hash)) return null;
                vehicle.ClienteId = clientId;
                vehicle.ClientesIds = new List<string> { clientId };
                vehicle.ClaveAsociacionHash = hash;
                vehicle.Estado = "Activo";
            }
            else
            {
                if (vehicle.Estado != "Activo" || string.IsNullOrEmpty(hash) || !string.Equals(hash, vehicle.ClaveAsociacionHash, StringComparison.OrdinalIgnoreCase)) return null;
                vehicle.ClientesIds ??= new List<string>();
                if (!vehicle.ClientesIds.Contains(clientId)) vehicle.ClientesIds.Add(clientId);
            }
            return new PreparedVehicleLink(tx, vehicleRef, clientRef, vehicle, vehicleId);
        }

        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(transaction, tx) || used) throw new InvalidOperationException("Invalid vehicle link transaction or already staged.");
            used = true;
            tx.Set(vehicleRef, vehicle);
            tx.Update(clientRef, "VehiculosIds", FieldValue.ArrayUnion(vehicleId));
        }
    }

    internal Task<PreparedVehicleLink?> ReadVehicleLink(Transaction tx, string vehicleId, string clientId, string? hash, bool claimMode) =>
        PreparedVehicleLink.Read(this, tx, vehicleId, clientId, hash, claimMode);
    internal void StageVehicleLink(Transaction tx, PreparedVehicleLink plan) => plan.Stage(tx);

    /// <summary>
    /// Desvincula un cliente de un vehículo.
    /// </summary>
    /// <param name="vehiculoId">ID del vehículo.</param>
    /// <param name="clienteId">ID del cliente a desvincular.</param>
    /// <returns>True si la desvinculación fue exitosa.</returns>
    public async Task<bool> DesvincularClienteDeVehiculo(string vehiculoId, string clienteId)
    {
        if (string.IsNullOrWhiteSpace(vehiculoId) || string.IsNullOrWhiteSpace(clienteId)) return false;
        return await _firestore.RunTransactionAsync(async tx =>
        {
            var plan = await ReadVehicleUnlink(tx, vehiculoId, clienteId);
            if (plan == null) return false;
            StageVehicleUnlink(tx, plan);
            return true;
        });
    }

    internal sealed class PreparedVehicleUnlink
    {
        private readonly Transaction transaction;
        private readonly DocumentReference vehicleRef, clientRef;
        private readonly Vehiculo vehicle;
        private readonly string vehicleId;
        private bool used;
        internal string Patente => vehicle.Patente;
        private PreparedVehicleUnlink(Transaction tx, DocumentReference vehicleRef, DocumentReference clientRef, Vehiculo vehicle, string vehicleId)
        { transaction = tx; this.vehicleRef = vehicleRef; this.clientRef = clientRef; this.vehicle = vehicle; this.vehicleId = vehicleId; }

        internal static async Task<PreparedVehicleUnlink?> Read(VehiculoService service, Transaction tx, string vehiculoId, string clienteId)
        {
            if (string.IsNullOrWhiteSpace(vehiculoId) || string.IsNullOrWhiteSpace(clienteId)) return null;
            var vehiculoRef = service._firestore.Collection("vehiculos").Document(vehiculoId);
            var clienteRef = service._firestore.Collection("clientes").Document(clienteId);
            var vehiculoSnapshot = await tx.GetSnapshotAsync(vehiculoRef);
            var clienteSnapshot = await tx.GetSnapshotAsync(clienteRef);
            if (!vehiculoSnapshot.Exists || !clienteSnapshot.Exists) return null;
            var vehiculo = vehiculoSnapshot.ConvertTo<Vehiculo>();
            if (vehiculo.ClienteId != clienteId && !(vehiculo.ClientesIds?.Contains(clienteId) ?? false)) return null;
            vehiculo.ClientesIds ??= new List<string>();
            if (vehiculo.ClienteId == clienteId && vehiculo.ClientesIds.Any(id => !string.IsNullOrWhiteSpace(id) && id != clienteId)) return null;
            vehiculo.ClientesIds.RemoveAll(id => id == clienteId);
            if (vehiculo.ClienteId == clienteId)
            {
                vehiculo.ClienteId = "";
                vehiculo.ClienteNombreCompleto = null;
            }
            if (string.IsNullOrEmpty(vehiculo.ClienteId) && !vehiculo.ClientesIds.Any())
            {
                vehiculo.Estado = "Inactivo";
                vehiculo.ClaveAsociacionHash = null;
            }
            return new PreparedVehicleUnlink(tx, vehiculoRef, clienteRef, vehiculo, vehiculoId);
        }

        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(transaction, tx) || used) throw new InvalidOperationException("Invalid vehicle unlink transaction or already staged.");
            used = true;
            tx.Set(vehicleRef, vehicle);
            tx.Update(clientRef, "VehiculosIds", FieldValue.ArrayRemove(vehicleId));
        }
    }

    internal Task<PreparedVehicleUnlink?> ReadVehicleUnlink(Transaction tx, string vehicleId, string clientId) =>
        PreparedVehicleUnlink.Read(this, tx, vehicleId, clientId);
    internal void StageVehicleUnlink(Transaction tx, PreparedVehicleUnlink plan) => plan.Stage(tx);

    // Nuevo método para obtener vehículos disponibles (sin dueño o todos, según necesidad)
    // Para el dropdown de clientes, queremos ver todos, o filtrar.
    public async Task<List<Vehiculo>> ObtenerTodosVehiculos()
    {
        var snapshot = await _firestore.Collection("vehiculos").GetSnapshotAsync();
        var vehiculos = snapshot.Documents.Select(d => d.ConvertTo<Vehiculo>()).ToList();
        await ActualizarNombresTitulares(vehiculos);
        return vehiculos;
    }

    /// <summary>
    /// Cambia el estado de un vehículo (Activar/Desactivar)
    /// </summary>
    public async Task CambiarEstadoVehiculo(string id, string nuevoEstado)
    {
        var referencia = _firestore.Collection("vehiculos").Document(id);
        await _firestore.RunTransactionAsync(async tx =>
        {
            var snapshot = await tx.GetSnapshotAsync(referencia);
            if (!snapshot.Exists) throw new Exception("Vehículo no encontrado");
            var vehiculo = snapshot.ConvertTo<Vehiculo>();
            if (nuevoEstado == "Activo" && string.IsNullOrEmpty(vehiculo.ClienteId) && !(vehiculo.ClientesIds?.Any() ?? false))
                throw new InvalidOperationException("No se puede activar un vehículo sin dueño.");
            tx.Update(referencia, "Estado", nuevoEstado);
        });
    }

    public Task CrearVehiculo(Vehiculo vehiculo) => CrearVehiculoConPropuesta(vehiculo, null);

    public async Task CrearVehiculoConPropuesta(Vehiculo vehiculo, VehicleCatalogueProposal? propuesta)
    {
        vehiculo.Patente = VehiclePlateGuard.Normalize(vehiculo.Patente);
        var vehicleRef = _firestore.Collection("vehiculos").Document();
        var guard = VehiclePlateGuard.Reference(_firestore, vehiculo.Patente);
        vehiculo.Id = vehicleRef.Id;
        if (propuesta != null) propuesta.VehiculoId = vehicleRef.Id;
        await _firestore.RunTransactionAsync(async tx =>
        {
            await tx.GetSnapshotAsync(guard);
            var existing = await tx.GetSnapshotAsync(_firestore.Collection("vehiculos")
                .WhereEqualTo("Patente", vehiculo.Patente).Limit(1));
            if (existing.Count != 0) throw new VehiclePlateAlreadyExistsException();
            VehiclePlateGuard.Touch(tx, guard);
            tx.Create(vehicleRef, vehiculo);
            if (propuesta != null)
                tx.Create(_firestore.Collection("vehicleCatalogueProposals").Document(vehicleRef.Id), propuesta);
        });
    }

    internal sealed class VehicleUpdateInputs
    {
        private readonly DocumentReference reference;
        private readonly string modelo, color;
        private VehicleUpdateInputs(DocumentReference reference, string modelo, string color) { this.reference = reference; this.modelo = modelo; this.color = color; }
        internal static VehicleUpdateInputs Create(VehiculoService service, Vehiculo vehicle) =>
            new(service._firestore.Collection("vehiculos").Document(vehicle.Id), vehicle.Modelo, vehicle.Color);
        internal PreparedVehicleUpdate Bind(Transaction tx) => PreparedVehicleUpdate.Create(tx, reference, modelo, color);
    }

    internal sealed class PreparedVehicleUpdate
    {
        private readonly Transaction transaction;
        private readonly DocumentReference reference;
        private readonly string modelo, color;
        private bool used;
        private PreparedVehicleUpdate(Transaction tx, DocumentReference reference, string modelo, string color) { transaction = tx; this.reference = reference; this.modelo = modelo; this.color = color; }
        internal static PreparedVehicleUpdate Create(Transaction tx, DocumentReference reference, string modelo, string color) => new(tx, reference, modelo, color);
        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(transaction, tx) || used) throw new InvalidOperationException("Invalid vehicle update transaction or already staged.");
            used = true;
            tx.Update(reference, new Dictionary<string, object> { ["Modelo"] = modelo, ["Color"] = color });
        }
    }

    internal VehicleUpdateInputs CreateVehicleUpdateInputs(Vehiculo vehicle) => VehicleUpdateInputs.Create(this, vehicle);
    internal PreparedVehicleUpdate BindVehicleUpdate(Transaction tx, VehicleUpdateInputs inputs) => inputs.Bind(tx);
    internal void StageVehicleUpdate(Transaction tx, PreparedVehicleUpdate plan) => plan.Stage(tx);

    public async Task ActualizarDatosVehiculo(Vehiculo vehiculo)
    {
        var inputs = CreateVehicleUpdateInputs(vehiculo);
        await _firestore.RunTransactionAsync(tx => { StageVehicleUpdate(tx, BindVehicleUpdate(tx, inputs)); return Task.FromResult(true); });
    }

    public async Task<bool> RotarClave(string vehiculoId, string clienteId, string hash)
    {
        if (string.IsNullOrWhiteSpace(vehiculoId) || string.IsNullOrWhiteSpace(clienteId)) return false;
        return await _firestore.RunTransactionAsync(async tx =>
        {
            var plan = await ReadKeyRotation(tx, vehiculoId, clienteId, hash);
            if (plan == null) return false;
            StageKeyRotation(tx, plan);
            return true;
        });
    }

    internal sealed class PreparedKeyRotation
    {
        private readonly Transaction transaction;
        private readonly DocumentReference reference;
        private readonly string hash;
        private bool used;
        internal string Patente { get; }
        private PreparedKeyRotation(Transaction transaction, DocumentReference reference, string hash, string patente) =>
            (this.transaction, this.reference, this.hash, Patente) = (transaction, reference, hash, patente);

        internal static async Task<PreparedKeyRotation?> Read(VehiculoService service, Transaction tx, string vehicleId, string clientId, string hash)
        {
            if (string.IsNullOrWhiteSpace(vehicleId) || string.IsNullOrWhiteSpace(clientId)) return null;
            var reference = service._firestore.Collection("vehiculos").Document(vehicleId);
            var snapshot = await tx.GetSnapshotAsync(reference);
            if (!snapshot.Exists) return null;
            var vehicle = snapshot.ConvertTo<Vehiculo>();
            if (vehicle.ClienteId != clientId) return null;
            return new PreparedKeyRotation(tx, reference, hash, vehicle.Patente);
        }

        internal void Stage(Transaction tx)
        {
            if (!ReferenceEquals(transaction, tx) || used) throw new InvalidOperationException("Invalid key rotation transaction or already staged.");
            used = true;
            tx.Update(reference, "ClaveAsociacionHash", hash);
        }
    }

    internal Task<PreparedKeyRotation?> ReadKeyRotation(Transaction tx, string vehicleId, string clientId, string hash) =>
        PreparedKeyRotation.Read(this, tx, vehicleId, clientId, hash);
    internal void StageKeyRotation(Transaction tx, PreparedKeyRotation plan) => plan.Stage(tx);

    public async Task ActualizarVehiculo(Vehiculo vehiculo)
    {
        var docRef = _firestore.Collection("vehiculos").Document(vehiculo.Id);
        await docRef.SetAsync(vehiculo, SetOptions.Overwrite);
    }

    public async Task EliminarVehiculo(string id)
    {
        await _firestore.Collection("vehiculos").Document(id).DeleteAsync();
    }

    /// <summary>
    /// Verifica si un tipo de vehículo está siendo usado por algún vehículo.
    /// Útil para prevenir la eliminación de tipos en uso.
    /// </summary>
    /// <param name="tipoVehiculo">Nombre del tipo de vehículo a verificar</param>
    /// <returns>True si hay al menos un vehículo usando este tipo</returns>
    public async Task<bool> ExisteTipoVehiculoEnUso(string tipoVehiculo)
    {
        if (string.IsNullOrWhiteSpace(tipoVehiculo))
            return false;

        var vehiculosRef = _firestore.Collection("vehiculos");
        var query = vehiculosRef.WhereEqualTo("TipoVehiculo", tipoVehiculo).Limit(1);
        var snapshot = await query.GetSnapshotAsync();
        return snapshot.Count > 0;
    }

    private async Task ActualizarNombresTitulares(List<Vehiculo> vehiculos)
    {
        var ids = vehiculos.Select(v => v.ClienteId).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
        var nombres = new Dictionary<string, string>();
        if (ids.Count > 0)
        {
            var referencias = ids.Select(id => _firestore.Collection("clientes").Document(id));
            var documentos = await _firestore.GetAllSnapshotsAsync(referencias);
            foreach (var doc in documentos)
                if (doc.Exists) nombres[doc.Id] = doc.ConvertTo<Cliente>().NombreCompleto;
        }
        foreach (var vehiculo in vehiculos)
            if (!string.IsNullOrEmpty(vehiculo.ClienteId))
                vehiculo.ClienteNombreCompleto = nombres.GetValueOrDefault(vehiculo.ClienteId);
    }

    private object GetPropValue(object src, string propName)
    {
        if (src == null) return null;
        if (string.IsNullOrEmpty(propName)) return null;

        return src.GetType().GetProperty(propName)?.GetValue(src, null);
    }
}
