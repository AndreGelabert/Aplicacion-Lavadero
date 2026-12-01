namespace Firebase.Models;

public sealed class InformeVista
{
    public const string LimitacionDesvios = "Estas justificaciones no identifican necesariamente desvíos; los consumos históricos sin comparación registrada tienen desvío desconocido.";
    public const string SinMovimientosInventario = "No se registraron movimientos en el período.";
    public const string LimitacionInventario = "Los saldos se calculan a partir de movimientos registrados coherentes; la historia faltante o no registrada no puede verificarse. Saldos sin datos suficientes o con inconsistencias se indican como desconocidos.";
    public string Tipo { get; set; } = "consumo";
    public DateTime Desde { get; set; }
    public DateTime Hasta { get; set; }
    public string? ExportacionToken { get; set; }
    public ConsumoInforme[] Consumos { get; set; } = Array.Empty<ConsumoInforme>();
    public bool HayMovimientosInventario { get; set; }
    public BalanceInforme[] Balances { get; set; } = Array.Empty<BalanceInforme>();
    public DesvioInforme[] Desvios { get; set; } = Array.Empty<DesvioInforme>();
    public JustificacionInforme[] Justificaciones { get; set; } = Array.Empty<JustificacionInforme>();
}

public sealed record ConsumoInforme(string Orden, string Servicio, string Insumo, string Unidad, decimal Cantidad);
public sealed record BalanceInforme(string Insumo, string Unidad, decimal? Inicial, decimal Entradas, decimal Salidas, decimal? Final);
public sealed record DesvioInforme(DateTime Fecha, string Referencia, string Insumo, string Unidad, decimal Esperado, decimal Real, string Justificacion);
public sealed record JustificacionInforme(DateTime Fecha, string Referencia, string Insumo, string Unidad, decimal Cantidad, string Justificacion);
