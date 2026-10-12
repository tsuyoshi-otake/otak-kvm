using System.IO;

namespace OtakKvm.App;

/// <summary>
/// Best-effort error log for the App process. The user only ever sees a
/// Japanese sentence (<see cref="ViewModels.FriendlyError"/>); the exception
/// type, message and stack trace go here so an unexpected failure stays
/// diagnosable. Lives under the user's LocalAppData because the Service's
/// ProgramData log folder is not writable from the user session.
/// Never write key codes, typed text, clipboard content, PINs, security
/// codes or keys through this.
/// </summary>
public static class AppErrorLog
{
    private static readonly object Gate = new();
    private static readonly AsyncLocal<string?> DirectoryOverride = new();

    public static string Directory => DirectoryOverride.Value ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "otak-kvm", "logs");

    /// <summary>Append one entry. Never throws.</summary>
    public static void Write(string context, Exception ex)
    {
        try
        {
            var dir = Directory;
            System.IO.Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"app-{DateTime.Now:yyyyMMdd}.log");
            var entry = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [ERR] {context}{Environment.NewLine}{ex}{Environment.NewLine}";
            lock (Gate)
            {
                File.AppendAllText(path, entry);
            }
        }
        catch
        {
            // Logging must never turn into a second failure.
        }
    }

    /// <summary>Test seam: redirect entries written on this async flow.</summary>
    internal static IDisposable UseDirectory(string directory)
    {
        var previous = DirectoryOverride.Value;
        DirectoryOverride.Value = directory;
        return new Restore(() => DirectoryOverride.Value = previous);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
