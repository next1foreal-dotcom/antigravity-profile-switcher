namespace AntigravitySwitcher.Core.Models;

/// <summary>
/// What the official agy reads caused by one refresh click came to (AGS-8). The footer says this after the click.
/// <list type="bullet">
/// <item><see cref="Read"/>: at least one account's official quota was read.</item>
/// <item><see cref="Floor"/>: nothing was due because of the floors; <see cref="RefreshQuotaOutcome.MinutesSinceRead"/> is the
/// age of the most recent read.</item>
/// <item><see cref="Off"/>: the "Read quota with official agy" switch is off.</item>
/// <item><see cref="Failed"/>: a read ran and did not succeed (error, timeout, unreadable output, agy gone).</item>
/// <item><see cref="NothingConnected"/>: no account is connected, so there was nothing to read.</item>
/// <item><see cref="TimedOut"/>: the 35 s cap fired before the reads finished.</item>
/// </list>
/// </summary>
public enum RefreshQuotaResult { Read, Floor, Off, Failed, NothingConnected, TimedOut }

/// <summary>The outcome of one refresh click's official reads; <paramref name="MinutesSinceRead"/> is used by <see cref="RefreshQuotaResult.Floor"/> only.</summary>
public readonly record struct RefreshQuotaOutcome(RefreshQuotaResult Result, int MinutesSinceRead = 0);

/// <summary>
/// Handed back by <c>OfficialQuotaReader.Request</c>. For a refresh click, <see cref="Outcome"/> completes once the tick that
/// served the click has finished every agy read it started (or found nothing due). For other triggers it is already complete.
/// </summary>
public sealed class QuotaRequestTicket
{
    /// <summary>A request that reports nothing (window shown, poll).</summary>
    public static readonly QuotaRequestTicket None = new(Task.FromResult(new RefreshQuotaOutcome(RefreshQuotaResult.NothingConnected)));

    public QuotaRequestTicket(Task<RefreshQuotaOutcome> outcome) => Outcome = outcome;

    public Task<RefreshQuotaOutcome> Outcome { get; }
}
