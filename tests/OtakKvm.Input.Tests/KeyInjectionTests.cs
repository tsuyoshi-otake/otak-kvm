using OtakKvm.Core;
using OtakKvm.Input.Injection;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Tests;

/// <summary>
/// Which <c>INPUT</c> a key event becomes. The scan codes and flags in the
/// data were measured on a Japanese (106) layout with an absorbing low-level
/// hook: sent by scan code, each of the "virtual key" rows below arrived as
/// another key or as none (VK 0x00 / 0xFF).
/// </summary>
public sealed class KeyInjectionTests
{
    private const uint Extended = NativeMethods.KEYEVENTF_EXTENDEDKEY;
    private const uint Up = NativeMethods.KEYEVENTF_KEYUP;
    private const uint ByScanCode = NativeMethods.KEYEVENTF_SCANCODE;

    // MapVirtualKey(vk, MAPVK_VK_TO_VSC) on the 106 layout.
    private static uint JapaneseScanCodeOf(uint vk) => vk switch
    {
        0x41 => 0x1E,   // A
        0x27 => 0x4D,   // Right
        0x2C => 0x54,   // PrintScreen: the SysRq code, not the key's 0x37
        0x90 => 0x45,   // NumLock
        0xA1 => 0x36,   // Right Shift
        0xF3 => 0x29,   // Hankaku/Zenkaku, one of its two virtual keys
        _ => 0,         // CapsLock, Pause and 0xF4 (the other one) have none
    };

    // MWB sends no scan code, only the virtual key and the extended flag.
    [Theory]
    [InlineData(0xA1, true, 0x36)]    // Right Shift: the hook reports it as extended
    [InlineData(0x2C, true, 0x54)]    // PrintScreen
    [InlineData(0x90, true, 0x45)]    // NumLock
    [InlineData(0x13, false, 0)]      // Pause: pressed Left Ctrl when sent by scan code
    [InlineData(0x14, false, 0)]      // CapsLock
    [InlineData(0xF3, false, 0x29)]   // Hankaku/Zenkaku
    [InlineData(0xF4, false, 0)]      // Hankaku/Zenkaku, every other press
    [InlineData(0x41, false, 0x1E)]
    [InlineData(0x27, true, 0x4D)]
    public void KeyWithoutAScanCode_IsInjectedByVirtualKey(int vk, bool extended, int expectedScan)
    {
        var input = InputInjector.BuildKeyInput(Key(vk, scan: 0, extended), JapaneseScanCodeOf);

        input.Type.ShouldBe(NativeMethods.INPUT_KEYBOARD);
        input.Ki.WVk.ShouldBe((ushort)vk);
        input.Ki.WScan.ShouldBe((ushort)expectedScan);
        input.Ki.DwFlags.ShouldBe(extended ? Extended : 0u);
    }

    // The sender's own scan code wins, so a receiver with another layout
    // presses the same physical key.
    [Theory]
    [InlineData(0x51, false, 0x10)]   // Q
    [InlineData(0x27, true, 0x4D)]    // Right
    [InlineData(0x2C, true, 0x37)]    // PrintScreen
    [InlineData(0xF4, false, 0x29)]   // Hankaku/Zenkaku
    [InlineData(0xA0, false, 0x2A)]   // Left Shift
    public void KeyWithAScanCode_IsInjectedByScanCode(int vk, bool extended, int scan)
    {
        var input = InputInjector.BuildKeyInput(Key(vk, scan, extended), JapaneseScanCodeOf);

        input.Ki.WScan.ShouldBe((ushort)scan);
        input.Ki.DwFlags.ShouldBe(ByScanCode | (extended ? Extended : 0u));
    }

    // The hook reports these with a scan code that does not lead back to them.
    [Theory]
    [InlineData(0xA1, true, 0x36)]    // Right Shift: E0 36 is no key
    [InlineData(0x13, false, 0x45)]   // Pause: 45 is NumLock
    [InlineData(0x90, true, 0x45)]    // NumLock: E0 45 is no key
    [InlineData(0x16, false, 0xF2)]   // IME on: cut to 0x72
    [InlineData(0x1A, false, 0xF1)]   // IME off: cut to 0x71
    public void KeyWhoseScanCodeDoesNotLeadBackToIt_IsInjectedByVirtualKey(int vk, bool extended, int scan)
    {
        var input = InputInjector.BuildKeyInput(Key(vk, scan, extended), JapaneseScanCodeOf);

        input.Ki.WVk.ShouldBe((ushort)vk);
        input.Ki.WScan.ShouldBe((ushort)scan);
        input.Ki.DwFlags.ShouldBe(extended ? Extended : 0u);
    }

    [Theory]
    [InlineData(0xA1, 0)]
    [InlineData(0xA1, 0x36)]
    [InlineData(0x41, 0x1E)]
    public void ARelease_TakesTheSameRouteAsItsPress(int vk, int scan)
    {
        var press = InputInjector.BuildKeyInput(Key(vk, scan, extended: false), JapaneseScanCodeOf);
        var release = InputInjector.BuildKeyInput(
            Key(vk, scan, extended: false) with { State = KeyState.Up }, JapaneseScanCodeOf);

        release.Ki.WVk.ShouldBe(press.Ki.WVk);
        release.Ki.WScan.ShouldBe(press.Ki.WScan);
        release.Ki.DwFlags.ShouldBe(press.Ki.DwFlags | Up);
    }

    private static KeyEvent Key(int vk, int scan, bool extended) => new()
    {
        Origin = new MachineId(1),
        Target = new MachineId(2),
        TimestampUnixNs = 1,
        VirtualKey = (ushort)vk,
        ScanCode = (ushort)scan,
        State = KeyState.Down,
        Extended = extended,
    };
}
