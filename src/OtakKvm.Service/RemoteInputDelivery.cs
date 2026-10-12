using OtakKvm.Core;
using OtakKvm.Input.Hotkeys;
using OtakKvm.Input.Injection;

namespace OtakKvm.Service;

/// <summary>
/// Turns remote events the router delivers to this machine
/// (<c>PacketRouter.DeliverLocal</c>) into local input. Injected input
/// carries <c>LLMHF_INJECTED</c>, so the local hooks do not capture and
/// re-send it.
/// </summary>
/// <remarks>
/// A peer's Ctrl+Alt+Del cannot be replayed as key strokes: Windows does
/// not treat injected keys as the secure attention sequence. The modifier
/// keys peers hold are tracked, and a Delete press while Ctrl and Alt are
/// held is handed to <see cref="SoftwareSas"/> instead of being injected.
/// Thread-safe: peers deliver from their own read loops.
/// </remarks>
public sealed class RemoteInputDelivery
{
    private const ushort VK_DELETE = 0x2E;

    private readonly MachineId _selfId;
    private readonly Func<InputEvent, bool> _inject;
    private readonly SoftwareSas _sas;
    private readonly object _gate = new();
    private readonly ModifierState _peerModifiers = new();
    private bool _swallowDeleteUp;

    public RemoteInputDelivery(MachineId selfId, Func<InputEvent, bool> inject, SoftwareSas sas)
    {
        ArgumentNullException.ThrowIfNull(inject);
        ArgumentNullException.ThrowIfNull(sas);
        _selfId = selfId;
        _inject = inject;
        _sas = sas;
    }

    /// <summary>
    /// Inject <paramref name="evt"/> locally. A
    /// <see cref="MachineFocusEvent"/> (a controller handing input to this
    /// machine) becomes an absolute move to its entry point so the cursor
    /// appears where the user crossed over; Ctrl+Alt+Del becomes a
    /// <c>SendSAS</c> request when the policy permits it; everything else
    /// is passed through — the injector ignores non-input types.
    /// </summary>
    public void Deliver(InputEvent evt)
    {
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
                DeliverKey(key);
                return;
            default:
                _inject(evt);
                return;
        }
    }

    private void DeliverKey(KeyEvent key)
    {
        lock (_gate)
        {
            var isDown = key.State == KeyState.Down;
            _peerModifiers.Update(key.VirtualKey, isDown);

            if (key.VirtualKey == VK_DELETE)
            {
                if (!isDown && _swallowDeleteUp)
                {
                    // The release of a Delete that became SendSAS.
                    _swallowDeleteUp = false;
                    return;
                }

                if (isDown && _peerModifiers.Ctrl && _peerModifiers.Alt && _sas.IsPermitted())
                {
                    ReleaseInjectedModifiers(key);
                    _swallowDeleteUp = true;
                    _sas.Send();
                    return;
                }
            }

            _inject(key);
        }
    }

    /// <summary>
    /// Release the Ctrl and Alt already injected for this sequence before
    /// the secure desktop takes the input: their releases would otherwise
    /// be rejected there and leave the keys down when the user returns.
    /// The peer's own releases still arrive later and are injected as
    /// harmless no-ops.
    /// </summary>
    private void ReleaseInjectedModifiers(KeyEvent delete)
    {
        (ushort Vk, bool Held)[] modifiers =
        [
            (0xA2, _peerModifiers.LeftCtrl),
            (0xA3, _peerModifiers.RightCtrl),
            (0xA4, _peerModifiers.LeftAlt),
            (0xA5, _peerModifiers.RightAlt),
        ];
        foreach (var (vk, held) in modifiers)
        {
            if (held)
            {
                _inject(delete with
                {
                    VirtualKey = vk,
                    ScanCode = 0,
                    Extended = vk is 0xA3 or 0xA5,
                    State = KeyState.Up,
                });
            }
        }
    }
}
