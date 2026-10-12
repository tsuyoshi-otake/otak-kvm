using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace OtakKvm.App.ViewModels;

/// <summary>Severity of one log line, as Serilog writes it with <c>{Level:u3}</c>.</summary>
public enum LogEntryLevel
{
    Verbose,
    Debug,
    Information,
    Warning,
    Error,
    Fatal,
}

/// <summary>
/// One displayed log line. Lines without a level token of their own (the
/// stack trace under an error) carry the level of the entry above them, so a
/// whole entry is coloured alike.
/// </summary>
public sealed record LogLine(string Text, LogEntryLevel Level);

/// <summary>
/// Log viewer for the Service's <c>service-*.log</c> files under
/// <c>%ProgramData%\otak-kvm\logs\</c>. Reads only the tail of the newest file
/// (the Service may have run for days) and, on every tick while the page is
/// open, only the bytes appended since the previous read.
/// </summary>
public sealed partial class LogViewModel : ObservableObject, IAutoRefreshable
{
    /// <summary>Most lines kept in <see cref="Lines"/>; older ones are dropped.</summary>
    public const int MaxLines = 2000;

    /// <summary>Longest line kept whole; a longer one is cut so a single huge entry cannot stall the list.</summary>
    internal const int MaxLineLength = 4000;

    /// <summary>How much of the end of a file is read when (re)starting.</summary>
    internal const int TailBytes = 256 * 1024;

    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// More new lines than this in one tick replace the list in one step
    /// instead of being added one by one.
    /// </summary>
    private const int BurstReplaceThreshold = 200;

    private const string LogFilePattern = "service-*.log";

    private readonly string _logDirectory;
    private readonly LogLineCollection _lines = [];
    private PollingDriver? _polling;

    // Reader state. Touched only inside ReadUpdate, which runs one at a time
    // (guarded by _busy), on a thread-pool thread.
    private string? _openPath;
    private long _position;
    private LogEntryLevel _carryLevel = LogEntryLevel.Information;
    private string? _lastLoggedProblem;

    // Touched on the UI thread only.
    private bool _olderOmitted;

    private int _busy;

    [ObservableProperty]
    private string? _currentFile;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private bool _hasProblem;

    [ObservableProperty]
    private string _problemMessage = string.Empty;

    /// <summary>Result of the last Copy / Open folder action; empty otherwise.</summary>
    [ObservableProperty]
    private string _notice = string.Empty;

    public LogViewModel()
        : this(DefaultLogDirectory)
    {
    }

    internal LogViewModel(string logDirectory)
    {
        _logDirectory = logDirectory;
    }

