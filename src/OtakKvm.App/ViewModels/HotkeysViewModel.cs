using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace OtakKvm.App.ViewModels;

public sealed partial class HotkeysViewModel : ObservableObject
{
    public ObservableCollection<HotkeyBindingRow> Bindings { get; } =
    [
        new("Ctrl+Alt+F1", "SwitchToMachine1", "Matrix の 1 番目のマシンへ切替"),
        new("Ctrl+Alt+F2", "SwitchToMachine2", "Matrix の 2 番目のマシンへ切替"),
        new("Ctrl+Alt+F3", "SwitchToMachine3", "Matrix の 3 番目のマシンへ切替"),
        new("Ctrl+Alt+F4", "SwitchToMachine4", "Matrix の 4 番目のマシンへ切替"),
        new("Ctrl+Alt+M", "ShowSettings", "設定ウィンドウを前面に表示"),
        new("Ctrl+Alt+Shift+Q", "ExitApp", "App を終了 (Service は継続)"),
        new("Ctrl+Alt+L", "LockThisMachine", "自機をロック (LockWorkStation)"),
        new("Ctrl+Alt+R", "ReconnectAll", "全レガシーピアを強制再接続"),
        new("Ctrl+Alt+E", "ToggleEasyMouse", "Easy Mouse モード切替"),
        new("Ctrl+Alt+A", "ToggleAllPcMode", "全マシン同時入力モード切替"),
        new("Ctrl+Shift+S", "ScreenCapture", "スクリーンショット (App 側で実装予定)"),
        new("Ctrl+Alt+Delete", "SendCad", "アクティブピアへ Ctrl+Alt+Del を送信"),
    ];
}

public sealed record HotkeyBindingRow(string Keys, string Action, string Description);
