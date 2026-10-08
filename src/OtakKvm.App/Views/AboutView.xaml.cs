using System.Reflection;
using System.Windows.Controls;

namespace OtakKvm.App.Views;

public partial class AboutView : Page
{
    public AboutView()
    {
        InitializeComponent();
        var assembly = typeof(AboutView).Assembly;
        VersionText.Text = "バージョン " + FormatVersion(
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            assembly.GetName().Version);
    }

    /// <summary>
    /// "1.2.3+0123456789abcdef…" (the SDK appends the commit) → "1.2.3 (0123456)";
    /// without an informational version, the assembly version.
    /// </summary>
    internal static string FormatVersion(string? informationalVersion, Version? assemblyVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return assemblyVersion?.ToString(3) ?? "不明";
        }

        var plus = informationalVersion.IndexOf('+');
        if (plus < 0)
        {
            return informationalVersion;
        }

        var version = informationalVersion[..plus];
        var commit = informationalVersion[(plus + 1)..];
        return commit.Length == 0
            ? version
            : $"{version} ({commit[..Math.Min(7, commit.Length)]})";
    }
}
