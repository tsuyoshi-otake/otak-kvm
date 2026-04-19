namespace OtakKvm.Input.Hotkeys;

/// <summary>
/// Current state of the modifier keys (Ctrl / Alt / Shift / Win) as
/// observed by the low-level keyboard hook. Left and right variants are
/// tracked separately because MWB's hotkey spec differentiates them
/// (e.g. Ctrl+Alt+Shift+Q may require the right-hand keys only).
/// </summary>
public sealed class ModifierState
{
    public bool LeftCtrl { get; private set; }
    public bool RightCtrl { get; private set; }
    public bool LeftAlt { get; private set; }
    public bool RightAlt { get; private set; }
    public bool LeftShift { get; private set; }
    public bool RightShift { get; private set; }

    public bool Ctrl => LeftCtrl || RightCtrl;
    public bool Alt => LeftAlt || RightAlt;
    public bool Shift => LeftShift || RightShift;

    /// <summary>
    /// Update state for a virtual-key + down/up transition. Virtual-key
    /// codes for VK_LCONTROL (0xA2), VK_RCONTROL (0xA3), VK_LMENU (0xA4),
    /// VK_RMENU (0xA5), VK_LSHIFT (0xA0), VK_RSHIFT (0xA1). Returns true
    /// when the state actually changed.
    /// </summary>
    public bool Update(ushort virtualKey, bool isKeyDown)
    {
        bool changed;
        switch (virtualKey)
        {
            case 0xA0: changed = LeftShift != isKeyDown; LeftShift = isKeyDown; return changed;
            case 0xA1: changed = RightShift != isKeyDown; RightShift = isKeyDown; return changed;
            case 0xA2: changed = LeftCtrl != isKeyDown; LeftCtrl = isKeyDown; return changed;
            case 0xA3: changed = RightCtrl != isKeyDown; RightCtrl = isKeyDown; return changed;
            case 0xA4: changed = LeftAlt != isKeyDown; LeftAlt = isKeyDown; return changed;
            case 0xA5: changed = RightAlt != isKeyDown; RightAlt = isKeyDown; return changed;
            // Generic VK_CONTROL / VK_MENU / VK_SHIFT fall back to the left side.
            case 0x10: changed = LeftShift != isKeyDown; LeftShift = isKeyDown; return changed;
            case 0x11: changed = LeftCtrl != isKeyDown; LeftCtrl = isKeyDown; return changed;
            case 0x12: changed = LeftAlt != isKeyDown; LeftAlt = isKeyDown; return changed;
            default: return false;
        }
    }

    public void Reset()
    {
        LeftCtrl = RightCtrl = LeftAlt = RightAlt = LeftShift = RightShift = false;
    }

    public static bool IsModifier(ushort virtualKey) => virtualKey switch
    {
        0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 => true,
        _ => false,
    };
}
