using System.Text.Json;
using System.Text.Json.Serialization;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Service;

/// <summary>
/// Named-profile store. Each profile holds the <see cref="OtakKvmOptions"/>
/// members the App edits (the members of <c>ProfileBody</c>), persisted as
/// JSON under <c>%ProgramData%\otak-kvm\profiles\</c>. A tiny marker file
/// identifies the currently active profile so the Service can load it on
/// startup.
/// </summary>
/// <remarks>
/// <para>
/// Only the App's members are stored. A profile used to hold every option
/// with its default, so saving one in the App silently replaced settings the
/// App never shows (<c>SameSubnetOnly</c>, <c>Diagnostics</c>, ...) that came
/// from appsettings. Older full files still load; their extra members are
/// ignored.
/// </para>
/// <para>
/// Profile switches do not hot-reload the Service. The UI writes a new
/// active profile and asks the user (or future code) to restart the Service.
/// This keeps configuration rebinding predictable — transports, hooks and
/// reconnectors are all constructed once in <see cref="KvmWorker"/>.
/// </para>
/// <para>
/// Names are constrained to <c>[A-Za-z0-9_-]</c> (1..32 chars) so they can
/// safely be used as file names on all Windows filesystems.
/// </para>
/// </remarks>
public sealed class ProfileStore
{
    public string ProfilesDirectory { get; }

    public string ActiveProfileMarker { get; }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = null,        // preserve "LegacyCompat" exactly
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public ProfileStore(string? rootOverride = null)
    {
        var root = rootOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "otak-kvm");
        ProfilesDirectory = Path.Combine(root, "profiles");
        ActiveProfileMarker = Path.Combine(root, "active-profile.json");
        Directory.CreateDirectory(ProfilesDirectory);
    }

    /// <summary>Enumerate profile names (unordered, case-sensitive).</summary>
    public IReadOnlyList<string> ListNames()
    {
        if (!Directory.Exists(ProfilesDirectory))
        {
            return [];
        }

        return [.. Directory.EnumerateFiles(ProfilesDirectory, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => !string.IsNullOrEmpty(n))
            .Cast<string>()
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Load profile <paramref name="name"/>. Returns null if missing.</summary>
    public OtakKvmOptions? Load(string name)
    {
        ValidateName(name);
        var path = ProfilePath(name);
        if (!File.Exists(path))
        {
            return null;
        }

        return ReadDocument(path)?.ToOptions();
    }

    /// <summary>
    /// Profile <paramref name="name"/> as a configuration source
    /// (<c>{"OtakKvm": {...}}</c>) holding only the stored members, or null
    /// when it does not exist.
    /// </summary>
    public string? LoadAsConfigurationJson(string name)
    {
        ValidateName(name);
        var path = ProfilePath(name);
        if (!File.Exists(path))
        {
            return null;
        }

        var document = ReadDocument(path) ?? new ProfileDocument();
        return "{\"" + OtakKvmOptions.SectionName + "\":"
            + JsonSerializer.Serialize(document, SerializerOptions) + "}";
    }

    /// <summary>
    /// Write profile <paramref name="name"/> (replacing if present). The file
    /// is written next to the old one and moved over it, so a crash never
    /// leaves a half-written profile.
    /// </summary>
    public void Save(string name, OtakKvmOptions options)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(options);
        var path = ProfilePath(name);
        var json = JsonSerializer.Serialize(ProfileDocument.From(options), SerializerOptions);
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Delete profile. Returns false if the file didn't exist.</summary>
    public bool Delete(string name)
    {
        ValidateName(name);
        var path = ProfilePath(name);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);

        // If this was the active profile, clear the marker.
        if (string.Equals(ReadActiveName(), name, StringComparison.Ordinal))
        {
            if (File.Exists(ActiveProfileMarker))
            {
                File.Delete(ActiveProfileMarker);
            }
        }

        return true;
    }

    /// <summary>Return the name of the currently active profile, or null.</summary>
    public string? ReadActiveName()
    {
        if (!File.Exists(ActiveProfileMarker))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(ActiveProfileMarker);
            var marker = JsonSerializer.Deserialize<ActiveMarker>(stream, SerializerOptions);
            return marker?.Name;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Set the active profile. <paramref name="name"/> must exist in the
    /// store. Pass null to clear the marker.
    /// </summary>
    public void SetActive(string? name)
    {
        if (name is null)
        {
            if (File.Exists(ActiveProfileMarker))
            {
                File.Delete(ActiveProfileMarker);
            }

            return;
        }

        ValidateName(name);
        var path = ProfilePath(name);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"Profile '{name}' does not exist in {ProfilesDirectory}.",
                path);
        }

        var json = JsonSerializer.Serialize(new ActiveMarker { Name = name }, SerializerOptions);
        File.WriteAllText(ActiveProfileMarker, json);
    }

    private string ProfilePath(string name) =>
        Path.Combine(ProfilesDirectory, name + ".json");

    private static ProfileDocument? ReadDocument(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<ProfileDocument>(stream, SerializerOptions);
    }

    private static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 32)
        {
            throw new ArgumentException("Profile name must be 32 characters or fewer.", nameof(name));
        }

        foreach (var ch in name)
        {
            var ok = (ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch == '-' || ch == '_';
            if (!ok)
            {
                throw new ArgumentException(
                    $"Profile name '{name}' contains illegal character '{ch}'. Allowed: [A-Za-z0-9_-].",
                    nameof(name));
            }
        }
    }

    private sealed class ActiveMarker
    {
        public string? Name { get; set; }
    }

    /// <summary>The stored members: exactly what <c>ProfileBody</c> carries.</summary>
    private sealed class ProfileDocument
    {
        public string? LegacySecurityCode { get; set; }

        public MwbCompat LegacyCompat { get; set; } = MwbCompat.Garage;

        public int LegacyListenPort { get; set; } = 15101;

        public int NativeListenPort { get; set; } = 15201;

        public bool CaptureInput { get; set; }

        public bool AdvertiseMdns { get; set; } = true;

        public string? SelfNameOverride { get; set; }

        public List<LegacyOutboundPeer> OutboundLegacyPeers { get; set; } = [];

        public Dictionary<string, string> IpMappings { get; set; } = [];

        public static ProfileDocument From(OtakKvmOptions o) => new()
        {
            LegacySecurityCode = o.LegacySecurityCode,
            LegacyCompat = o.LegacyCompat,
            LegacyListenPort = o.LegacyListenPort,
            NativeListenPort = o.NativeListenPort,
            CaptureInput = o.CaptureInput,
            AdvertiseMdns = o.AdvertiseMdns,
            SelfNameOverride = o.SelfNameOverride,
            OutboundLegacyPeers = [.. o.OutboundLegacyPeers],
            IpMappings = new Dictionary<string, string>(o.IpMappings),
        };

        public OtakKvmOptions ToOptions() => new()
        {
            LegacySecurityCode = LegacySecurityCode,
            LegacyCompat = LegacyCompat,
            LegacyListenPort = LegacyListenPort,
            NativeListenPort = NativeListenPort,
            CaptureInput = CaptureInput,
            AdvertiseMdns = AdvertiseMdns,
            SelfNameOverride = SelfNameOverride,
            OutboundLegacyPeers = [.. OutboundLegacyPeers],
            IpMappings = new Dictionary<string, string>(IpMappings),
        };
    }
}
