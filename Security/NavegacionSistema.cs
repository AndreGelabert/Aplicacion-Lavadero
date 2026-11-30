using System.Security.Claims;

namespace Firebase.Security
{
    /// <summary>
    /// Entrada del menú lateral asociada al permiso de consulta de un módulo.
    /// </summary>
    public sealed record ModuloNavegacion(string Controlador, string Etiqueta, string Permiso)
    {
        /// <summary>
        /// Ruta del módulo.
        /// </summary>
        public string Ruta => RutaEspecifica ?? "/" + Controlador;
        public string? RutaEspecifica { get; init; }

        /// <summary>
        /// Permiso alternativo que habilita el acceso inicial sin permiso de consulta.
        /// </summary>
        public string? PermisoCrear { get; init; }

        public IReadOnlyList<string> PermisosVistaAlternativos { get; init; } = Array.Empty<string>();

        public bool EsVisible(ISet<string> permisos) =>
            permisos.Contains(Permiso) || (PermisoCrear != null && permisos.Contains(PermisoCrear)) ||
            PermisosVistaAlternativos.Any(permisos.Contains);
    }

    /// <summary>
    /// Catálogo de navegación del sistema, ordenado como el menú lateral.
    /// </summary>
    public static class NavegacionSistema
    {
        /// <summary>
        /// Ruta de la página de acceso denegado.
        /// </summary>
        public const string RutaAccesoDenegado = "/Home/AccessDenied";

        /// <summary>
        /// Mensaje mostrado cuando el rol no permite abrir ningún módulo.
        /// </summary>
        public const string MensajeSinAcceso =
            "Su rol no tiene acceso a ningún módulo del sistema. Contacte al administrador.";

        /// <summary>
        /// Módulos navegables en el orden en que se muestran en el menú lateral.
        /// </summary>
        public static IReadOnlyList<ModuloNavegacion> Modulos { get; } = new[]
        {
            new ModuloNavegacion("Lavados", "Lavados", RolCatalogo.Clave("Lavados", RolCatalogo.Consultar)) { PermisoCrear = RolCatalogo.Clave("Lavados", RolCatalogo.Crear) },
            new ModuloNavegacion("Turnos", "Turnos", RolCatalogo.Clave("Turnos", RolCatalogo.Consultar)) { PermisoCrear = RolCatalogo.Clave("Turnos", RolCatalogo.Crear) },
            new ModuloNavegacion("Cliente", "Clientes", RolCatalogo.Clave("Clientes", RolCatalogo.Consultar))
            {
                PermisoCrear = RolCatalogo.Clave("Clientes", RolCatalogo.Crear)
            },
            new ModuloNavegacion("Vehiculo", "Vehículos", RolCatalogo.Clave("Vehiculos", RolCatalogo.Consultar))
            {
                PermisosVistaAlternativos = new[]
                {
                    RolCatalogo.Clave("Vehiculos", RolCatalogo.Modificar),
                    RolCatalogo.Clave("Vehiculos", RolCatalogo.Eliminar)
                }
            },
            new ModuloNavegacion("Servicio", "Servicios", RolCatalogo.Clave("Servicios", RolCatalogo.Consultar)) { PermisoCrear = RolCatalogo.Clave("Servicios", RolCatalogo.Crear) },
            new ModuloNavegacion("PaqueteServicio", "Paquetes", RolCatalogo.Clave("Paquetes", RolCatalogo.Consultar)) { PermisoCrear = RolCatalogo.Clave("Paquetes", RolCatalogo.Crear) },
            new ModuloNavegacion("Personal", "Personal", RolCatalogo.Clave("Personal", RolCatalogo.Consultar)),
            new ModuloNavegacion("Auditoria", "Auditoría", RolCatalogo.Clave("Auditoria", RolCatalogo.Consultar)),
            new ModuloNavegacion("Configuracion", "Configuración", RolCatalogo.Clave("Configuracion", RolCatalogo.Consultar)),
            new ModuloNavegacion("Rol", "Roles y Permisos", RolCatalogo.Clave("Roles", RolCatalogo.Consultar)) { PermisoCrear = RolCatalogo.Clave("Roles", RolCatalogo.Crear) }
            ,new ModuloNavegacion("Insumos", "Insumos y Stock", RolCatalogo.Clave("Insumos", RolCatalogo.Consultar))
        };

        /// <summary>
        /// Obtiene los permisos del usuario autenticado.
        /// </summary>
        public static IReadOnlyList<string> PermisosDe(ClaimsPrincipal? user) => PermisoClaim.Obtener(user);

        private static readonly IReadOnlyList<(string Controlador, string Etiqueta, string Ruta)> PaginasPersonal =
            Array.AsReadOnly(new[]
            {
                ("Reportes", "Estadísticas y reportes", "/Reportes"),
                ("PagosReportes", "Historial de pagos", "/PagosReportes")
            });

        public static IReadOnlyList<(string Controlador, string Etiqueta, string Ruta)> PaginasAutenticadas(ClaimsPrincipal? user) =>
            user?.Identity?.IsAuthenticated == true
                ? PaginasPersonal.Where(p => PermisoClaim.Tiene(user, RolCatalogo.Clave(p.Controlador, RolCatalogo.Consultar))).ToList()
                : Array.Empty<(string, string, string)>();

        /// <summary>
        /// Devuelve el primer módulo, en orden de menú, que el usuario puede abrir.
        /// </summary>
        public static ModuloNavegacion? PrimerModuloAccesible(IEnumerable<string>? permisos)
        {
            var disponibles = new HashSet<string>(
                permisos ?? Array.Empty<string>(),
                StringComparer.Ordinal);

            return ModulosVisibles(disponibles).FirstOrDefault();
        }

        /// <summary>
        /// Devuelve los módulos visibles para el conjunto de permisos indicado.
        /// </summary>
        public static IReadOnlyList<ModuloNavegacion> ModulosVisibles(IEnumerable<string>? permisos)
        {
            var disponibles = new HashSet<string>(
                permisos ?? Array.Empty<string>(),
                StringComparer.Ordinal);

            return Modulos.Where(modulo => modulo.EsVisible(disponibles))
                .Select(modulo => modulo.Controlador == "Turnos" && !disponibles.Contains(modulo.Permiso)
                    ? modulo with { RutaEspecifica = "/Turnos/Crear" } : modulo).ToList();
        }

        /// <summary>
        /// Devuelve la ruta del primer módulo accesible o la página de acceso denegado.
        /// </summary>
        public static string RutaLanding(IEnumerable<string>? permisos) =>
            PrimerModuloAccesible(permisos)?.Ruta ?? RutaAccesoDenegado;

        /// <summary>
        /// Devuelve la ruta inicial del usuario autenticado según sus claims de permiso.
        /// </summary>
        public static string RutaLanding(ClaimsPrincipal? user) =>
            PrimerModuloAccesible(PermisosDe(user))?.Ruta ??
            PaginasAutenticadas(user).FirstOrDefault().Ruta ?? RutaAccesoDenegado;
    }
}
