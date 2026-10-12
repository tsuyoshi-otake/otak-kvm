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
    /// Ctrl+Alt+Del press-and-release, addressed to
    /// <paramref name="target"/> (the machine that has the input;
    /// <see cref="MachineId.None"/> reaches every peer). The caller
    /// dispatches them in order.
    /// </summary>
    public static IReadOnlyList<KeyEvent> Build(MachineId origin, MachineId target)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        KeyEvent Make(ushort vk, KeyState state) => new()
        {
            Origin = origin,
            Target = target,
            TimestampUnixNs = ts,
            VirtualKey = vk,
            ScanCode = 0,
            State = state,
            Extended = false,
        };

        return
        [
            Make(VK_LCONTROL, KeyState.Down),
            Make(VK_LMENU, KeyState.Down),
            Make(VK_DELETE, KeyState.Down),
            Make(VK_DELETE, KeyState.Up),
            Make(VK_LMENU, KeyState.Up),
            Make(VK_LCONTROL, KeyState.Up),
        ];
    }
}
