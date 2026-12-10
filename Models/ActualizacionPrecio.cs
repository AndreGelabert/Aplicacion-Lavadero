using Firebase.Converters;
using Google.Cloud.Firestore;

namespace Firebase.Models;

/// <summary>
/// Representa una actualización de precios programada (individual o masiva) en Firestore.
/// </summary>
[FirestoreData]
public class ActualizacionPrecio
{
    [FirestoreDocumentId]
    public string Id { get; set; } = string.Empty;

    [FirestoreProperty]
    public string TipoAjuste { get; set; } = string.Empty;

    [FirestoreProperty]
    public string CriterioAlcance { get; set; } = string.Empty;

    [FirestoreProperty]
    public string? ValorCriterio { get; set; }

    [FirestoreProperty]
    public string TipoValor { get; set; } = string.Empty;

    [FirestoreProperty(ConverterType = typeof(DecimalConverter))]
    public decimal FactorAjuste { get; set; }

    [FirestoreProperty]
    public DateTime FechaVigencia { get; set; }

    [FirestoreProperty]
    public string Estado { get; set; } = "Pendiente";

    [FirestoreProperty]
    public List<string> ServiciosAfectadosIds { get; set; } = new();

    [FirestoreProperty]
    public List<DetallePrecioServicio> ServiciosDetalle { get; set; } = new();

    [FirestoreProperty]
    public DateTime FechaCreacion { get; set; }

    [FirestoreProperty]
    public string CreadoPor { get; set; } = string.Empty;

    [FirestoreProperty]
    public string CreadoPorEmail { get; set; } = string.Empty;

    [FirestoreProperty]
    public DateTime? FechaAplicacion { get; set; }

    [FirestoreProperty]
    public DateTime? FechaCancelacion { get; set; }

    [FirestoreProperty]
    public string? CanceladoPor { get; set; }

    [FirestoreProperty]
    public int ServiciosAplicadosCount { get; set; }

    [FirestoreProperty]
    public int ServiciosOmitidosCount { get; set; }
}

/// <summary>
/// Detalle de precio anterior y proyectado para un servicio dentro de una actualización.
/// </summary>
[FirestoreData]
public class DetallePrecioServicio
{
    [FirestoreProperty]
    public string ServicioId { get; set; } = string.Empty;

    [FirestoreProperty]
    public string ServicioNombre { get; set; } = string.Empty;

    [FirestoreProperty]
    public string TipoServicio { get; set; } = string.Empty;

    [FirestoreProperty]
    public string TipoVehiculo { get; set; } = string.Empty;

    [FirestoreProperty(ConverterType = typeof(DecimalConverter))]
    public decimal PrecioAnterior { get; set; }

    [FirestoreProperty(ConverterType = typeof(DecimalConverter))]
    public decimal PrecioNuevo { get; set; }
}

public sealed class ActualizacionMasivaRequest
{
    public string CriterioAlcance { get; set; } = "Todos";
    public string? ValorCriterio { get; set; }
    public string TipoValor { get; set; } = "Porcentaje";
    public decimal FactorAjuste { get; set; }
    public bool Programar { get; set; }
    public string? FechaVigencia { get; set; }
    public string? HoraVigencia { get; set; }
}

public sealed record ResultadoPrevisualizacionMasiva(
    bool EsExitoso,
    string? Error,
    IReadOnlyList<DetallePrecioServicio> Detalles);

public sealed record ResultadoActualizacionMasiva(
    bool EsExitoso,
    string Mensaje,
    bool FueProgramada,
    string? ActualizacionId,
    int CantidadServicios);

public sealed record ResultadoAplicacionProgramada(
    int ProgramacionesAplicadas,
    int ServiciosActualizados,
    int ServiciosOmitidos);
