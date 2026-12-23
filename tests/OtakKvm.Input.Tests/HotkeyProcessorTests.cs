using OtakKvm.Input.Hooks;
using OtakKvm.Input.Hotkeys;

namespace OtakKvm.Input.Tests;

public sealed class HotkeyProcessorTests
{
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_F1 = 0x70;
    private const ushort VK_F2 = 0x71;
    private const ushort VK_M = 0x4D;
    private const ushort VK_Q = 0x51;
    private const ushort VK_A = 0x41;
    private const ushort VK_S = 0x53;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int LLKHF_UP = 0x80;

    private static LowLevelKeyboardEvent KeyDown(ushort vk) =>
        new(WindowMessage: WM_KEYDOWN, VirtualKey: vk, ScanCode: 0, Flags: 0, TimestampMs: 0);

    private static LowLevelKeyboardEvent KeyUp(ushort vk) =>
        new(WindowMessage: WM_KEYUP, VirtualKey: vk, ScanCode: 0, Flags: LLKHF_UP, TimestampMs: 0);

    [Fact]
    public void CtrlAltF1_FiresSwitchToMachine1_AndAbsorbs()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        Assert.False(proc.HandleKey(KeyDown(VK_LCONTROL)));
        Assert.False(proc.HandleKey(KeyDown(VK_LMENU)));
        Assert.True(proc.HandleKey(KeyDown(VK_F1)));

        Assert.Single(fired);
        Assert.Equal(HotkeyAction.SwitchToMachine1, fired[0]);
    }

    [Fact]
    public void CtrlAltShiftQ_FiresExit()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        proc.HandleKey(KeyDown(VK_LSHIFT));
        Assert.True(proc.HandleKey(KeyDown(VK_Q)));

        Assert.Equal(HotkeyAction.ExitApp, fired.Single());
    }

    [Fact]
    public void CtrlAltM_FiresShowSettings()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        Assert.True(proc.HandleKey(KeyDown(VK_M)));

        Assert.Equal(HotkeyAction.ShowSettings, fired.Single());
    }

    [Fact]
    public void NoModifiers_NoFire()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        Assert.False(proc.HandleKey(KeyDown(VK_F1)));

        Assert.Empty(fired);
    }

    [Fact]
    public void OnlyOnKeyDown_KeyUpNeverFires()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        // KeyUp for F1 should NOT fire
        Assert.False(proc.HandleKey(KeyUp(VK_F1)));
        Assert.Empty(fired);
    }

    [Fact]
    public void ModifierRelease_CancelsCombo()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        proc.HandleKey(KeyUp(VK_LMENU));  // Alt released
        Assert.False(proc.HandleKey(KeyDown(VK_F1))); // Should NOT fire

        Assert.Empty(fired);
    }

    [Fact]
    public void CtrlAltA_FiresToggleAllPcMode()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        Assert.True(proc.HandleKey(KeyDown(VK_A)));

        Assert.Equal(HotkeyAction.ToggleAllPcMode, fired.Single());
    }

    [Fact]
    public void CtrlShiftS_IsNotAHotkey_AndReachesTheForegroundApp()
    {
        // Ctrl+Shift+S is "Save As" in most Windows apps. It was absorbed
        // for a screen-capture action that was never implemented, so the
        // keystroke silently vanished.
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LSHIFT));
        Assert.False(proc.HandleKey(KeyDown(VK_S)));

        Assert.Empty(fired);
    }

    [Fact]
    public void RepeatedF1_FiresEachTime()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        proc.HandleKey(KeyDown(VK_F1));
        proc.HandleKey(KeyUp(VK_F1));
        proc.HandleKey(KeyDown(VK_F1));

        Assert.Equal(2, fired.Count);
    }

    // Windows repeats the key-down of a held key. A toggle fired by each
    // repeat ends in whichever state the last one left.
    [Theory]
    [InlineData(0x41, HotkeyAction.ToggleAllPcMode)]
    [InlineData(0x45, HotkeyAction.ToggleEasyMouse)]
    [InlineData(0x2E, HotkeyAction.SendCad)]
    public void HeldHotkey_FiresOnce_AndStaysAbsorbed(int vk, HotkeyAction expected)
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        for (var i = 0; i < 5; i++)
        {
            Assert.True(proc.HandleKey(KeyDown((ushort)vk)));
        }

        Assert.Equal(expected, Assert.Single(fired));
    }

    [Fact]
    public void ChainedHotkeys_FireWithoutReleasingTheModifiers()
    {
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        proc.HandleKey(KeyDown(VK_F1));
        proc.HandleKey(KeyDown(VK_F2));   // F1 still down
        proc.HandleKey(KeyDown(VK_F1));

        Assert.Equal(
            [HotkeyAction.SwitchToMachine1, HotkeyAction.SwitchToMachine2, HotkeyAction.SwitchToMachine1],
            fired);
    }

    // Ctrl+Alt+L: the lock screen takes the key-ups, so the hook sees the
    // next L without a release of the first one in between.
    [Fact]
    public void KeyWhoseReleaseWasNeverSeen_CanBeTyped()
    {
        const ushort VK_L = 0x4C;
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        proc.HandleKey(KeyDown(VK_L));
        proc.Modifiers.Reset();           // what the engine does on a desktop switch

        Assert.False(proc.HandleKey(KeyDown(VK_L)));
        Assert.Single(fired);
    }

    [Fact]
    public void HotkeyWhoseReleaseWasNeverSeen_FiresOnTheNextPress()
    {
        const ushort VK_L = 0x4C;
        var proc = new HotkeyProcessor();
        var fired = new List<HotkeyAction>();
        proc.HotkeyFired += fired.Add;

        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        proc.HandleKey(KeyDown(VK_L));
        proc.Modifiers.Reset();           // what the engine does on a desktop switch
        proc.HandleKey(KeyDown(VK_LCONTROL));
        proc.HandleKey(KeyDown(VK_LMENU));
        proc.HandleKey(KeyDown(VK_L));

        Assert.Equal([HotkeyAction.LockThisMachine, HotkeyAction.LockThisMachine], fired);
    }
}
