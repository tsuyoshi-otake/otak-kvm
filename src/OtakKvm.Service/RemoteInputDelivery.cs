using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Hotkeys;
using OtakKvm.Input.Injection;
using OtakKvm.Input.State;

namespace OtakKvm.Service;

/// <summary>
/// Turns remote events the router delivers to this machine
/// (<c>PacketRouter.DeliverLocal</c>) into local input. Injected input
/// carries <c>LLMHF_INJECTED</c>, so the local hooks do not capture and
/// re-send it.
/// </summary>
/// <remarks>
/// <para>State is kept per sending session, so one peer's keys never mix
/// with another's:</para>
/// <list type="bullet">
/// <item>A peer's Ctrl+Alt+Del cannot be replayed as key strokes: Windows
/// does not treat injected keys as the secure attention sequence. Each
/// peer's modifier keys are tracked, and a Delete press while that same
/// peer holds Ctrl and Alt is handed to <see cref="SoftwareSas"/> instead
/// of being injected.</item>
/// <item>The keys and mouse buttons a peer pressed here are remembered, and
/// <see cref="ReleaseHeldFrom"/> releases them when that session goes away,
/// so a dropped connection never leaves a key or button stuck down (#9).
/// Sessions are told apart by instance: when a reconnect replaces a
/// session, releasing the old one leaves the new one's keys alone.</item>
/// </list>
/// <para>Thread-safe: peers deliver from their own read loops and a detach
/// arrives on another thread.</para>
/// </remarks>
public sealed class RemoteInputDelivery
{
    private const ushort VK_DELETE = 0x2E;

    private readonly MachineId _selfId;
    private readonly Func<InputEvent, bool> _inject;
    private readonly SoftwareSas _sas;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<IPeer, PeerInput> _peers = new(ReferenceEqualityComparer.Instance);

    public RemoteInputDelivery(
        MachineId selfId,
        Func<InputEvent, bool> inject,
        SoftwareSas sas,
        TimeProvider? clock = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(inject);
        ArgumentNullException.ThrowIfNull(sas);
        _selfId = selfId;
        _inject = inject;
        _sas = sas;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Inject <paramref name="evt"/>, received from <paramref name="source"/>,
    /// locally. A <see cref="MachineFocusEvent"/> (a controller handing input
    /// to this machine) becomes an absolute move to its entry point so the
    /// cursor appears where the user crossed over; Ctrl+Alt+Del becomes a
    /// <c>SendSAS</c> request when the policy permits it; keys and buttons
    /// are recorded until released; everything else is passed through — the
    /// injector ignores non-input types.
    /// </summary>
    public void Deliver(IPeer source, InputEvent evt)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(evt);

        switch (evt)
        {
            case MachineFocusEvent focus:
                _inject(new MouseMoveEvent
                {
                    Origin = focus.Origin,
                    Target = _selfId,
                    TimestampUnixNs = focus.TimestampUnixNs,
                    DeltaX = 0,
                    DeltaY = 0,
                    Absolute = true,
                    VirtualX = focus.EntryX,
                    VirtualY = focus.EntryY,
                });
                return;
            case KeyEvent key:
                lock (_gate)
                {
                    DeliverKey(PeerFor(source), key);
                }
                return;
            case MouseButtonEvent button:
                lock (_gate)
                {
                    PeerFor(source).Held.Route(button, _selfId);
                    _inject(button);
                }
                return;
            default:
                _inject(evt);
                return;
        }
    }

    /// <summary>
    /// Release every key and mouse button <paramref name="source"/> still
    /// holds on this machine and forget its state. Call when the session is
    /// gone (the bridge's <c>PeerDetached</c>). Logs
    /// <see cref="KvmLogEvents.HeldInputReleased"/> when anything was down.
    /// </summary>
    public void ReleaseHeldFrom(IPeer source)
    {
        ArgumentNullException.ThrowIfNull(source);

        int released;
        lock (_gate)
        {
            if (!_peers.Remove(source, out var peer))
            {
                return;
            }

            var releases = peer.Held.TakeReleases(_selfId, NowUnixNs());
            foreach (var release in releases)
            {
                _inject(release);
            }

            released = releases.Count;
        }

        if (released > 0)
        {
            _logger.LogInformation(
                KvmLogEvents.HeldInputReleased,
                "Released {Released} held keys or buttons on {Peer} ({Reason})",
                released,
                source.Id,
                "PeerLost");
        }
    }

    private PeerInput PeerFor(IPeer source)
    {
        if (!_peers.TryGetValue(source, out var peer))
        {
            peer = new PeerInput();
            _peers.Add(source, peer);
        }

        return peer;
    }

    private void DeliverKey(PeerInput peer, KeyEvent key)
    {
        var isDown = key.State == KeyState.Down;
        peer.Modifiers.Update(key.VirtualKey, isDown);

        if (key.VirtualKey == VK_DELETE)
        {
            if (!isDown && peer.SwallowDeleteUp)
            {
                // The release of a Delete that became SendSAS.
                peer.SwallowDeleteUp = false;
                return;
            }

            if (isDown && peer.Modifiers.Ctrl && peer.Modifiers.Alt && _sas.IsPermitted())
            {
                ReleaseInjectedModifiers(peer, key);
                peer.SwallowDeleteUp = true;
                _sas.Send();
                return;
            }
        }

        peer.Held.Route(key, _selfId);
        _inject(key);
    }

    /// <summary>
    /// Release the Ctrl and Alt already injected for this sequence before
    /// the secure desktop takes the input: their releases would otherwise
    /// be rejected there and leave the keys down when the user returns.
    /// The peer's own releases still arrive later and are injected as
    /// harmless no-ops.
    /// </summary>
    private void ReleaseInjectedModifiers(PeerInput peer, KeyEvent delete)
    {
        (ushort Vk, bool Held)[] modifiers =
        [
            (0xA2, peer.Modifiers.LeftCtrl),
            (0xA3, peer.Modifiers.RightCtrl),
            (0xA4, peer.Modifiers.LeftAlt),
            (0xA5, peer.Modifiers.RightAlt),
        ];
        foreach (var (vk, held) in modifiers)
        {
            if (held)
            {
                var release = delete with
                {
                    VirtualKey = vk,
                    ScanCode = 0,
                    Extended = vk is 0xA3 or 0xA5,
                    State = KeyState.Up,
                };
                peer.Held.Route(release, _selfId);
                _inject(release);
            }
        }
    }

    private long NowUnixNs() => _clock.GetUtcNow().ToUnixTimeMilliseconds() * 1_000_000L;

    /// <summary>What one session has pressed on this machine.</summary>
    private sealed class PeerInput
    {
        public ModifierState Modifiers { get; } = new();

        public HeldInputTracker Held { get; } = new();

        public bool SwallowDeleteUp { get; set; }
    }
}
