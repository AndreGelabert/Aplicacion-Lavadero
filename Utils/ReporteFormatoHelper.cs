using System.Globalization;
using Firebase.Models;

namespace Firebase.Utils;

/// <summary>
/// Helpers de formato y humanización para vistas, gráficos y exportaciones de estadísticas e informes.
/// </summary>
public static class ReporteFormatoHelper
{
    public static readonly CultureInfo CulturaAr = CultureInfo.GetCultureInfo("es-AR");

    public static string FormatearFechaArgentina(DateTime fecha)
    {
        var efectiva = fecha.Kind == DateTimeKind.Utc
            ? TimeZoneHelper.ConvertirUtcAZonaApp(fecha)
            : fecha;
        return efectiva.ToString("dd/MM/yyyy", CulturaAr);
    }

    public static string FormatearFechaHoraArgentina(DateTime fecha)
    {
        if (fecha == default)
            return "Fecha desconocida";
        return TimeZoneHelper.ConvertirUtcAZonaApp(fecha).ToString("dd/MM/yyyy HH:mm", CulturaAr);
    }

    public static string FormatearMoneda(decimal monto) => monto.ToString("C", CulturaAr);

    public static decimal CalcularPorcentaje(decimal valor, decimal total)
        => total <= 0 ? 0m : Math.Round(valor / total * 100m, 1, MidpointRounding.AwayFromZero);

    public static string FormatearPorcentaje(decimal valor, decimal total)
        => total <= 0 ? "0,0%" : $"{CalcularPorcentaje(valor, total).ToString("0.0", CulturaAr)}%";

    public static string FormatearVehiculo(Vehiculo? vehiculo, string? patenteFallback = null, string? tipoFallback = null)
    {
        var partes = new List<string>(3);
        if (vehiculo != null)
        {
            if (!string.IsNullOrWhiteSpace(vehiculo.Marca)) partes.Add(vehiculo.Marca.Trim());
            if (!string.IsNullOrWhiteSpace(vehiculo.Modelo)) partes.Add(vehiculo.Modelo.Trim());
            if (!string.IsNullOrWhiteSpace(vehiculo.Color)) partes.Add(vehiculo.Color.Trim());
        }

        var descripcion = string.Join(" ", partes);
        var patente = !string.IsNullOrWhiteSpace(vehiculo?.Patente)
            ? vehiculo!.Patente.Trim()
            : patenteFallback?.Trim();

        if (!string.IsNullOrWhiteSpace(descripcion) && !string.IsNullOrWhiteSpace(patente))
            return $"{descripcion} - {patente}";
        if (!string.IsNullOrWhiteSpace(descripcion))
            return descripcion;
        if (!string.IsNullOrWhiteSpace(patente))
            return !string.IsNullOrWhiteSpace(tipoFallback)
                ? $"{tipoFallback.Trim()} - {patente}"
                : patente;
        if (!string.IsNullOrWhiteSpace(tipoFallback))
            return tipoFallback.Trim();

        return "Vehículo sin identificar";
    }

    public static string FormatearEstadoLavado(string? estado) => estado switch
    {
        "EnProceso" => "En Proceso",
        "Realizado" => "Realizado",
        "RealizadoParcialmente" => "Realizado Parcialmente",
        "Cancelado" => "Cancelado",
        "Pendiente" => "Pendiente",
        _ => "Desconocido"
    };

    public static string ClaseBadgeEstadoLavado(string? estado) => estado switch
    {
        "EnProceso" => "bg-blue-100 text-blue-800 dark:bg-blue-900/60 dark:text-blue-200",
        "Realizado" => "bg-green-100 text-green-800 dark:bg-green-900/60 dark:text-green-200",
        "RealizadoParcialmente" => "bg-yellow-100 text-yellow-800 dark:bg-yellow-900/60 dark:text-yellow-200",
        "Cancelado" => "bg-red-100 text-red-800 dark:bg-red-900/60 dark:text-red-200",
        "Pendiente" => "bg-gray-100 text-gray-800 dark:bg-gray-700 dark:text-gray-200",
        _ => "bg-gray-100 text-gray-700 dark:bg-gray-700 dark:text-gray-300"
    };

    public static string FormatearEstadoTurno(string? estado) => estado switch
    {
        "EnProceso" => "En Proceso",
        "Pendiente" => "Pendiente",
        "Completado" => "Completado",
        "Cancelado" => "Cancelado",
        "Ausente" => "Ausente",
        _ => "Desconocido"
    };

    public static string ClaseBadgeEstadoTurno(string? estado) => estado switch
    {
        "Pendiente" => "bg-yellow-100 text-yellow-800 dark:bg-yellow-900/60 dark:text-yellow-200",
        "EnProceso" => "bg-blue-100 text-blue-800 dark:bg-blue-900/60 dark:text-blue-200",
        "Completado" => "bg-green-100 text-green-800 dark:bg-green-900/60 dark:text-green-200",
        "Cancelado" or "Ausente" => "bg-red-100 text-red-800 dark:bg-red-900/60 dark:text-red-200",
        _ => "bg-gray-100 text-gray-700 dark:bg-gray-700 dark:text-gray-300"
    };

    public static string TituloInforme(string? tipo) => tipo switch
    {
        "demanda" => "Demanda de servicios",
        "agenda" => "Agenda y asistencia",
        "pagos" => "Pagos registrados",
        "lavados" => "Lavados finalizados",
        "visitas" => "Frecuencia de visitas",
        "consumo" => "Consumo por orden y servicio",
        "inventario" => "Balance de inventario",
        "desvios" => "Desvíos confirmados y justificaciones de consumo",
        _ => "Informe analítico"
    };
}
