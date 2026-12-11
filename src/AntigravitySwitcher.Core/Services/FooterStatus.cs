using AntigravitySwitcher.Core.Models;

namespace AntigravitySwitcher.Core.Services;

/// <summary>
/// The footer line and who wrote it last (AGS-8 R1). Every write gets the next number of a monotonic sequence.
/// <list type="bullet">
/// <item>A refresh click notes the sequence at its start and writes its own line only if nothing was written since
/// (<see cref="SetIfUnchangedSince"/>): a line another action wrote during the click wins.</item>
/// <item>A dashboard pass captures the line at its start. When a newer line was written while it ran
/// (<see cref="IsStale"/>), the pass does not post its state: the writer of the newer line has asked for a pass of its
/// own, which posts the newer line. So no pass ever re-posts an older line (no flicker back). The pass is not patched
/// with the newer line instead, because privacy mode masks the line inside the state builder.</item>
/// </list>
/// </summary>
public sealed class FooterStatus
{
    /// <summary>A line and the sequence number of the write that set it.</summary>
    public readonly record struct Snapshot(StatusMessage? Message, long Seq);

    private readonly object _gate = new();
    private StatusMessage? _current;
    private long _seq;

    /// <summary>The current line and its sequence number.</summary>
    public Snapshot Read() { lock (_gate) return new Snapshot(_current, _seq); }

    /// <summary>Every footer write goes through here.</summary>
    public void Set(StatusMessage? message)
    {
        lock (_gate) { _current = message; _seq++; }
    }

    /// <summary>Writes <paramref name="message"/> only when nothing was written after <paramref name="seq"/>; true when written.</summary>
    public bool SetIfUnchangedSince(long seq, StatusMessage? message)
    {
        lock (_gate)
        {
            if (_seq != seq) return false;
            _current = message;
            _seq++;
            return true;
        }
    }

    /// <summary>True when a line was written after <paramref name="captured"/> was read: a state built from it is out of date.</summary>
    public bool IsStale(Snapshot captured)
    {
        lock (_gate) return _seq != captured.Seq;
    }
}
