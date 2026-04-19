using OtakKvm.Input.Hotkeys;

namespace OtakKvm.Input.State;

/// <summary>
/// Policy for MWB's "Easy Mouse" setting — when the cursor hits a
/// screen edge, should it switch to the neighbour machine? Mirrors
/// MWB's <c>Core/EasyMouseOption.cs:7-13</c>.
/// </summary>
public enum EasyMouseMode
{
    /// <summary>Screen-edge switches are disabled entirely.</summary>
    Disable,

    /// <summary>Always allow screen-edge switches.</summary>
    Enable,

    /// <summary>Allow only while the Ctrl key is held.</summary>
    Ctrl,

    /// <summary>Allow only while the Shift key is held.</summary>
    Shift,
}

/// <summary>
/// Gate that decides whether an <see cref="EdgeDetector"/> hit should be
/// honoured by the <see cref="Switching.MachineSwitcher"/>. The live
/// modifier state comes from <see cref="ModifierState"/> so the gate
/// doesn't need its own keyboard wiring.
/// </summary>
public sealed class EasyMouseState
{
    private readonly ModifierState _modifiers;

    public EasyMouseState(ModifierState modifiers, EasyMouseMode initialMode = EasyMouseMode.Enable)
    {
        _modifiers = modifiers ?? throw new ArgumentNullException(nameof(modifiers));
        Mode = initialMode;
    }

    public EasyMouseMode Mode { get; set; }

    /// <summary>
    /// True when a screen-edge switch should be honoured right now.
    /// Hotkey-driven switches (Ctrl+Alt+F1..F4) do NOT go through this
    /// check — they always succeed.
    /// </summary>
    public bool IsSwitchAllowed() => Mode switch
    {
        EasyMouseMode.Disable => false,
        EasyMouseMode.Enable => true,
        EasyMouseMode.Ctrl => _modifiers.Ctrl,
        EasyMouseMode.Shift => _modifiers.Shift,
        _ => false,
    };

    /// <summary>Toggle between <see cref="EasyMouseMode.Enable"/> and <see cref="EasyMouseMode.Disable"/>.</summary>
    public EasyMouseMode Toggle()
    {
        Mode = Mode == EasyMouseMode.Disable
            ? EasyMouseMode.Enable
            : EasyMouseMode.Disable;
        return Mode;
    }
}
