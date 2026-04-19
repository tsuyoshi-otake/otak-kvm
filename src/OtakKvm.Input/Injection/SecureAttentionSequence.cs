using OtakKvm.Core;

namespace OtakKvm.Input.Injection;

/// <summary>
/// Synthesizes Ctrl+Alt+Del as a sequence of <see cref="KeyEvent"/>s.
/// On Windows, <c>SendInput</c> cannot deliver the real SAS to the
/// secure desktop (user-mode code simply isn't allowed) — but when
/// injected into the <b>current</b> session by a LocalSystem service
/// it still clears pending UAC prompts and logons. MWB uses the same
/// approach in <c>InputHook.cs:427-446</c>; the secure-desktop path
/// requires a Winlogon-side helper that is out of scope here.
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
