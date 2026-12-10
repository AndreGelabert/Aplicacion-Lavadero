using Firebase.Models;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;

/// <summary>
/// Servicio para la gestión de personal (empleados) en Firestore.
/// Proporciona operaciones de consulta, filtrado, paginación, búsqueda y ordenamiento.
/// </summary>
public class PersonalService
{
    #region Constantes
    private const string COLLECTION_NAME = "empleados";
    private const string ESTADO_DEFECTO = "Activo";
    private const string ORDEN_DEFECTO = "NombreCompleto";
    private const string DIRECCION_DEFECTO = "asc";
    #endregion

    #region Dependencias
    private static int _authCacheVersion;
    private readonly FirestoreDb _firestore;
    private readonly IMemoryCache? _cache;
    internal Func<Task> BeforeMembershipTransaction { get; set; }

    /// <summary>
    /// Inicializa una nueva instancia del servicio de personal.
    /// </summary>
    /// <param name="firestore">Instancia de la base de datos Firestore.</param>
    /// <param name="cache">Caché opcional para evitar lecturas repetidas en revalidación de sesión.</param>
    public PersonalService(FirestoreDb firestore, IMemoryCache? cache = null)
    {
        _firestore = firestore ?? throw new ArgumentNullException(nameof(firestore));
        _cache = cache;
    }

    internal static void InvalidateAllAuthCaches() => Interlocked.Increment(ref _authCacheVersion);

    private void InvalidateAuthCache(string uid)
    {
        if (_cache == null || string.IsNullOrWhiteSpace(uid)) return;
        _cache.Remove($"empleado_auth:{Volatile.Read(ref _authCacheVersion)}:{uid}");
    }

    /// <summary>
    /// Obtiene el rol y estado actual de un empleado por UID, cacheado brevemente para revalidación de sesión.
    /// </summary>
    public async Task<(string Rol, string Estado)?> ObtenerRolYEstadoEmpleadoAsync(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return null;

        var cacheKey = $"empleado_auth:{Volatile.Read(ref _authCacheVersion)}:{uid}";
        if (_cache != null && _cache.TryGetValue<(string Rol, string Estado)?>(cacheKey, out var cached))
            return cached;

        var snapshot = await _firestore.Collection(COLLECTION_NAME).Document(uid).GetSnapshotAsync();
        (string Rol, string Estado)? result = snapshot.Exists
            ? (
                snapshot.TryGetValue<string>("Rol", out var rol) ? rol : string.Empty,
                snapshot.TryGetValue<string>("Estado", out var estado) ? estado : string.Empty
              )
            : null;

        _cache?.Set(cacheKey, result, TimeSpan.FromSeconds(15));
        return result;
    }
    #endregion

    #region Operaciones de Consulta

    /// <summary>
    /// Obtiene una lista paginada de empleados aplicando filtros y ordenamiento.
    /// </summary>
    /// <param name="estados">Lista de estados a filtrar (null para solo activos por defecto).</param>
    /// <param name="roles">Lista de roles a filtrar (null para todos).</param>
    /// <param name="pageNumber">Número de página (1-based).</param>
    /// <param name="pageSize">Cantidad de elementos por página.</param>
    /// <param name="sortBy">Campo por el cual ordenar.</param>
    /// <param name="sortOrder">Dirección del ordenamiento (asc/desc).</param>
    /// <returns>Lista de empleados filtrados, ordenados y paginados.</returns>
    public async Task<List<Empleado>> ObtenerEmpleados(
        List<string> estados = null,
        List<string> roles = null,
        int pageNumber = 1,
        int pageSize = 10,
        string sortBy = null,
        string sortOrder = null)
    {
        ValidarParametrosPaginacion(pageNumber, pageSize);

        sortBy ??= ORDEN_DEFECTO;
        sortOrder ??= DIRECCION_DEFECTO;

        var empleados = await ObtenerEmpleadosFiltrados(estados, roles, sortBy, sortOrder);

        return AplicarPaginacion(empleados, pageNumber, pageSize);
    }

    /// <summary>
    /// Calcula el número total de páginas para los empleados filtrados.
    /// </summary>
    /// <param name="estados">Lista de estados a filtrar.</param>
    /// <param name="roles">Lista de roles a filtrar.</param>
    /// <param name="pageSize">Cantidad de elementos por página.</param>
    /// <returns>Número total de páginas.</returns>
    public async Task<int> ObtenerTotalPaginas(
        List<string> estados,
        List<string> roles,
        int pageSize)
    {
        if (pageSize <= 0)
            throw new ArgumentException("El tamaño de página debe ser mayor a 0", nameof(pageSize));

        var totalEmpleados = await ObtenerTotalEmpleados(estados, roles);
        return (int)Math.Ceiling(totalEmpleados / (double)pageSize);
    }

