using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace OtakKvm.Service;

/// <summary>
/// Configuration layering for the KVM role, lowest to highest:
/// appsettings, the active profile, environment variables, command line.
/// </summary>
/// <remarks>
/// The profile is what the user picked in the App, so it beats appsettings.
/// Environment variables and the command line are how an administrator
/// fixes a setting, so they are added again after the profile and beat it:
/// saving a profile in the App can no longer switch off, say,
/// <c>OtakKvm__SameSubnetOnly=true</c>. The keys they fix are reported as
/// <see cref="ConfigurationLocks"/>.
/// </remarks>
internal static class ServiceConfiguration
{
    /// <summary>
    /// Adds the active profile of <paramref name="profiles"/> (if any) and then
    /// <paramref name="addOverrides"/> on top of <paramref name="config"/>.
    /// </summary>
    /// <returns>What happened to the profile layer, for the startup log.</returns>
    public static ProfileLayer AddActiveProfile(
        IConfigurationBuilder config, ProfileStore profiles, Action<IConfigurationBuilder> addOverrides)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(addOverrides);

        var layer = ReadActiveProfile(profiles, out var json);
        if (json is not null)
        {
            config.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        }

        addOverrides(config);
        return layer;
    }

    /// <summary>The settings under <c>OtakKvm</c> that <paramref name="addOverrides"/> sets.</summary>
    public static ConfigurationLocks FindLocks(Action<IConfigurationBuilder> addOverrides)
    {
        ArgumentNullException.ThrowIfNull(addOverrides);
        var only = new ConfigurationBuilder();
        addOverrides(only);
        var keys = only.Build()
            .GetSection(OtakKvmOptions.SectionName)
            .GetChildren()
            .Select(c => c.Key)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new ConfigurationLocks(keys);
    }

    private static ProfileLayer ReadActiveProfile(ProfileStore profiles, out string? json)
    {
        json = null;
        var active = profiles.ReadActiveName();
        if (active is null)
        {
            return new ProfileLayer(null, ProfileLayerState.NoneActive, null);
        }

        try
        {
            json = profiles.LoadAsConfigurationJson(active);
            return json is null
                ? new ProfileLayer(active, ProfileLayerState.Missing, null)
                : new ProfileLayer(active, ProfileLayerState.Loaded, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new ProfileLayer(active, ProfileLayerState.Unreadable, ex);
        }
    }
}

/// <summary>Outcome of layering the active profile.</summary>
internal enum ProfileLayerState
{
    /// <summary>No profile is marked active; appsettings and overrides only.</summary>
    NoneActive,

    /// <summary>The active profile was layered.</summary>
    Loaded,

    /// <summary>The marker names a profile whose file is gone.</summary>
    Missing,

    /// <summary>The profile file exists but could not be read; it was skipped.</summary>
    Unreadable,
}

/// <summary>What <see cref="ServiceConfiguration.AddActiveProfile"/> did.</summary>
internal sealed record ProfileLayer(string? Name, ProfileLayerState State, Exception? Error);

/// <summary>
/// Settings under <c>OtakKvm</c> fixed by environment variables or the
/// command line. A profile cannot change them; the App shows them as locked.
/// </summary>
internal sealed record ConfigurationLocks(IReadOnlyList<string> Keys);
