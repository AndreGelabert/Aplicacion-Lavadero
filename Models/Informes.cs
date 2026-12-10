using Firebase.Services;

namespace Firebase.Models;

public sealed class InformeVista
{
    public const string LimitacionDesvios = "Estas justificaciones no identifican necesariamente desvíos; los consumos históricos sin comparación registrada tienen desvío desconocido.";
    public const string SinMovimientosInventario = "No se registraron movimientos en el período.";
    public const string LimitacionInventario = "Los saldos se calculan a partir de movimientos registrados coherentes; la historia faltante o no registrada no puede verificarse. Saldos sin datos suficientes o con inconsistencias se indican como desconocidos.";
    public const string LimitacionFinalizados = "Fuente: lavados, fecha real de finalización UTC; período por días de Argentina. Incluye realizados y realizados parcialmente; excluye cancelados y no finalizados. Cobertura histórica desconocida; no se infieren visitas anteriores ni clientes perdidos.";
    public const string LimitacionPagos = "Fuente: pagos individuales registrados en lavados, por fecha UTC; período por días de Argentina. Incluye importes negativos y posibles duplicados o anulaciones no identificadas; no son rentabilidad. Cobertura histórica desconocida.";
    public DemandaPanel Demanda { get; set; } = new([], [], 0, 0, 0, 0, 0);
    public string AvisoDemanda => $"Fuente: servicios de lavados finalizados completos o parciales por fecha real UTC; período por días de Argentina. Paquetes por ID distinto por lavado, incluso con servicios cancelados: su presencia no prueba compra ni composición completa. Servicios realizados o parcialmente realizados por ocurrencia; no sumar ambos rankings. Cobertura histórica desconocida; no se reconstruyen recetas actuales. Finalizados sin fecha UTC válida (todos los registros): {Demanda.FinalizadosSinFecha}; lavados sin servicios: {Demanda.LavadosSinServicios}; servicios realizados sin ID: {Demanda.ServiciosSinId}; estados no clasificables: {Demanda.EstadosDesconocidos}; paquetes sin ID con nombre: {Demanda.PaquetesAmbiguos}. La ausencia de ID de paquete no demuestra que fuera individual.";
    public TurnoInforme[] Turnos { get; set; } = Array.Empty<TurnoInforme>();
    public int TurnosSinFecha { get; set; }
    public int TurnosEstadoDesconocido { get; set; }
    public string AvisoAgenda => $"Fuente: turnos, InicioUtc programado; período por días de Argentina. Estado actual registrado, no historial; no se infiere asistencia por ausencia de falta. Cobertura histórica desconocida. Turnos sin fecha UTC válida (sin período identificable): {TurnosSinFecha}. Estados desconocidos en el período: {TurnosEstadoDesconocido}.";
    public PagoInforme[] Pagos { get; set; } = Array.Empty<PagoInforme>();
    public int PagosSinFecha { get; set; }
    public string AvisoPagos => $"{LimitacionPagos} Pagos sin fecha UTC válida (sin período identificable): {PagosSinFecha}.";
    public LavadoFinalizadoInforme[] Lavados { get; set; } = Array.Empty<LavadoFinalizadoInforme>();
    public VisitaInforme[] Visitas { get; set; } = Array.Empty<VisitaInforme>();
    public int SinFecha { get; set; }
    public int SinCliente { get; set; }
    public string AvisoFinalizados => $"{LimitacionFinalizados} Finalizados sin fecha UTC válida (sin período identificable): {SinFecha}. Finalizados del período sin cliente identificable (excluidos de visitas): {SinCliente}.";
    public string Tipo { get; set; } = "consumo";
    public DateTime Desde { get; set; }
    public DateTime Hasta { get; set; }
    public string NombreLavadero { get; set; } = "LavaFácil";
    public string GeneradoPor { get; set; } = "";
    public DateTime GeneradoEnUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FechaMinimaDisponible { get; set; }
    public DateTime HoyArgentina { get; set; }
    public string? ExportacionToken { get; set; }
    public ConsumoInforme[] Consumos { get; set; } = Array.Empty<ConsumoInforme>();
    public bool HayMovimientosInventario { get; set; }
    public BalanceInforme[] Balances { get; set; } = Array.Empty<BalanceInforme>();
    public DesvioInforme[] Desvios { get; set; } = Array.Empty<DesvioInforme>();
    public JustificacionInforme[] Justificaciones { get; set; } = Array.Empty<JustificacionInforme>();
}

public sealed record TurnoInforme(string Id, DateTime Inicio, string Estado, string? ClienteNombre = null, string? VehiculoDescripcion = null);
public sealed record PagoInforme(string Orden, string Id, DateTime Fecha, string Medio, decimal Monto, string? ClienteNombre = null, string? VehiculoDescripcion = null);
public sealed record LavadoFinalizadoInforme(string Orden, string Estado, string ClienteId, DateTime Fecha, string? ClienteNombre = null, string? VehiculoDescripcion = null, decimal? Precio = null);
public sealed record VisitaInforme(string ClienteId, int Cantidad, string? ClienteNombre = null);

public sealed record ConsumoInforme(string Orden, string Servicio, string Insumo, string Unidad, decimal Cantidad, string? ClienteNombre = null, string? VehiculoDescripcion = null);
public sealed record BalanceInforme(string Insumo, string Unidad, decimal? Inicial, decimal Entradas, decimal Salidas, decimal? Final);
public sealed record DesvioInforme(DateTime Fecha, string Referencia, string Insumo, string Unidad, decimal Esperado, decimal Real, string Justificacion, string? OrdenDescripcion = null);
public sealed record JustificacionInforme(DateTime Fecha, string Referencia, string Insumo, string Unidad, decimal Cantidad, string Justificacion, string? OrdenDescripcion = null);
