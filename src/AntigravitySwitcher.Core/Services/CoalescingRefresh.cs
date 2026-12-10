namespace AntigravitySwitcher.Core.Services;

/// <summary>
/// Runs the dashboard refresh one pass at a time. A request that arrives while a pass is in flight is
/// coalesced into a single follow-up pass, and a pass can ask for one more itself (it saw its settings change
/// while it ran). At most <see cref="MaxPasses"/> passes per call, so poll ticks cannot keep the loop alive;
/// anything later is picked up by the next poll. Single-threaded use (WPF dispatcher).
/// </summary>
public sealed class CoalescingRefresh
{
    public const int MaxPasses = 2;

    private bool _running;
    private bool _again;

    /// <param name="pass">One refresh. Returns true when the settings it captured at its start are already stale.</param>
    public async Task RunAsync(Func<Task<bool>> pass)
    {
        if (_running)
        {
            _again = true;
            return;
        }

        _running = true;
        try
        {
            int passes = 0;
            do
            {
                _again = false;
                if (await pass())
                    _again = true;
                passes++;
            } while (_again && passes < MaxPasses);
        }
        finally
        {
            _running = false;
            _again = false;
        }
    }
}
