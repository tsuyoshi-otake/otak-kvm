using OtakKvm.Input.Hotkeys;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

public sealed class EasyMouseStateTests
{
    [Fact]
    public void Disable_NeverAllows()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, EasyMouseMode.Disable);

        Assert.False(state.IsSwitchAllowed());

        mods.Update(0xA2, true); // Left Ctrl down
        Assert.False(state.IsSwitchAllowed());
    }

    [Fact]
    public void Enable_AlwaysAllows()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, EasyMouseMode.Enable);

        Assert.True(state.IsSwitchAllowed());
    }

    [Fact]
    public void CtrlMode_RequiresCtrl()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, EasyMouseMode.Ctrl);

        Assert.False(state.IsSwitchAllowed());

        mods.Update(0xA2, true); // Left Ctrl down
        Assert.True(state.IsSwitchAllowed());

        mods.Update(0xA2, false); // released
        Assert.False(state.IsSwitchAllowed());
    }

    [Fact]
    public void ShiftMode_RequiresShift()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, EasyMouseMode.Shift);

        Assert.False(state.IsSwitchAllowed());

        mods.Update(0xA0, true); // Left Shift down
        Assert.True(state.IsSwitchAllowed());
    }

    [Fact]
    public void CtrlMode_RightCtrlAlsoWorks()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, EasyMouseMode.Ctrl);

        mods.Update(0xA3, true); // Right Ctrl
        Assert.True(state.IsSwitchAllowed());
    }

    [Fact]
    public void Toggle_FlipsEnableDisable()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, EasyMouseMode.Enable);

        var after1 = state.Toggle();
        Assert.Equal(EasyMouseMode.Disable, after1);
        Assert.False(state.IsSwitchAllowed());

        var after2 = state.Toggle();
        Assert.Equal(EasyMouseMode.Enable, after2);
        Assert.True(state.IsSwitchAllowed());
    }

    [Fact]
    public void Toggle_FromCtrl_GoesToDisable_AndBackToEnable()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, EasyMouseMode.Ctrl);

        // Ctrl is not "Disable", so first toggle goes to Disable.
        Assert.Equal(EasyMouseMode.Disable, state.Toggle());
        Assert.Equal(EasyMouseMode.Enable, state.Toggle());
    }
}
