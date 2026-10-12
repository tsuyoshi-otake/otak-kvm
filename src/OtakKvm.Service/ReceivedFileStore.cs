using System.Buffers;

namespace OtakKvm.Service;

/// <summary>
/// Writes files that peers send over the MWB clipboard/file port (15100)
/// into one folder. The name comes from the peer, so it is never trusted:
/// a file lands directly in the folder or not at all, and never replaces
/// a file that is already there.
/// </summary>
internal static class ReceivedFileStore
{
    /// <summary>Longest name accepted, leaving room for the folder and a " (n)" suffix.</summary>
    internal const int MaxNameLength = 240;

    private const int MaxNameAttempts = 1000;

    private static readonly SearchValues<char> InvalidNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    // Device names Windows resolves in every folder, with or without an
    // extension ("NUL.txt" is still NUL).
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>
    /// The name to save <paramref name="peerName"/> under, or null when it
    /// cannot be saved safely. A sender may include its own folders
    /// (<c>C:\x\a.txt</c>, <c>..\a.txt</c>); only the last part is kept.
    /// Refused: an empty name, characters Windows does not allow in a name
    /// (<c>:</c>, which would also open an alternate data stream, control
    /// characters, ...), a trailing dot or space (<c>.</c> and <c>..</c>
    /// included), reserved device names, and names over
    /// <see cref="MaxNameLength"/> characters.
    /// </summary>
    internal static string? SafeName(string? peerName)
    {
        if (string.IsNullOrEmpty(peerName))
        {
            return null;
        }

        var name = peerName[(peerName.AsSpan().LastIndexOfAny('\\', '/') + 1)..];
        if (name.Length is 0 or > MaxNameLength
            || name.AsSpan().ContainsAny(InvalidNameChars)
            || name[^1] is '.' or ' ')
        {
            return null;
        }

        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        return ReservedNames.Contains(stem) ? null : name;
    }

    /// <summary>
    /// Save <paramref name="payload"/> in <paramref name="directory"/> under
    /// the <see cref="SafeName"/> of <paramref name="peerName"/>. When that
    /// name is taken, the file is saved as <c>name (1).ext</c>,
    /// <c>name (2).ext</c> and so on. The content is written to a
    /// temporary <c>.otak-kvm-*.partial</c> file first and only renamed once
    /// complete, so a partial file never carries the real name.
    /// </summary>
    /// <returns>The path written, or null when the name was refused.</returns>
    /// <exception cref="IOException">The folder or the file could not be
    /// written, or no free name was found; the temporary file is
    /// removed.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder may not be
    /// written.</exception>
    internal static async Task<string?> SaveAsync(
        string directory, string? peerName, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (SafeName(peerName) is not { } name)
        {
            return null;
        }

        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".otak-kvm-{Guid.NewGuid():N}.partial");
        try
        {
            var stream = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            }

            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            for (var n = 0; n < MaxNameAttempts; n++)
            {
                var candidate = Path.Combine(directory, n == 0 ? name : $"{stem} ({n}){extension}");
                try
                {
                    // The move itself refuses a taken name, so a file that
                    // appears at the same moment is never replaced.
                    File.Move(temp, candidate, overwrite: false);
                    return candidate;
                }
                catch (IOException) when (Exists(candidate))
                {
                    // Taken by a file or a folder (File.Move reports both as
                    // IOException): try the next name.
                }
            }

            throw new IOException($"No free name after {MaxNameAttempts} attempts.");
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    // Cleanup after success (no-op) or failure; it must not hide the
    // exception that is already on its way out.
    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
}
