using OtakKvm.Input.Hotkeys;
using OtakKvm.Input.State;

namespace OtakKvm.Input.Tests;

public sealed class EasyMouseStateTests
{
    [Fact]
    public void Disable_NeverAllows()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, () => EasyMouseMode.Disable);

        Assert.False(state.IsSwitchAllowed());

        mods.Update(0xA2, true); // Left Ctrl down
        Assert.False(state.IsSwitchAllowed());
    }

    [Fact]
    public void Enable_AlwaysAllows()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, () => EasyMouseMode.Enable);

        Assert.True(state.IsSwitchAllowed());
    }

    [Fact]
    public void CtrlMode_RequiresCtrl()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, () => EasyMouseMode.Ctrl);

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
        var state = new EasyMouseState(mods, () => EasyMouseMode.Shift);

        Assert.False(state.IsSwitchAllowed());

        mods.Update(0xA0, true); // Left Shift down
        Assert.True(state.IsSwitchAllowed());
    }

    [Fact]
    public void CtrlMode_RightCtrlAlsoWorks()
    {
        var mods = new ModifierState();
        var state = new EasyMouseState(mods, () => EasyMouseMode.Ctrl);

        mods.Update(0xA3, true); // Right Ctrl
        Assert.True(state.IsSwitchAllowed());
    }

    [Fact]
    public void AModeChangedByTheOwner_AppliesToTheNextCheck()
    {
        var mods = new ModifierState();
        var mode = EasyMouseMode.Enable;
        var state = new EasyMouseState(mods, () => mode);
        Assert.True(state.IsSwitchAllowed());

        mode = EasyMouseMode.Ctrl;

        Assert.Equal(EasyMouseMode.Ctrl, state.Mode);
        Assert.False(state.IsSwitchAllowed());
        mods.Update(0xA2, true); // Left Ctrl down
        Assert.True(state.IsSwitchAllowed());
    }
}
