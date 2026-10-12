using OtakKvm.Core;

namespace OtakKvm.Input.Injection;

/// <summary>
/// Synthesizes Ctrl+Alt+Del as a sequence of <see cref="KeyEvent"/>s for
/// the SendCad hotkey. Windows does not treat injected key strokes as the
/// secure attention sequence, so the receiving otak-kvm recognises the
/// Delete press while Ctrl and Alt are held and calls <c>SendSAS</c>
/// instead (see <see cref="SoftwareSas"/>); that needs the
/// <c>SoftwareSASGeneration</c> policy on the receiver. Without it the
/// keys arrive as ordinary input and no secure desktop appears.
/// </summary>
public static class SecureAttentionSequence
{
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_DELETE = 0x2E;

    /// <summary>
    /// Produce the six <see cref="KeyEvent"/>s that make up a
    /// Ctrl+Alt+Del press-and-release. Caller passes each through
    /// <see cref="InputInjector.Inject(InputEvent)"/> in order.
    /// </summary>
    public static IReadOnlyList<KeyEvent> Build(MachineId origin)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        static KeyEvent Make(MachineId origin, long ts, ushort vk, KeyState state) => new()
        {
            Origin = origin,
            Target = MachineId.None,
            TimestampUnixNs = ts,
            VirtualKey = vk,
            ScanCode = 0,
            State = state,
            Extended = false,
        };

        return
        [
            Make(origin, ts, VK_LCONTROL, KeyState.Down),
            Make(origin, ts, VK_LMENU, KeyState.Down),
            Make(origin, ts, VK_DELETE, KeyState.Down),
            Make(origin, ts, VK_DELETE, KeyState.Up),
            Make(origin, ts, VK_LMENU, KeyState.Up),
            Make(origin, ts, VK_LCONTROL, KeyState.Up),
        ];
    }
}
