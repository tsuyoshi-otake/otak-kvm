using System.Text.Json;
using System.Text.RegularExpressions;

namespace OtakKvm.App.Updates;

/// <summary>A release newer than this build, with everything needed to fetch and check its MSI.</summary>
/// <param name="Sha256">Lower-case hex, as GitHub computed it when the MSI was uploaded.</param>
internal sealed record AvailableUpdate(Version Version, Uri Download, long Size, string Sha256)
{
    public string FileName => LatestRelease.MsiName(Version);
}

/// <summary>GitHub's answer does not describe a release this app may install.</summary>
internal sealed class UnusableReleaseException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Which release counts as an update (#86): the newest published, stable
/// <c>vX.Y.Z</c> of this repository, when it is newer than the running build
/// and carries exactly the MSI that release.yml attaches to that tag.
/// </summary>
internal static partial class LatestRelease
{
    public const string Repository = "tsuyoshi-otake/otak-kvm";

    public static readonly Uri Endpoint = new($"https://api.github.com/repos/{Repository}/releases/latest");

    /// <summary>Far above the real MSI (10 MB), far below what would fill a disk.</summary>
    internal const long MaxMsiBytes = 200L * 1024 * 1024;

    public static string MsiName(Version version) => $"otak-kvm-{version}.msi";

    /// <summary>
    /// "0.1.15+commit" or "0.1.15-beta.1" → 0.1.15. Null when it is not
    /// X.Y.Z, and then no release can be compared with it.
    /// </summary>
    public static Version? ParseBuildVersion(string? informationalVersion) =>
        informationalVersion is null ? null : ParseVersion(informationalVersion.Split('+', '-')[0]);

    /// <summary>
    /// The update in GitHub's <c>releases/latest</c> answer, or null when that
    /// release is not newer than <paramref name="current"/>.
    /// </summary>
    /// <exception cref="UnusableReleaseException">
    /// The answer is not a release, or a newer release breaks the contract above.
    /// </exception>
    public static AvailableUpdate? FindUpdate(string json, Version current)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var release = document.RootElement;
            var tag = release.GetProperty("tag_name").GetString() ?? string.Empty;
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            {
                return null;
            }

            var version = (tag.StartsWith('v') ? ParseVersion(tag[1..]) : null)
                ?? throw new UnusableReleaseException("The latest release's tag is not vX.Y.Z.");
            return version > current ? ReadMsi(release, version) : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new UnusableReleaseException("GitHub's answer is not a release.", ex);
        }
    }

    private static AvailableUpdate ReadMsi(JsonElement release, Version version)
    {
        var name = MsiName(version);
        var assets = release.GetProperty("assets").EnumerateArray()
            .Where(a => a.GetProperty("name").GetString() == name)
            .ToArray();
        if (assets.Length != 1)
        {
            throw new UnusableReleaseException($"Release {version} has {assets.Length} files named {name}.");
        }

        var url = assets[0].GetProperty("browser_download_url").GetString();
        if (url != $"https://github.com/{Repository}/releases/download/v{version}/{name}")
        {
            throw new UnusableReleaseException($"The MSI of release {version} is not a download of that release.");
        }

        var size = assets[0].GetProperty("size").GetInt64();
        if (size is <= 0 or > MaxMsiBytes)
        {
            throw new UnusableReleaseException($"The MSI of release {version} has an impossible size ({size} bytes).");
        }

        var digest = assets[0].GetProperty("digest").GetString() ?? string.Empty;
        if (!Sha256Digest().IsMatch(digest))
        {
            throw new UnusableReleaseException($"The MSI of release {version} has no SHA-256.");
        }

        return new AvailableUpdate(version, new Uri(url), size, digest["sha256:".Length..].ToLowerInvariant());
    }

    private static Version? ParseVersion(string text) =>
        ThreePartVersion().IsMatch(text) ? Version.Parse(text) : null;

    // \z, not $: $ also matches before a trailing line feed.
    [GeneratedRegex(@"\A(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ThreePartVersion();

    [GeneratedRegex(@"\Asha256:[0-9A-Fa-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Digest();
}
