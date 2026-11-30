namespace Firebase.Models;

public class FiltrosHistorialPagos
{
    public DateTime? Desde { get; set; }
    public DateTime? Hasta { get; set; }
    public string? MedioPago { get; set; }
    public decimal? MontoMinimo { get; set; }
    public decimal? MontoMaximo { get; set; }
    public string? Orden { get; set; }
    public int Pagina { get; set; } = 1;
}

public record PagoHistorial(string LavadoId, string? Cliente, string? Patente, DetallePago Pago);
public class HistorialPagos
{
    public FiltrosHistorialPagos Filtros { get; set; } = new();
    public PagoHistorial[] Pagos { get; set; } = Array.Empty<PagoHistorial>();
    public decimal Total { get; set; }
    public int CantidadTotal { get; set; }
}
