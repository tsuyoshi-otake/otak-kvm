using System.Globalization;
using System.Text;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Bridge;
using OtakKvm.Transport.Legacy.Protocol;
using OtakKvm.Transport.Legacy.Wire;

namespace OtakKvm.Transport.Legacy.Session;

/// <summary>
/// What one legacy session wrote and read in the first second after this PC
/// handed the cursor to that peer (#6). MWB has reset the connection within
/// a second of a switch; this is the evidence to set against the peer's MWB
/// log: packet types, wire sizes, destination kinds and timing only, never
/// coordinates, key codes or clipboard content.
/// </summary>
/// <remarks>
/// Thread-safe: the write, read and keep-alive pumps record into it. While
/// no trace runs, a record costs one volatile read. Every trace ends exactly
/// once, by <see cref="Expire"/> or <see cref="End"/>; after
/// <see cref="End"/> (the session ended) no new trace starts.
/// </remarks>
internal sealed class LegacySwitchTrace
{
    /// <summary>How long after the switch packets are recorded.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(1);

    /// <summary>Packets listed one by one, in order; later ones are only counted.</summary>
    public const int MaxListed = 16;

    /// <summary>The outcome of a trace whose window passed with the session still up.</summary>
    public const string WindowEnded = "WindowEnded";

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private readonly Lock _gate = new();
    private readonly List<string> _listed = [];
    private readonly SortedDictionary<string, int> _counts = new(StringComparer.Ordinal);
    private int _active;
    private bool _closed;
    private int _generation;
    private TimeSpan _startedAt;
    private int _switches;
    private int _sent;
    private int _received;
    private long _sentBytes;
    private long _receivedBytes;

