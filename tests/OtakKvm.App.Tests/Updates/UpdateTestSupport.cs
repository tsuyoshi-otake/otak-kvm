using System.IO;
using OtakKvm.App.Updates;

namespace OtakKvm.App.Tests.Updates;

/// <summary>A clock that moves only when told to; local time is UTC+9.</summary>
internal sealed class SetClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public override TimeZoneInfo LocalTimeZone { get; } =
        TimeZoneInfo.CreateCustomTimeZone("test+9", TimeSpan.FromHours(9), "test+9", "test+9");
}

/// <summary>A folder under the system temp path, deleted on dispose.</summary>
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "otak-kvm-updatetest-" + Guid.NewGuid().ToString("N"));

    public UpdateFolder Updates => new(Path);

    public string[] Files => Directory.Exists(Path)
        ? [.. Directory.EnumerateFiles(Path).Select(f => System.IO.Path.GetFileName(f)).Order()]
        : [];

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}

internal static class ReleaseJson
{
    public const string Hash = "bd8189ec8ddd4f51cfde4f9b28ec86a16fbaf2e4233a53976077207b3af5844e";

    /// <summary>GitHub's answer for a release of <paramref name="version"/>, with the parts a test bends.</summary>
    public static string Of(
        string version,
        string? tag = null,
        string? asset = null,
        string? url = null,
        string size = "10035200",
        string digest = "\"sha256:" + Hash + "\"",
        string draft = "false",
        string prerelease = "false",
        int copies = 1)
    {
        asset ??= $"otak-kvm-{version}.msi";
        url ??= $"https://github.com/tsuyoshi-otake/otak-kvm/releases/download/v{version}/{asset}";
        var msi = $$"""{"name":"{{asset}}","size":{{size}},"digest":{{digest}},"browser_download_url":"{{url}}"}""";
        var assets = string.Join(",", Enumerable.Repeat(msi, copies)
            .Append($$"""{"name":"otak-kvm-{{version}}.msi.sha256","size":87,"digest":null,"browser_download_url":"https://example.com/"}"""));
        return $$"""{"tag_name":"{{tag ?? "v" + version}}","draft":{{draft}},"prerelease":{{prerelease}},"assets":[{{assets}}]}""";
    }
}
