using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// Read-only reference of the hotkeys <c>OtakKvm.Input.Hotkeys.HotkeyProcessor</c>
/// handles. The list is hard-coded here (the App does not reference the Input
/// project); keep it in step with <c>HotkeyProcessor.Classify</c> and the
/// <c>HotkeyAction</c> enum — the tests compare the two.
/// </summary>
public sealed partial class HotkeysViewModel : ObservableObject
{
    public string Note =>
        "ホットキーは固定で、現在は変更できません。"
        + "サービスがこの PC のキー入力を取り込んでいる間だけ働き、押したキーは他のアプリには渡りません。";

    public ObservableCollection<HotkeyBindingRow> Bindings { get; } =
    [
        new("配置の 1 番目の PC に切り替える", "Ctrl + Alt + F1", "SwitchToMachine1"),
        new("配置の 2 番目の PC に切り替える", "Ctrl + Alt + F2", "SwitchToMachine2"),
        new("配置の 3 番目の PC に切り替える", "Ctrl + Alt + F3", "SwitchToMachine3"),
        new("配置の 4 番目の PC に切り替える", "Ctrl + Alt + F4", "SwitchToMachine4"),
        new("設定画面を開く", "Ctrl + Alt + M", "ShowSettings"),
        new("このアプリを終了する（サービスは動き続けます）", "Ctrl + Alt + Shift + Q", "ExitApp"),
        new("この PC をロックする", "Ctrl + Alt + L", "LockThisMachine"),
        new("切れている PC (MWB 互換・ペアリング済み) への接続を今すぐ再試行する", "Ctrl + Alt + R", "ReconnectAll"),
        new("画面の端での PC 切り替え（Easy Mouse）を「常に切り替える」と「切り替えない」で入れ替える（Ctrl・Shift のときは変わりません）", "Ctrl + Alt + E", "ToggleEasyMouse"),
        new("すべての PC に同時に入力を送るモードを入り切りする", "Ctrl + Alt + A", "ToggleAllPcMode"),
        new("他の PC に Ctrl + Alt + Delete を送る", "Ctrl + Alt + Delete", "SendCad"),
    ];
}

/// <param name="Description">What the hotkey does, in Japanese.</param>
/// <param name="Keys">The key combination as shown to the user, e.g. <c>Ctrl + Alt + M</c>.</param>
/// <param name="Action">Internal name (<c>HotkeyAction</c>); the Service log records it when the hotkey fires.</param>
public sealed record HotkeyBindingRow(string Description, string Keys, string Action);
