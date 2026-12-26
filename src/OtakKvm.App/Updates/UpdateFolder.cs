using System.IO;
using System.Text.Json;

namespace OtakKvm.App.Updates;

/// <summary>
/// Where the update keeps its files, per user: the MSI while it is being
/// installed, and whether to look for updates automatically.
/// </summary>
internal sealed class UpdateFolder(string path)
{
    private sealed record Settings(bool CheckAutomatically);

    public static UpdateFolder ForThisUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "otak-kvm", "updates"));

    private string SettingsPath => Path.Combine(path, "settings.json");

    /// <summary>The path for this update's MSI, in a folder that exists and holds no other MSI.</summary>
    public string PrepareFor(AvailableUpdate update)
    {
        Directory.CreateDirectory(path);
        DeleteInstallers();
        return Path.Combine(path, update.FileName);
    }

    /// <summary>Remove the MSIs of earlier updates. Never throws; one still in use stays until the next time.</summary>
    public void DeleteInstallers()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "otak-kvm-*.msi"))
            {
                TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No folder yet, or it cannot be listed: nothing to clean up.
        }
    }

    /// <summary>True unless the user turned it off; an unreadable file counts as not turned off.</summary>
    public bool ReadCheckAutomatically()
    {
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath))?.CheckAutomatically ?? true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    public void WriteCheckAutomatically(bool value)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(value)));
    }

    public static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
