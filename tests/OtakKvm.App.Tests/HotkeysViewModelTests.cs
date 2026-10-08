using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using OtakKvm.App.ViewModels;
using OtakKvm.App.Views;

namespace OtakKvm.App.Tests;

public class HotkeysViewModelTests
{
    // The enum members that exist in HotkeyProcessor.cs but are not offered as hotkeys.
    private static readonly string[] NotListed = ["None", "ScreenCapture"];

    [Fact]
    public void NoRow_MentionsScreenCapture_OrCtrlShiftS()
    {
        var vm = new HotkeysViewModel();

        foreach (var row in vm.Bindings)
        {
            var text = $"{row.Description}|{row.Keys}|{row.Action}";
            text.ShouldNotContain("ScreenCapture", Case.Insensitive);
            text.ShouldNotContain("Ctrl + Shift + S", Case.Insensitive);
            text.ShouldNotContain("Ctrl+Shift+S", Case.Insensitive);
            row.Keys.ShouldNotBe("Ctrl + Shift + S");
        }
    }

    [Fact]
    public void EveryRow_HasAJapaneseDescription_AKeyCombo_AndAnInternalName()
    {
        var vm = new HotkeysViewModel();

        vm.Bindings.ShouldNotBeEmpty();
        foreach (var row in vm.Bindings)
        {
            row.Description.ShouldNotBeNullOrWhiteSpace();
            row.Description.Any(c => c > 127).ShouldBeTrue($"'{row.Description}' should be Japanese");
            row.Keys.ShouldStartWith("Ctrl + Alt");
            row.Action.ShouldNotBeNullOrWhiteSpace();
            row.Action.All(c => c < 128).ShouldBeTrue("the internal name is the ASCII enum name");
        }
    }

    [Fact]
    public void Rows_AreUnique_ByKeyComboAndByAction()
    {
        var vm = new HotkeysViewModel();

        vm.Bindings.Select(r => r.Keys).Distinct().Count().ShouldBe(vm.Bindings.Count);
        vm.Bindings.Select(r => r.Action).Distinct().Count().ShouldBe(vm.Bindings.Count);
    }

    [Fact]
    public void Note_SaysTheListIsFixed()
    {
        new HotkeysViewModel().Note.ShouldContain("固定");
    }

    [Fact]
    public void Rows_MatchWhatHotkeyProcessorHandles_ExceptTheUnlistedActions()
    {
        var source = File.ReadAllText(HotkeyProcessorPath());
        var handled = HandledCombos(source);
        var listed = new HotkeysViewModel().Bindings.ToDictionary(r => r.Action, r => r.Keys);

        // Every enum member (minus None/ScreenCapture) is handled, and the page lists exactly those.
        EnumMembers(source).Except(NotListed).Order().ShouldBe(handled.Keys.Except(NotListed).Order());
        listed.Keys.Order().ShouldBe(handled.Keys.Except(NotListed).Order());

        // And each row shows the combo HotkeyProcessor really checks.
        foreach (var (action, keys) in listed)
        {
            keys.ShouldBe(handled[action], $"key combo of {action}");
        }
    }

    [Fact]
    public void HotkeysView_LoadsItsXaml_WithTheJapaneseTitle()
    {
        var title = LogViewModelTests.OnStaThread(() => new HotkeysView().Title);

        title.ShouldBe("ホットキー");
    }

    // ---- reading HotkeyProcessor.cs ----------------------------------------------
    // The App test project does not reference OtakKvm.Input, so the combos are read from the
    // processor's source. Line-based on purpose: each `if (...)` line sets the modifiers that
    // apply to the `return`/switch arms that follow it.

    private static string HotkeyProcessorPath([CallerFilePath] string thisFile = "")
    {
        var path = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(thisFile)!, "..", "..", "src", "OtakKvm.Input", "Hotkeys", "HotkeyProcessor.cs"));
        File.Exists(path).ShouldBeTrue($"{path} should exist (tests run from a source checkout)");
        return path;
    }

    private static string[] EnumMembers(string source)
    {
        var body = Regex.Match(source, @"enum\s+HotkeyAction\s*\{(?<body>.*?)\}", RegexOptions.Singleline)
            .Groups["body"].Value;
        return Regex.Matches(body, @"^\s*(?<name>[A-Za-z0-9_]+)\s*,", RegexOptions.Multiline)
            .Select(m => m.Groups["name"].Value)
            .ToArray();
    }

    /// <summary>Action name → "Ctrl + Alt [+ Shift] + Key", from the body of Classify.</summary>
    private static Dictionary<string, string> HandledCombos(string source)
    {
        var start = source.IndexOf("HotkeyAction Classify(", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, "HotkeyProcessor.Classify should exist");

        var result = new Dictionary<string, string>();
        string[] mods = [];
        string? pendingKey = null; // key of the last single-key `if`, until its `return` is read
        foreach (var raw in source[start..].Split('\n'))
        {
            var line = raw.Trim();

            var condition = Regex.Match(line, @"^if \((?<cond>.*)\)$");
            if (condition.Success)
            {
                mods = ModifiersOf(condition.Groups["cond"].Value);
                // Single-key branch: `if (mods && vk == 0x.. /* VK_X */)` then `return HotkeyAction.Y;`
                var key = Regex.Match(condition.Groups["cond"].Value, @"/\*\s*VK_(?<key>\w+)\s*\*/");
                pendingKey = key.Success ? key.Groups["key"].Value : null;
                continue;
            }

            var ret = Regex.Match(line, @"^return HotkeyAction\.(?<action>\w+);$");
            if (ret.Success && pendingKey is not null)
            {
                result[ret.Groups["action"].Value] = Combo(mods, pendingKey);
                pendingKey = null;
                continue;
            }

            var arm = Regex.Match(line, @"/\*\s*VK_(?<key>\w+)\s*\*/\s*=>\s*HotkeyAction\.(?<action>\w+),");
            if (arm.Success)
            {
                result[arm.Groups["action"].Value] = Combo(mods, arm.Groups["key"].Value);
            }
        }

        result.Remove("None");
        result.ShouldNotBeEmpty();
        return result;
    }

    private static string[] ModifiersOf(string condition)
    {
        var mods = new List<string>();
        foreach (var (token, name) in new[] { ("Ctrl", "Ctrl"), ("Alt", "Alt"), ("Shift", "Shift") })
        {
            // `_mods.Ctrl` required (not `!_mods.Ctrl`).
            if (Regex.IsMatch(condition, $@"(?<!!)_mods\.{token}\b"))
            {
                mods.Add(name);
            }
        }

        return [.. mods];
    }

    private static string Combo(string[] mods, string vkName)
    {
        var key = vkName.Length == 1 || Regex.IsMatch(vkName, @"^F\d+$")
            ? vkName
            : char.ToUpperInvariant(vkName[0]) + vkName[1..].ToLowerInvariant();
        return string.Join(" + ", [.. mods, key]);
    }
}