    /// <summary>
    /// Obtiene un empleado específico por su ID.
    /// </summary>
    /// <param name="id">ID del empleado.</param>
    /// <returns>El empleado encontrado o null si no existe.</returns>
    public async Task<Empleado> ObtenerEmpleado(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("El ID del empleado no puede estar vacío", nameof(id));

        var docRef = _firestore.Collection(COLLECTION_NAME).Document(id);
        var snapshot = await docRef.GetSnapshotAsync();

        return snapshot.Exists ? MapearDocumentoAEmpleado(snapshot) : null;
    }

    /// <summary>
    /// Obtiene TODOS los empleados sin aplicar filtro de estado.
    /// Útil para auditoría y reportes donde se necesitan empleados inactivos/eliminados.
    /// </summary>
    /// <returns>Lista completa de todos los empleados en la base de datos.</returns>
    public async Task<List<Empleado>> ObtenerEmpleadosSinFiltroEstado()
    {
        var query = _firestore.Collection(COLLECTION_NAME);
        var snapshot = await query.GetSnapshotAsync();

        return snapshot.Documents
            .Select(MapearDocumentoAEmpleado)
            .OrderBy(e => e.NombreCompleto)
            .ToList();
    }

    /// <summary>
    /// Busca empleados por término de búsqueda (nombre, email, rol).
    /// </summary>
    /// <param name="searchTerm">Término de búsqueda.</param>
    /// <param name="estados">Lista de estados a filtrar.</param>
    /// <param name="roles">Lista de roles a filtrar.</param>
    /// <param name="pageNumber">Número de página actual.</param>
    /// <param name="pageSize">Tamaño de página.</param>
    /// <param name="sortBy">Campo por el cual ordenar.</param>
    /// <param name="sortOrder">Dirección del ordenamiento.</param>
    /// <returns>Lista de empleados que coinciden con la búsqueda.</returns>
    public async Task<List<Empleado>> BuscarEmpleados(
        string searchTerm,
        List<string> estados = null,
        List<string> roles = null,
        int pageNumber = 1,
        int pageSize = 10,
        string sortBy = null,
        string sortOrder = null)
    {
        var baseFiltrada = await ObtenerEmpleadosFiltrados(estados, roles, sortBy, sortOrder);

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            baseFiltrada = AplicarBusqueda(baseFiltrada, searchTerm);
        }

