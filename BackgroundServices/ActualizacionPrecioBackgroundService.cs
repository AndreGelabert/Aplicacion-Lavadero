using Firebase.Services;

namespace Firebase.BackgroundServices;

/// <summary>
/// Worker en segundo plano que aplica actualizaciones de precios programadas cuya vigencia ya se cumplió (CU-112).
/// </summary>
public sealed class ActualizacionPrecioBackgroundService(
    IServiceProvider services,
    ILogger<ActualizacionPrecioBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan IntervaloEjecucion = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = services.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<ActualizacionPrecioService>();
                var resultado = await service.AplicarActualizacionesProgramadasAsync(DateTime.UtcNow, stoppingToken);

                if (resultado.ProgramacionesAplicadas > 0)
                {
                    logger.LogInformation(
                        "Actualizaciones programadas aplicadas: {Programaciones} ({Actualizados} servicios actualizados, {Omitidos} omitidos).",
                        resultado.ProgramacionesAplicadas,
                        resultado.ServiciosActualizados,
                        resultado.ServiciosOmitidos);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error al aplicar actualizaciones programadas de precios.");
            }

            try
            {
                await Task.Delay(IntervaloEjecucion, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
