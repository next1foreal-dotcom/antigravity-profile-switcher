using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

/// <summary>
/// The title-bar refresh button (AGS-8): one click at a time, and at most <see cref="Cap"/> from the click to its outcome.
/// A click while one runs starts nothing (<see cref="RunAsync"/> returns null without calling the work). When the cap fires
/// first, the outcome is <see cref="RefreshQuotaResult.TimedOut"/> and the button is free again; the work keeps running and
/// its result is dropped.
/// </summary>
public sealed class RefreshClick
{
    /// <summary>Longest time the button stays busy after a click.</summary>
    public static readonly TimeSpan Cap = TimeSpan.FromSeconds(35);

    private readonly Func<TimeSpan, Task> _delay;
    private int _busy;

    public RefreshClick(Func<TimeSpan, Task>? delay = null) => _delay = delay ?? (d => Task.Delay(d));

    /// <summary>True from the click until its outcome (or the cap).</summary>
    public bool Busy => Volatile.Read(ref _busy) == 1;

    /// <summary>Runs one click, or returns null at once (work not called) while another click is busy.</summary>
    public async Task<RefreshQuotaOutcome?> RunAsync(Func<Task<RefreshQuotaOutcome>> work)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return null;
        try
        {
            var cap = _delay(Cap);   // counted from the click, before any of the work runs
            Task<RefreshQuotaOutcome> running;
            try { running = work(); }
            catch (Exception ex) { running = Task.FromException<RefreshQuotaOutcome>(ex); }
            if (await Task.WhenAny(running, cap).ConfigureAwait(true) != running)
            {
                // dropped, but observed, so a late failure is not an unobserved task exception
                _ = running.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return new RefreshQuotaOutcome(RefreshQuotaResult.TimedOut);
            }
            return await running.ConfigureAwait(true);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }
}
