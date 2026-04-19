using System.Text.Json;
using System.Text.Json.Serialization;

namespace OtakKvm.Service;

/// <summary>
/// Named-profile store. Each profile is one <see cref="OtakKvmOptions"/>
/// persisted as JSON under <c>%ProgramData%\otak-kvm\profiles\</c>. A tiny
/// marker file identifies the currently active profile so the Service can
/// load it on startup.
/// </summary>
/// <remarks>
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

        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<OtakKvmOptions>(stream, SerializerOptions);
    }

    /// <summary>Write profile <paramref name="name"/> (replacing if present).</summary>
    public void Save(string name, OtakKvmOptions options)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(options);
        var path = ProfilePath(name);
        var json = JsonSerializer.Serialize(options, SerializerOptions);
        File.WriteAllText(path, json);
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
}
