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
/// <remarks>
/// The gate does not own the mode: it reads it from the caller on every
/// check, so a mode changed from the App or by the hotkey applies to the
/// next edge hit and there is no second copy to keep in step (#48).
/// </remarks>
public sealed class EasyMouseState
{
    private readonly ModifierState _modifiers;
    private readonly Func<EasyMouseMode> _mode;

    public EasyMouseState(ModifierState modifiers, Func<EasyMouseMode> mode)
    {
        _modifiers = modifiers ?? throw new ArgumentNullException(nameof(modifiers));
        _mode = mode ?? throw new ArgumentNullException(nameof(mode));
    }

    /// <summary>The mode right now, as the owner reports it.</summary>
    public EasyMouseMode Mode => _mode();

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
}