    public static string DefaultLogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "otak-kvm",
        "logs");

    public string LogDirectory => _logDirectory;

    public ObservableCollection<LogLine> Lines => _lines;

    /// <summary>
    /// What the page shows: which file, how far back, how often it updates and
    /// where the App's own errors go.
    /// </summary>
    public string Description
    {
        get
        {
            // Until the first read succeeds the newest file is not known yet.
            var source = CurrentFile ?? $"{Path.Combine(_logDirectory, LogFilePattern)} の最新ファイル";
            var appLog = Path.Combine(AppErrorLog.Directory, "app-*.log");
            return $"サービスのログ（{source}）の末尾 {MaxLines:N0} 行までを表示し、"
                + $"このページを開いている間は {RefreshInterval.TotalSeconds:0} 秒ごとに更新します。"
                + $"このアプリ自体のエラーは {appLog} に記録されます。";
        }
    }

    partial void OnCurrentFileChanged(string? value) => OnPropertyChanged(nameof(Description));

    public void StartAutoRefresh()
    {
        _polling ??= new PollingDriver(RefreshInterval, RefreshAsync);
        _polling.Start();
    }

    public void StopAutoRefresh()
    {
        _polling?.Stop();
        Notice = string.Empty;
    }

    /// <summary>
    /// Reads whatever was appended to the newest log file since the last call
    /// (or its tail on the first call, after a file switch or after the file
    /// shrank) and updates <see cref="Lines"/>. Overlapping calls are dropped.
    /// </summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            // File I/O stays off the UI thread; the result is applied back on it.
            var update = await Task.Run(ReadUpdate);
            Apply(update);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    [RelayCommand]
    private void CopyAll()
    {
        if (_lines.Count == 0)
        {
            Notice = "コピーする行がありません。";
            return;
        }

        var text = string.Join(Environment.NewLine, _lines.Select(l => l.Text));
        try
        {
            Clipboard.SetText(text);
            Notice = $"{_lines.Count:N0} 行をコピーしました。";
        }
        catch (Exception ex)
        {
            // Usually another app holds the clipboard; the entry is not logged, only the failure.
            AppErrorLog.Write("LogViewModel.CopyAll", ex);
            Notice = "コピーできませんでした。他のアプリがクリップボードを使用中の可能性があります。";
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (!Directory.Exists(_logDirectory))
        {
            Notice = $"ログ フォルダーが見つかりません: {_logDirectory}";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _logDirectory,
                UseShellExecute = true,
            })?.Dispose();
            Notice = string.Empty;
        }
        catch (Exception ex)
        {
            AppErrorLog.Write("LogViewModel.OpenFolder", ex);
            Notice = $"フォルダーを開けませんでした: {_logDirectory}";
        }
    }

    // ---- applying a read result (UI thread) --------------------------------

    private void Apply(LogUpdate update)
    {
        if (update.Problem is { } problem)
        {
            if (update.ClearLines)
            {
                _lines.Clear();
                _olderOmitted = false;
                CurrentFile = null;
            }

            ProblemMessage = problem;
            HasProblem = true;
            UpdateStatus();
            return;
        }

        HasProblem = false;
        ProblemMessage = string.Empty;
        CurrentFile = update.Path;

        if (update.Reset)
        {
            _lines.ReplaceAll(update.Lines);
            _olderOmitted = update.OlderOmitted;
        }
        else if (update.Lines.Count >= BurstReplaceThreshold)
        {
            var merged = _lines.Concat(update.Lines).ToList();
            var skip = Math.Max(0, merged.Count - MaxLines);
            _olderOmitted |= skip > 0;
            _lines.ReplaceAll(merged.Skip(skip));
        }
        else
        {
            foreach (var line in update.Lines)
            {
                _lines.Add(line);
            }

            while (_lines.Count > MaxLines)
            {
                _lines.RemoveAt(0);
                _olderOmitted = true;
            }
        }

        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_lines.Count == 0)
        {
            Status = HasProblem ? string.Empty : "表示できる行はまだありません。";
            return;
        }

        var text = $"{_lines.Count:N0} 行を表示中";
        if (_olderOmitted)
        {
            text += "（古い行は省略）";
        }

        if (HasProblem)
        {
            text += "・最新ではありません";
        }

        Status = text;
    }

    // ---- reading (thread pool) ---------------------------------------------

    private LogUpdate ReadUpdate()
    {
        var path = _openPath;
        try
        {
            path = FindNewestLog(_logDirectory);
            if (path is null)
            {
                ResetReader();
                return LogUpdate.Failed(NotFoundMessage(Path.Combine(_logDirectory, LogFilePattern)), clearLines: true);
            }

            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var restart = !string.Equals(path, _openPath, StringComparison.OrdinalIgnoreCase)
                || length < _position
                || length - _position > TailBytes;

            var chunk = restart
                ? ReadTail(stream, TailBytes)
                : ReadFrom(stream, _position, length);
            if (restart)
            {
                _carryLevel = LogEntryLevel.Information;
            }

            var lines = Classify(chunk.Lines, ref _carryLevel);
            var olderOmitted = restart && chunk.OlderOmitted;
            if (restart && lines.Count > MaxLines)
            {
                lines = lines.GetRange(lines.Count - MaxLines, MaxLines);
                olderOmitted = true;
            }

            _openPath = path;
            _position = chunk.NextPosition;
            _lastLoggedProblem = null;
            return new LogUpdate(path, restart, lines, olderOmitted, null, false);
        }
        catch (UnauthorizedAccessException)
        {
            ResetReader();
            return LogUpdate.Failed(AccessDeniedMessage(path ?? _logDirectory), clearLines: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            ResetReader();
            return LogUpdate.Failed(NotFoundMessage(path ?? Path.Combine(_logDirectory, LogFilePattern)), clearLines: true);
        }
        catch (Exception ex)
        {
            // Rotation or sharing races and the like. Keep what is shown (the page
            // marks it as not current) and try again on the next tick.
            var message = ReadFailedMessage(path ?? _logDirectory);
            if (_lastLoggedProblem != message)
            {
                _lastLoggedProblem = message;
                AppErrorLog.Write("LogViewModel.Refresh", ex);
            }

            return LogUpdate.Failed(message, clearLines: false);
        }
    }

    private void ResetReader()
    {
        _openPath = null;
        _position = 0;
        _carryLevel = LogEntryLevel.Information;
    }

    private sealed record LogUpdate(
        string? Path,
        bool Reset,
        List<LogLine> Lines,
        bool OlderOmitted,
        string? Problem,
        bool ClearLines)
    {
        public static LogUpdate Failed(string problem, bool clearLines) =>
            new(null, false, [], false, problem, clearLines);
    }

    // ---- messages ----------------------------------------------------------

    internal static string NotFoundMessage(string path) =>
        $"ログ ファイルが見つかりません: {path}（サービスがまだ一度も起動していない可能性があります）";

    internal static string AccessDeniedMessage(string path) =>
        $"ログ ファイルを読み取る権限がありません: {path}";

    internal static string ReadFailedMessage(string path) =>
        $"ログ ファイルを読み取れませんでした: {path}（表示は最新ではありません。自動的に再試行します）";

    // ---- pure parts --------------------------------------------------------

    /// <summary>Whole lines read from a byte range, and where the next read must start.</summary>
    /// <param name="Lines">Complete, non-empty lines in file order.</param>
    /// <param name="NextPosition">Byte offset just past the last newline consumed.</param>
    /// <param name="OlderOmitted">True when the file has content before the first returned line.</param>
    internal readonly record struct LogChunk(List<string> Lines, long NextPosition, bool OlderOmitted);

    /// <summary>
    /// The newest complete lines of a file: the last <paramref name="maxBytes"/>
    /// bytes, minus the partial line the cut may start in the middle of.
    /// </summary>
    internal static LogChunk ReadTail(Stream stream, int maxBytes)
    {
        var length = stream.Length;
        var start = Math.Max(0L, length - maxBytes);
        var chunk = ReadWholeLines(stream, start, length, alignToLineStart: start > 0);
        return chunk with { OlderOmitted = start > 0 };
    }

    /// <summary>
    /// The complete lines appended since <paramref name="position"/> (a line start
    /// returned by an earlier read). A final line still being written is left for
    /// the next read.
    /// </summary>
    internal static LogChunk ReadFrom(Stream stream, long position, long length) =>
        ReadWholeLines(stream, position, length, alignToLineStart: false);

    private static LogChunk ReadWholeLines(Stream stream, long from, long to, bool alignToLineStart)
    {
        // When the range starts mid-file, also read the byte before it: if that is
        // a newline the first line is whole, otherwise it is a partial line to drop.
        var readFrom = alignToLineStart ? from - 1 : from;
        var wanted = to - readFrom;
        if (wanted <= 0)
        {
            return new LogChunk([], from, false);
        }

        var buffer = new byte[checked((int)wanted)];
        stream.Position = readFrom;
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0)
            {
                break; // the file shrank while reading; the next tick notices and restarts
            }

            read += n;
        }

        var data = buffer.AsSpan(0, read);
        var begin = 0;
        if (alignToLineStart && data.Length > 0)
        {
            // A '\n' byte never occurs inside a UTF-8 multi-byte sequence, so cutting
            // at it cannot split a character.
            var firstNewline = data.IndexOf((byte)'\n');
            begin = firstNewline < 0 ? data.Length : firstNewline + 1;
        }

        var lastNewline = data.LastIndexOf((byte)'\n');
        if (lastNewline < begin)
        {
            return new LogChunk([], readFrom + begin, false);
        }

        var text = Encoding.UTF8.GetString(data.Slice(begin, lastNewline - begin));
        return new LogChunk(SplitLines(text), readFrom + lastNewline + 1, false);
    }

    /// <summary>
    /// Splits text on LF or CRLF into lines, dropping empty ones and cutting
    /// lines longer than <see cref="MaxLineLength"/>.
    /// </summary>
    internal static List<string> SplitLines(string text)
    {
        var result = new List<string>();
        foreach (var raw in text.TrimStart('﻿').Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            result.Add(line.Length > MaxLineLength ? line[..MaxLineLength] + " …（以降省略）" : line);
        }

        return result;
    }

    private static readonly (string Token, LogEntryLevel Level)[] LevelTokens =
    [
        ("[VRB]", LogEntryLevel.Verbose),
        ("[DBG]", LogEntryLevel.Debug),
        ("[INF]", LogEntryLevel.Information),
        ("[WRN]", LogEntryLevel.Warning),
        ("[ERR]", LogEntryLevel.Error),
        ("[FTL]", LogEntryLevel.Fatal),
    ];

    /// <summary>Where, at most, the level token can sit (after the timestamp).</summary>
    private const int LevelSearchWidth = 48;

    /// <summary>
    /// The level token (<c>[INF]</c>, <c>[ERR]</c>, ...) near the start of a
    /// Serilog line, or <see langword="null"/> when there is none (a continuation line).
    /// </summary>
    internal static LogEntryLevel? DetectLevel(string line)
    {
        var head = line.AsSpan(0, Math.Min(line.Length, LevelSearchWidth));
        var bestIndex = int.MaxValue;
        LogEntryLevel? best = null;
        foreach (var (token, level) in LevelTokens)
        {
            var index = head.IndexOf(token, StringComparison.Ordinal);
            if (index >= 0 && index < bestIndex)
            {
                bestIndex = index;
                best = level;
            }
        }

        return best;
    }

    /// <summary>
    /// Pairs each line with its level; a line without a token takes
    /// <paramref name="carry"/>, the level of the entry above it.
    /// </summary>
    internal static List<LogLine> Classify(IReadOnlyList<string> lines, ref LogEntryLevel carry)
    {
        var result = new List<LogLine>(lines.Count);
        foreach (var line in lines)
        {
            if (DetectLevel(line) is { } level)
            {
                carry = level;
            }

            result.Add(new LogLine(line, carry));
        }

        return result;
    }

    /// <summary>
    /// The most recently written <c>service-*.log</c> in <paramref name="directory"/>
    /// (ties broken by name), or <see langword="null"/> when there is none.
    /// Throws when the directory is missing or unreadable.
    /// </summary>
    internal static string? FindNewestLog(string directory)
    {
        string? best = null;
        var bestTime = DateTime.MinValue;
        foreach (var file in Directory.EnumerateFiles(directory, LogFilePattern))
        {
            var time = File.GetLastWriteTimeUtc(file);
            if (best is null
                || time > bestTime
                || (time == bestTime && string.CompareOrdinal(file, best) > 0))
            {
                best = file;
                bestTime = time;
            }
        }

        return best;
    }

    /// <summary>
    /// An <see cref="ObservableCollection{T}"/> that can be replaced in one
    /// notification instead of one per line.
    /// </summary>
    internal sealed class LogLineCollection : ObservableCollection<LogLine>
    {
        public void ReplaceAll(IEnumerable<LogLine> items)
        {
            Items.Clear();
            foreach (var item in items)
            {
                Items.Add(item);
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
