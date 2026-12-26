using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Input.State;

/// <summary>
/// Decides where a captured key, button or wheel event goes: to the local
/// OS, or to the machine that owns the input, addressed to it. Presses are
/// remembered (<see cref="HeldInputTracker"/>) so a release follows its
/// press, and an ownership switch releases what the previous owner still
/// holds — injected locally when that was this PC, sent to the peer
/// otherwise. Mouse moves are not routed here; the engine forwards them to
/// <see cref="CursorOwnership.ActiveMachine"/> directly.
/// </summary>
/// <remarks>
/// <para>Addressing: the owner's id when one peer owns the input, and
/// <see cref="MachineId.None"/> (broadcast) only in ALL PC mode, so a third
/// PC never sees input meant for another (#25).</para>
/// <para>The hook's <see cref="Hotkeys.ModifierState"/> is not reset on a
/// switch: it mirrors the physical keys, which are still held, and chained
/// hotkeys (Ctrl+Alt+F2 then F3 without letting go) depend on it. Injected
/// releases carry <c>LLKHF_INJECTED</c>, so the hook ignores them.</para>
/// <para>Thread-safe: <see cref="Route"/> runs on the hook thread while a
/// switch may fire on any thread (IPC, session loss).</para>
/// </remarks>
public sealed class CapturedInputGate : IDisposable
{
    private readonly CursorOwnership _ownership;
    private readonly Func<InputEvent, bool> _injectLocal;
    private readonly Action<InputEvent> _forward;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly HeldInputTracker _held = new();
    private readonly Action<MachineId, MachineId> _onSwitched;

    /// <param name="ownership">Who owns the input; its <see cref="CursorOwnership.Switched"/> drives the releases.</param>
    /// <param name="injectLocal">Injects a release on this PC (the hook skips injected input).</param>
    /// <param name="forward">Hands an addressed event to the transports (the captured-event channel).</param>
    /// <param name="clock">Timestamps for synthesized releases.</param>
    /// <param name="logger">Receives <see cref="KvmLogEvents.HeldInputReleased"/>.</param>
    public CapturedInputGate(
        CursorOwnership ownership,
        Func<InputEvent, bool> injectLocal,
        Action<InputEvent> forward,
        TimeProvider? clock = null,
        ILogger? logger = null)
    {
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        _injectLocal = injectLocal ?? throw new ArgumentNullException(nameof(injectLocal));
        _forward = forward ?? throw new ArgumentNullException(nameof(forward));
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _onSwitched = OnSwitched;
        _ownership.Switched += _onSwitched;
    }

    /// <summary>
    /// Route one captured event. Returns <see langword="false"/> when it
    /// belongs to this PC (let the OS have it) and <see langword="true"/>
    /// when it was forwarded (absorb it locally).
    /// </summary>
    public bool Route(InputEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var destination = _held.Route(evt, _ownership.ActiveMachine);
        if (destination == _ownership.Self)
        {
            return false;
        }

        _forward(evt with { Target = destination });
        return true;
    }

    /// <summary>
    /// Whether a mouse button routed to <paramref name="machine"/> is still
    /// held there (<see cref="HeldInputTracker.HoldsButton"/>).
    /// </summary>
    public bool HoldsButton(MachineId machine) => _held.HoldsButton(machine);

    /// <summary>
    /// Forget the mouse buttons recorded as held, releasing nothing: the mouse
    /// hook is being removed, so their releases will not be seen, and the
    /// buttons may still be down (<see cref="HeldInputTracker.ForgetButtons"/>).
    /// </summary>
    public void ForgetButtons() => _held.ForgetButtons();

    /// <summary>
    /// Release every key and button still recorded as held, on whichever
    /// machine saw the press, and forget them. Call when the hook can no
    /// longer see their releases: after an input-desktop or session change
    /// the key-ups made on the lock screen or a UAC prompt never reach it
    /// (#38). Logs <see cref="KvmLogEvents.HeldInputReleased"/> once per
    /// machine with <paramref name="reason"/>.
    /// </summary>
    public void ReleaseAll(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        var releases = _held.TakeAllReleases(NowUnixNs());
        foreach (var group in releases.GroupBy(r => r.Target))
        {
            Release([.. group], group.Key, reason);
        }
    }

    private void OnSwitched(MachineId from, MachineId to) =>
        Release(_held.TakeReleases(from, NowUnixNs()), from, "Switch");

    private void Release(IReadOnlyList<InputEvent> releases, MachineId heldOn, string reason)
    {
        if (releases.Count == 0)
        {
            return;
        }

        foreach (var release in releases)
        {
            if (release.Target == _ownership.Self)
            {
                _injectLocal(release);
            }
            else
            {
                _forward(release);
            }
        }

        _logger.LogInformation(
            KvmLogEvents.HeldInputReleased,
            "Released {Released} held keys or buttons on {Peer} ({Reason})",
            releases.Count,
            heldOn,
            reason);
    }

    private long NowUnixNs() => _clock.GetUtcNow().ToUnixTimeMilliseconds() * 1_000_000L;

    public void Dispose() => _ownership.Switched -= _onSwitched;
}
