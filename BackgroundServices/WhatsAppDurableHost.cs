using Firebase.Services;

namespace Firebase.BackgroundServices;

internal sealed class WhatsAppDurableHost : BackgroundService
{
    private const int MaxConsecutiveBusyCycles = 10;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WhatsAppDurableHost> _logger;
    private readonly TimeSpan _pollInterval;
    private readonly WhatsAppDurableWakeup? _wakeup;

    public WhatsAppDurableHost(IServiceScopeFactory scopeFactory, ILogger<WhatsAppDurableHost> logger, WhatsAppDurableWakeup? wakeup = null)
        : this(scopeFactory, logger, TimeSpan.FromSeconds(2), wakeup)
    {
    }

    internal WhatsAppDurableHost(IServiceScopeFactory scopeFactory, ILogger<WhatsAppDurableHost> logger, TimeSpan pollInterval, WhatsAppDurableWakeup? wakeup = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pollInterval = pollInterval > TimeSpan.Zero ? pollInterval : TimeSpan.FromSeconds(2);
        _wakeup = wakeup;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var busyCycles = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var workDone = 0;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var worker = scope.ServiceProvider.GetRequiredService<WhatsAppDurableWorker>();
                workDone = await worker.RunCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError("WhatsApp durable host cycle failed: {ExceptionType}", ex.GetType().Name);
            }

            if (workDone > 0 && busyCycles < MaxConsecutiveBusyCycles)
            {
                busyCycles++;
                continue;
            }

            busyCycles = 0;
            try
            {
                if (_wakeup != null) await _wakeup.WaitAsync(_pollInterval, stoppingToken);
                else await Task.Delay(_pollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
