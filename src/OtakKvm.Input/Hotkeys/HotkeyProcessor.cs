using OtakKvm.Input.Hooks;

namespace OtakKvm.Input.Hotkeys;

/// <summary>
/// Hotkeys recognized in Phase A. Matches the subset of MWB's
/// <c>InputHook.ProcessHotKeys</c> we currently want to support.
/// </summary>
public enum HotkeyAction
{
    None,
    SwitchToMachine1,
    SwitchToMachine2,
    SwitchToMachine3,
    SwitchToMachine4,
    ShowSettings,
    ExitApp,
    // Phase B additions:
    LockThisMachine,
    ReconnectAll,
    ToggleEasyMouse,
    ToggleAllPcMode,
    // Phase C additions:
    ScreenCapture,
    SendCad,
}

/// <summary>
/// State machine that watches keyboard events from
/// <see cref="LowLevelKeyboardHook"/>, tracks modifier state via
/// <see cref="ModifierState"/>, and fires <see cref="HotkeyFired"/>
/// whenever a recognized combo is pressed.
///
/// Mirrors MWB's <c>Class/InputHook.cs:516-624</c>. The hook absorbs
/// the key event (returns <see langword="true"/> from
/// <see cref="HandleKey"/>) so the target window never sees
/// <c>Ctrl+Alt+F1</c>.
/// </summary>
public sealed class HotkeyProcessor
{
    private readonly ModifierState _mods = new();

    public ModifierState Modifiers => _mods;

    public event Action<HotkeyAction>? HotkeyFired;

    /// <summary>
    /// Feed one keyboard event. Returns <see langword="true"/> when the
    /// event was consumed by a hotkey and should not propagate further.
    /// </summary>
    public bool HandleKey(LowLevelKeyboardEvent evt)
    {
        var isDown = !evt.IsKeyUp;
        if (ModifierState.IsModifier(evt.VirtualKey))
        {
            _mods.Update(evt.VirtualKey, isDown);
            return false; // never absorb modifier keys — other apps need them
        }

        if (!isDown)
        {
            // Only fire on KeyDown, matching MWB's behaviour.
            return false;
        }

        var action = Classify(evt.VirtualKey);
        if (action == HotkeyAction.None)
        {
            return false;
        }

        HotkeyFired?.Invoke(action);
        return true;
    }

    private HotkeyAction Classify(ushort vk)
    {
        // Ctrl+Alt+Shift+Q — exit app
        if (_mods.Ctrl && _mods.Alt && _mods.Shift && vk == 0x51 /* VK_Q */)
        {
            return HotkeyAction.ExitApp;
        }

        // Ctrl+Shift+S — screen capture (no Alt)
        if (_mods.Ctrl && _mods.Shift && !_mods.Alt && vk == 0x53 /* VK_S */)
        {
            return HotkeyAction.ScreenCapture;
        }

        // Ctrl+Alt+Del — CAD send (intercepts the raw CAD for routing)
        if (_mods.Ctrl && _mods.Alt && vk == 0x2E /* VK_DELETE */)
        {
            return HotkeyAction.SendCad;
        }

        // Ctrl+Alt+FN
        if (_mods.Ctrl && _mods.Alt && !_mods.Shift)
        {
            return vk switch
            {
                0x70 /* VK_F1 */ => HotkeyAction.SwitchToMachine1,
                0x71 /* VK_F2 */ => HotkeyAction.SwitchToMachine2,
                0x72 /* VK_F3 */ => HotkeyAction.SwitchToMachine3,
                0x73 /* VK_F4 */ => HotkeyAction.SwitchToMachine4,
                0x4D /* VK_M */ => HotkeyAction.ShowSettings,
                0x4C /* VK_L */ => HotkeyAction.LockThisMachine,
                0x52 /* VK_R */ => HotkeyAction.ReconnectAll,
                0x45 /* VK_E */ => HotkeyAction.ToggleEasyMouse,
                0x41 /* VK_A */ => HotkeyAction.ToggleAllPcMode,
                _ => HotkeyAction.None,
            };
        }

        return HotkeyAction.None;
    }
}