        var ordenados = AplicarOrdenamiento(baseFiltrada, sortBy, sortOrder);
        return AplicarPaginacion(ordenados, Math.Max(pageNumber, 1), Math.Max(pageSize, 1));
    }

    /// <summary>
    /// Obtiene el total de empleados que coinciden con la búsqueda.
    /// </summary>
    /// <param name="searchTerm">Término de búsqueda.</param>
    /// <param name="estados">Lista de estados a filtrar.</param>
    /// <param name="roles">Lista de roles a filtrar.</param>
    /// <returns>Número total de empleados que coinciden.</returns>
    public async Task<int> ObtenerTotalEmpleadosBusqueda(
        string searchTerm,
        List<string> estados,
        List<string> roles)
    {
        estados = ConfigurarEstadosDefecto(estados);
        var baseFiltrada = await ObtenerEmpleadosFiltrados(estados, roles, ORDEN_DEFECTO, DIRECCION_DEFECTO);

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            baseFiltrada = AplicarBusqueda(baseFiltrada, searchTerm);
        }

        return baseFiltrada.Count;
    }

    /// <summary>
    /// Obtiene todos los roles activos registrados.
    /// </summary>
    /// <returns>Lista de roles activos únicos ordenados.</returns>
    public async Task<List<string>> ObtenerRolesUnicos()
    {
        var snapshot = await _firestore.Collection(RolService.COLLECTION_NAME).GetSnapshotAsync();
        return snapshot.Documents
            .Where(doc => !doc.ContainsField("Estado")
                || string.Equals(doc.GetValue<string>("Estado"), "Activo", StringComparison.OrdinalIgnoreCase))
            .Select(doc => doc.ContainsField("Nombre") ? doc.GetValue<string>("Nombre") : null)
            .Where(nombre => !string.IsNullOrWhiteSpace(nombre))
            .Select(nombre => nombre!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(nombre => nombre, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
    #endregion

    #region Operaciones CRUD

    /// <summary>
    /// Actualiza el rol de un empleado.
    /// </summary>
    /// <param name="id">ID del empleado.</param>
    /// <param name="nuevoRol">Nuevo rol a asignar.</param>
    public async Task ActualizarRol(string id, string nuevoRol)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("El ID del empleado no puede estar vacío", nameof(id));

        if (string.IsNullOrWhiteSpace(nuevoRol))
            throw new ArgumentException("El nuevo rol no puede estar vacío", nameof(nuevoRol));

        var employeeRef = _firestore.Collection(COLLECTION_NAME).Document(id);
        await employeeRef.UpdateAsync("Rol", nuevoRol);
        InvalidateAuthCache(id);
    }

    /// <summary>
    /// Cambia el estado de un empleado.
    /// </summary>
    /// <param name="id">ID del empleado.</param>
    /// <param name="nuevoEstado">Nuevo estado.</param>
    public async Task CambiarEstadoEmpleado(string id, string nuevoEstado)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("El ID del empleado no puede estar vacío", nameof(id));

        if (string.IsNullOrWhiteSpace(nuevoEstado))
            throw new ArgumentException("El nuevo estado no puede estar vacío", nameof(nuevoEstado));

        var employeeRef = _firestore.Collection(COLLECTION_NAME).Document(id);
        if (BeforeMembershipTransaction != null) await BeforeMembershipTransaction();
        await _firestore.RunTransactionAsync(async transaction =>
        {
            var employee = await transaction.GetSnapshotAsync(employeeRef);
            var version = await Firebase.Services.EmployeeMembershipVersion.ReadAsync(_firestore, transaction);
            // Update retains Firestore's missing-document failure and atomic rollback.
            transaction.Update(employeeRef, new Dictionary<string, object> { ["Estado"] = nuevoEstado });
            if (employee.Exists && (!employee.ContainsField("Estado") || employee.GetValue<string>("Estado") != nuevoEstado))
                Firebase.Services.EmployeeMembershipVersion.Advance(transaction, version);
        });
        InvalidateAuthCache(id);
    }
    #endregion

    #region Métodos Privados - Consultas Base

    /// <summary>
    /// Obtiene todos los empleados aplicando filtros y ordenamiento.
    /// </summary>
    /// <param name="estados">Lista de estados a filtrar.</param>
    /// <param name="roles">Lista de roles a filtrar.</param>
    /// <param name="sortBy">Campo por el cual ordenar.</param>
    /// <param name="sortOrder">Dirección del ordenamiento.</param>
    /// <returns>Lista de empleados filtrados y ordenados.</returns>
    private async Task<List<Empleado>> ObtenerEmpleadosFiltrados(
        List<string> estados,
        List<string> roles,
        string sortBy,
        string sortOrder)
    {
        estados = ConfigurarEstadosDefecto(estados);

        var query = ConstruirQueryFiltros(estados, roles);

        var snapshot = await query.GetSnapshotAsync();
        var empleados = snapshot.Documents
            .Select(MapearDocumentoAEmpleado)
            .ToList();

        return AplicarOrdenamiento(empleados, sortBy, sortOrder);
    }

    /// <summary>
    /// Obtiene el total de empleados que cumplen con los filtros.
    /// </summary>
    /// <param name="estados">Lista de estados a filtrar.</param>
    /// <param name="roles">Lista de roles a filtrar.</param>
    /// <returns>Número total de empleados.</returns>
    private async Task<int> ObtenerTotalEmpleados(
        List<string> estados,
        List<string> roles)
    {
        estados = ConfigurarEstadosDefecto(estados);

        var query = ConstruirQueryFiltros(estados, roles);

        var snapshot = await query.GetSnapshotAsync();
        return snapshot.Count;
    }
    #endregion

    #region Métodos Privados - Utilidades

    /// <summary>
    /// Configura la lista de estados por defecto si no se especificó ninguno.
    /// </summary>
    /// <param name="estados">Lista de estados seleccionados por el usuario.</param>
    /// <returns>Lista con al menos un estado; si estaba vacía, contiene "Activo".</returns>
    private static List<string> ConfigurarEstadosDefecto(List<string> estados)
    {
        estados ??= new List<string>();
        if (!estados.Any())
        {
            estados.Add(ESTADO_DEFECTO);
        }
        return estados;
    }

    /// <summary>
    /// Construye un query de Firestore aplicando filtros de estado y rol.
    /// </summary>
    /// <param name="estados">Lista de estados a filtrar.</param>
    /// <param name="roles">Lista de roles a filtrar.</param>
    /// <returns>Query de Firestore configurado.</returns>
    private Query ConstruirQueryFiltros(
        List<string> estados,
        List<string> roles)
    {
        Query query = _firestore.Collection(COLLECTION_NAME);

        if (estados?.Any() == true)
        {
            query = query.WhereIn("Estado", estados);
        }

        if (roles?.Any() == true)
        {
            query = query.WhereIn("Rol", roles);
        }

        return query;
    }

    /// <summary>
    /// Aplica ordenamiento a una lista de empleados.
    /// </summary>
    /// <param name="empleados">Lista de empleados a ordenar.</param>
    /// <param name="sortBy">Campo por el cual ordenar.</param>
    /// <param name="sortOrder">Dirección del ordenamiento.</param>
    /// <returns>Lista ordenada.</returns>
    private static List<Empleado> AplicarOrdenamiento(List<Empleado> empleados, string sortBy, string sortOrder)
    {
        sortBy ??= ORDEN_DEFECTO;
        sortOrder = (sortOrder ?? DIRECCION_DEFECTO).Trim().ToLowerInvariant();

        Func<Empleado, object> keySelector = sortBy switch
        {
            "NombreCompleto" => e => e.NombreCompleto,
            "Email" => e => e.Email,
            "Rol" => e => e.Rol,
            "Estado" => e => e.Estado,
            _ => e => e.NombreCompleto
        };

        var ordered = sortOrder == "desc"
            ? empleados.OrderByDescending(keySelector)
            : empleados.OrderBy(keySelector);

        return ordered.ToList();
    }

    /// <summary>
    /// Aplica paginación a una lista en memoria.
    /// </summary>
    /// <param name="lista">Lista a paginar.</param>
    /// <param name="pageNumber">Número de página.</param>
    /// <param name="pageSize">Tamaño de página.</param>
    /// <returns>Lista paginada.</returns>
    private static List<Empleado> AplicarPaginacion(List<Empleado> lista, int pageNumber, int pageSize)
        => lista.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToList();

    /// <summary>
    /// Aplica la lógica de búsqueda sobre una lista previamente filtrada.
    /// </summary>
    /// <param name="baseFiltrada">Lista base filtrada.</param>
    /// <param name="searchTerm">Término de búsqueda.</param>
    /// <returns>Lista filtrada por búsqueda.</returns>
    private static List<Empleado> AplicarBusqueda(List<Empleado> baseFiltrada, string searchTerm)
    {
        var term = searchTerm?.Trim() ?? string.Empty;
        if (term.Length == 0) return baseFiltrada;

        var termUpper = term.ToUpperInvariant();

        return baseFiltrada.Where(e =>
            (e.NombreCompleto?.ToUpperInvariant().Contains(termUpper) ?? false) ||
            (e.Email?.ToUpperInvariant().Contains(termUpper) ?? false) ||
            (e.Rol?.ToUpperInvariant().Contains(termUpper) ?? false) ||
            (e.Estado?.ToUpperInvariant().Contains(termUpper) ?? false)
        ).ToList();
    }

    /// <summary>
    /// Mapea un documento de Firestore a un objeto Empleado.
    /// </summary>
    /// <param name="documento">Documento de Firestore.</param>
    /// <returns>Objeto Empleado mapeado.</returns>
    private static Empleado MapearDocumentoAEmpleado(DocumentSnapshot documento)
    {
        return new Empleado
        {
            Id = documento.Id,
            NombreCompleto = documento.GetValue<string>("Nombre"),
            Email = documento.GetValue<string>("Email"),
            Rol = documento.ContainsField("Rol") ? documento.GetValue<string>("Rol") : "Empleado",
            Estado = documento.GetValue<string>("Estado")
        };
    }

    /// <summary>
    /// Valida los parámetros de paginación.
    /// </summary>
    /// <param name="pageNumber">Número de página.</param>
    /// <param name="pageSize">Tamaño de página.</param>
    private static void ValidarParametrosPaginacion(int pageNumber, int pageSize)
    {
        if (pageNumber <= 0)
            throw new ArgumentException("El número de página debe ser mayor a 0", nameof(pageNumber));

        if (pageSize <= 0)
            throw new ArgumentException("El tamaño de página debe ser mayor a 0", nameof(pageSize));
    }
    #endregion
}
