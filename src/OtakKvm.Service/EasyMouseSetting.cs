using System.Text.Json;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.State;

namespace OtakKvm.Service;

/// <summary>
/// The Easy Mouse mode (#48): which edge hits may switch machines. This is
/// the one owner of the mode. The edge gate (<see cref="EasyMouseState"/>)
/// reads <see cref="Mode"/> on every check, so a change from the App or by
/// the hotkey applies to the next edge hit without a restart.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>At start the mode comes from, in this order:
/// <c>EasyMouseMode</c> fixed by an environment variable or the command line
/// (locked), the mode saved in <c>%ProgramData%\otak-kvm\easy-mouse.json</c>,
/// the configured <see cref="OtakKvmOptions.EasyMouseMode"/>. It is not part
/// of a profile: profiles apply on a restart, this applies at once.</description></item>
/// <item><description>While locked nothing changes it and the file is
/// neither read nor written.</description></item>
/// <item><description>The hotkey behaves as in MWB: it switches between
/// Enable and Disable and does nothing in Ctrl or Shift mode.</description></item>
/// <item><description>A change is saved to the file (written to
/// <c>easy-mouse.json.tmp</c> and renamed over it). The App's change is
/// saved before the request returns; the hotkey runs on the input hook
/// thread, so its change is saved on the thread pool. Every write takes the
/// mode current at that moment under one lock, so the file ends with the
/// latest mode. A file that cannot be read or written is logged (3063) and
/// the mode in memory still applies; nothing is thrown.</description></item>
/// </list>
/// </remarks>
internal sealed class EasyMouseSetting
{
    /// <summary>The configuration key an environment variable or the command line locks.</summary>
    public const string ConfigurationKey = nameof(OtakKvmOptions.EasyMouseMode);

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "otak-kvm",
        "easy-mouse.json");

    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly object _writeLock = new();
    private volatile EasyMouseMode _mode;
    private Task _lastHotkeySave = Task.CompletedTask;

    /// <param name="configured">The mode from appsettings (and the active profile).</param>
    /// <param name="locked">An environment variable or the command line sets <see cref="ConfigurationKey"/>.</param>
    /// <param name="path">The file; <see cref="DefaultPath"/> when null.</param>
    public EasyMouseSetting(EasyMouseMode configured, bool locked, ILogger logger, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        IsLocked = locked;
        FilePath = path ?? DefaultPath;

        string source;
        if (locked)
        {
            _mode = configured;
            source = "Locked";
        }
        else if (TryRead(out var saved))
        {
            _mode = saved;
            source = "Saved";
        }
        else
        {
            _mode = configured;
            source = "Configured";
        }

        _logger.LogInformation(
            KvmLogEvents.EasyMouseMode,
            "Easy Mouse mode is {Mode} ({Source})",
            _mode,
            source);
    }

    /// <summary>The file the mode is saved in.</summary>
    public string FilePath { get; }

    /// <summary>An environment variable or the command line fixes the mode.</summary>
    public bool IsLocked { get; }

    /// <summary>The mode right now. Safe to read from any thread.</summary>
    public EasyMouseMode Mode => _mode;

    /// <summary>
    /// The App's change: applies <paramref name="mode"/> (a name of
    /// <see cref="EasyMouseMode"/>, case-insensitive) and saves it before
    /// returning.
    /// </summary>
    /// <returns>False when the mode is locked or unknown; nothing changes then.</returns>
    public bool SetFromApp(string? mode)
    {
        if (IsLocked)
        {
            Refuse("App", "Locked");
            return false;
        }

        if (!TryParseMode(mode, out var requested))
        {
            Refuse("App", "UnknownMode");
            return false;
        }

        EasyMouseMode previous;
        lock (_gate)
        {
            previous = _mode;
            _mode = requested;
        }

        if (previous != requested)
        {
            LogChanged(previous, requested, "App");
        }

        // Saved even when unchanged, so a mode a failed write left only in
        // memory reaches the file once the App picks it again.
        Save();
        return true;
    }

    /// <summary>
    /// The ToggleEasyMouse hotkey, as in MWB: Enable becomes Disable and
    /// Disable becomes Enable; Ctrl and Shift stay. Never touches the file on
    /// the calling thread.
    /// </summary>
    /// <returns>The mode after the hotkey.</returns>
    public EasyMouseMode ToggleFromHotkey()
    {
        if (IsLocked)
        {
            Refuse("Hotkey", "Locked");
            return Mode;
        }

        EasyMouseMode previous;
        EasyMouseMode next;
        lock (_gate)
        {
            previous = _mode;
            next = previous switch
            {
                EasyMouseMode.Enable => EasyMouseMode.Disable,
                EasyMouseMode.Disable => EasyMouseMode.Enable,
                _ => previous,
            };
            if (next != previous)
            {
                _mode = next;
                _lastHotkeySave = Task.Run(Save);
            }
        }

        if (next == previous)
        {
            Refuse("Hotkey", "HotkeyNeedsEnableOrDisable");
        }
        else
        {
            LogChanged(previous, next, "Hotkey");
        }

        return next;
    }

    /// <summary>Completes when the save of the last hotkey change has finished. For tests.</summary>
    internal Task WhenHotkeySaved()
    {
        lock (_gate)
        {
            return _lastHotkeySave;
        }
    }

    /// <summary>
    /// <paramref name="text"/> as a name of <see cref="EasyMouseMode"/>,
    /// ignoring case. Numbers are not accepted.
    /// </summary>
    internal static bool TryParseMode(string? text, out EasyMouseMode mode)
    {
        foreach (var candidate in Enum.GetValues<EasyMouseMode>())
        {
            if (string.Equals(candidate.ToString(), text?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                mode = candidate;
                return true;
            }
        }

        mode = default;
        return false;
    }

    private bool TryRead(out EasyMouseMode mode)
    {
        mode = default;
        if (!File.Exists(FilePath))
        {
            return false;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<EasyMouseDto>(File.ReadAllBytes(FilePath))
                ?? throw new JsonException("The file holds no mode.");
            if (!TryParseMode(stored.Mode, out mode))
            {
                throw new JsonException("The file does not hold a known mode.");
            }

            return true;
        }
        catch (Exception ex)
        {
            LogStoreFailed("Read", ex);
            return false;
        }
    }

    private void Save()
    {
        lock (_writeLock)
        {
            var temp = FilePath + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new EasyMouseDto(Mode.ToString()));
                using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes);
                    file.Flush(flushToDisk: true);
                }

                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception)
                {
                    // The next write truncates it anyway.
                }

                LogStoreFailed("Write", ex);
            }
        }
    }

    private void LogChanged(EasyMouseMode previous, EasyMouseMode mode, string source) =>
        _logger.LogInformation(
            KvmLogEvents.EasyMouseModeChanged,
            "Easy Mouse mode changed from {Previous} to {Mode} ({Source})",
            previous,
            mode,
            source);

    private void Refuse(string source, string reason) =>
        _logger.LogInformation(
            KvmLogEvents.EasyMouseChangeRefused,
            "Easy Mouse change from {Source} refused: {Reason}; the mode stays {Mode}",
            source,
            reason,
            Mode);

    private void LogStoreFailed(string operation, Exception ex) =>
        _logger.LogWarning(
            KvmLogEvents.EasyMouseStoreFailed,
            ex,
            "Easy Mouse mode file {Path} could not be used ({Operation})",
            FilePath,
            operation);

    private sealed record EasyMouseDto(string? Mode);
}