    /// <summary>
    /// A switch to the peer went out at <paramref name="now"/>. Starts a trace
    /// and returns its generation for <see cref="Expire"/>. A switch while one
    /// runs is counted in it, and one after <see cref="End"/> is ignored; both
    /// return <see langword="null"/>.
    /// </summary>
    public int? Start(TimeSpan now)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return null;
            }

            if (_active == 1)
            {
                _switches++;
                return null;
            }

            _listed.Clear();
            _counts.Clear();
            _switches = 1;
            _sent = _received = 0;
            _sentBytes = _receivedBytes = 0;
            _startedAt = now;
            _generation++;
            Volatile.Write(ref _active, 1);
            return _generation;
        }
    }

    /// <summary>A packet was written to the peer.</summary>
    public void RecordSent(TimeSpan now, in LegacyDATA packet, MachineId peer)
    {
        if (Volatile.Read(ref _active) == 1)
        {
            Record(now, "Out", Label(packet), packet.WireSize, Destination(packet.Des, peer, "Peer"));
        }
    }

    /// <summary>A packet that passed the magic-number and checksum checks was read from the peer.</summary>
    public void RecordReceived(TimeSpan now, in LegacyDATA packet, MachineId self)
    {
        if (Volatile.Read(ref _active) == 1)
        {
            Record(now, "In", Label(packet), packet.WireSize, Destination(packet.Des, self, "Self"));
        }
    }

    /// <summary>A frame failed the magic-number or checksum check.</summary>
    public void RecordInvalid(TimeSpan now, FrameReadOutcome outcome)
    {
        if (Volatile.Read(ref _active) == 1)
        {
            Record(now, "In", outcome.ToString(), 0, null);
        }
    }

    /// <summary>
    /// The window of trace <paramref name="generation"/> passed: its summary,
    /// or <see langword="null"/> when that trace already ended.
    /// </summary>
    public LegacySwitchTraceSummary? Expire(int generation, TimeSpan now)
    {
        lock (_gate)
        {
            return _active == 1 && generation == _generation ? Finish(WindowEnded, now) : null;
        }
    }

    /// <summary>
    /// The session ended for <paramref name="reason"/>: the summary of the
    /// running trace, or <see langword="null"/> when none runs. No trace
    /// starts after this.
    /// </summary>
    public LegacySwitchTraceSummary? End(string reason, TimeSpan now)
    {
        lock (_gate)
        {
            _closed = true;
            return _active == 1 ? Finish(reason, now) : null;
        }
    }

    private void Record(TimeSpan now, string direction, string label, int size, string? destination)
    {
        lock (_gate)
        {
            // A packet stamped before the switch (its pump read the clock
            // first) or after the window is not part of the trace.
            var offset = now - _startedAt;
            if (_active == 0 || offset < TimeSpan.Zero || offset >= Window)
            {
                return;
            }

            if (direction == "Out")
            {
                _sent++;
                _sentBytes += size;
            }
            else
            {
                _received++;
                _receivedBytes += size;
            }

            var key = direction + " " + label;
            _counts[key] = _counts.GetValueOrDefault(key) + 1;
            if (_listed.Count < MaxListed)
            {
                var entry = new StringBuilder()
                    .Append(CultureInfo.InvariantCulture, $"+{(long)offset.TotalMilliseconds}ms {key}");
                if (size > 0)
                {
                    entry.Append(CultureInfo.InvariantCulture, $" {size}B");
                }

                if (destination is not null)
                {
                    entry.Append(' ').Append(destination);
                }

                _listed.Add(entry.ToString());
            }
        }
    }

    // Callers hold _gate.
    private LegacySwitchTraceSummary Finish(string outcome, TimeSpan now)
    {
        Volatile.Write(ref _active, 0);
        var omitted = _sent + _received - _listed.Count;
        var packets = _listed.Count == 0 ? "none" : string.Join(", ", _listed);
        if (omitted > 0)
        {
            packets += string.Create(CultureInfo.InvariantCulture, $", and {omitted} more");
        }

        var counts = _counts.Count == 0
            ? "none"
            : string.Join(", ", _counts.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Key}={c.Value}")));
        return new LegacySwitchTraceSummary(
            outcome,
            (long)(now - _startedAt).TotalMilliseconds,
            _switches,
            _sent,
            _sentBytes,
            _received,
            _receivedBytes,
            packets,
            counts);
    }

    /// <summary>The packet type; for a mouse packet also the kind of mouse message, never its coordinates.</summary>
    private static string Label(in LegacyDATA packet) => packet.Type switch
    {
        LegacyPackageType.Mouse => "Mouse:" + packet.Md.DwFlags switch
        {
            WM_MOUSEMOVE => "Move",
            WM_LBUTTONDOWN => "LeftDown",
            WM_LBUTTONUP => "LeftUp",
            WM_RBUTTONDOWN => "RightDown",
            WM_RBUTTONUP => "RightUp",
            WM_MBUTTONDOWN => "MiddleDown",
            WM_MBUTTONUP => "MiddleUp",
            WM_MOUSEWHEEL => "Wheel",
            WM_MOUSEHWHEEL => "HWheel",
            WM_XBUTTONDOWN => "XDown",
            WM_XBUTTONUP => "XUp",
            _ => "Other",
        },
        _ => packet.Type.ToString(),
    };

    /// <summary>Whom a packet is addressed to: <paramref name="expectedName"/> for <paramref name="expected"/>, or the reserved id it names.</summary>
    private static string Destination(uint des, MachineId expected, string expectedName) => des switch
    {
        _ when des == expected.Value => expectedName,
        (uint)LegacyIdReserved.All => "All",
        (uint)LegacyIdReserved.None => "None",
        _ => "Other",
    };
}

/// <summary>
/// One finished <see cref="LegacySwitchTrace"/>. <see cref="Outcome"/> is
/// <see cref="LegacySwitchTrace.WindowEnded"/> or the reason the session
/// ended (a <see cref="LegacyEndReason"/> value); <see cref="ElapsedMs"/> is
/// the time from the switch to that.
/// </summary>
internal sealed record LegacySwitchTraceSummary(
    string Outcome,
    long ElapsedMs,
    int Switches,
    int SentPackets,
    long SentBytes,
    int ReceivedPackets,
    long ReceivedBytes,
    string Packets,
    string Counts)
{
    public bool WindowEnded => Outcome == LegacySwitchTrace.WindowEnded;
}
