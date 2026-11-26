namespace AutoWeaver.Services;

public static class VpnWorkflowRecovery
{
    // Only the owner of a verified VPN interruption may return true. Ordinary errors propagate.
    public static async Task RunAsync(Func<CancellationToken, Task<bool>> attempt,
        Func<CancellationToken, Task> reset, CancellationToken stop, TimeSpan? delay = null)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            if (!await attempt(stop)) return;
            stop.ThrowIfCancellationRequested();
            await reset(stop);
            await Task.Delay(delay ?? TimeSpan.FromSeconds(5), stop);
        }
    }
}
