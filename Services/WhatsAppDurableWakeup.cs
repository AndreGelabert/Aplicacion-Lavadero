namespace Firebase.Services;

public sealed class WhatsAppDurableWakeup
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    internal void Notify()
    {
        if (_signal.CurrentCount == 0)
        {
            try { _signal.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    internal async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        await _signal.WaitAsync(timeout, cancellationToken);
}
