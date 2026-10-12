using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// matrix.json on disk: its JSON format, how it is written, and what happens
/// to a file that cannot be read. <see cref="MatrixStore"/> decides what to
/// write; this class makes sure a write never leaves a half-written file and
/// a bad file is never silently lost (#12).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>A write goes to <c>matrix.json.tmp</c>, is flushed to
/// disk, then renamed over matrix.json (<see cref="File.Move(string, string, bool)"/>
/// with overwrite: a same-volume rename, which also covers the first write
/// when there is no file to replace yet). A failure at any step leaves the
/// previous file as it was; it is logged as 4002 and returned, never
/// thrown.</description></item>
/// <item><description>A file that cannot be read, or is not a valid layout,
/// is copied to <c>matrix.json.&lt;UTC yyyyMMdd-HHmmss&gt;.bak</c> before the
/// Service starts with an empty layout, so the next write cannot destroy
/// it.</description></item>
/// </list>
/// The temporary and backup files inherit the folder's access rules
/// (<see cref="ProgramDataAcl"/>), the same as matrix.json.
/// </remarks>
internal sealed class MatrixFile
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Func<string, Stream> _openTemp;

    /// <param name="openTemp">Opens the temporary file for writing; tests replace it to fail mid-write.</param>
    public MatrixFile(
        string path, ILogger? logger, TimeProvider? time = null, Func<string, Stream>? openTemp = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FilePath = path;
        _logger = logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _openTemp = openTemp ?? (p => new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None));
    }

    public string FilePath { get; }

    private string TempPath => FilePath + ".tmp";

    /// <summary>
    /// The stored layout and names; <see langword="null"/> when there is no
    /// file, or when it could not be read (then it was backed up and 4002
    /// logged).
    /// </summary>
    public StoredMatrix? Load()
    {
        if (!File.Exists(FilePath))
        {
            return null;
        }

        try
        {
            MatrixDto? dto;
            using (var stream = File.OpenRead(FilePath))
            {
                dto = JsonSerializer.Deserialize<MatrixDto>(stream, SerializerOptions);
            }

            if (dto is null)
            {
                throw new JsonException("The file holds no layout.");
            }

            var slots = ImmutableDictionary.CreateBuilder<(int, int), MachineId>();
            var names = ImmutableDictionary.CreateBuilder<MachineId, string>();
            var seen = ImmutableDictionary.CreateBuilder<MachineId, DateTimeOffset>();
            foreach (var s in dto.Slots ?? [])
            {
                if (slots.ContainsKey((s.X, s.Y)))
                {
                    throw new JsonException($"Slot ({s.X},{s.Y}) is listed more than once.");
                }

                var id = new MachineId(s.MachineId);
                slots[(s.X, s.Y)] = id;
                if (!string.IsNullOrWhiteSpace(s.Name))
                {
                    names[id] = s.Name;
                }

                if (s.LastSeen is { } lastSeen)
                {
                    seen[id] = lastSeen;
                }
            }

            // Throws for a slot out of bounds or a machine in two slots.
            return new StoredMatrix(
                new MachineMatrix(dto.Width, dto.Height, slots.ToImmutable()), names.ToImmutable(), seen.ToImmutable());
        }
        catch (Exception ex)
        {
            var backup = TryBackup();
            _logger.LogWarning(
                KvmLogEvents.MatrixFailed,
                ex,
                "Matrix file {Path}: {Operation} failed; a copy was kept as {Backup} and the layout starts empty",
                FilePath,
                "Read",
                backup);
            return null;
        }
    }

    /// <summary>
    /// Replace the file with <paramref name="matrix"/> and the names and
    /// last-seen times of the machines in it. <see langword="false"/> (and
    /// 4002 logged) when it could not be written; the previous file is then
    /// unchanged.
    /// </summary>
    public bool TryWrite(
        MachineMatrix matrix,
        IReadOnlyDictionary<MachineId, string> names,
        IReadOnlyDictionary<MachineId, DateTimeOffset>? lastSeen = null)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        ArgumentNullException.ThrowIfNull(names);
        try
        {
            var dto = new MatrixDto(
                matrix.Width,
                matrix.Height,
                [.. matrix.Slots
                    .OrderBy(kvp => kvp.Key.Y).ThenBy(kvp => kvp.Key.X)
                    .Select(kvp => new SlotDto(
                        kvp.Key.X,
                        kvp.Key.Y,
                        kvp.Value.Value,
                        names.TryGetValue(kvp.Value, out var name) ? name : null,
                        lastSeen is not null && lastSeen.TryGetValue(kvp.Value, out var seen) ? seen : null))]);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, SerializerOptions);
            using (var stream = _openTemp(TempPath))
            {
                stream.Write(bytes);
                if (stream is FileStream file)
                {
                    file.Flush(flushToDisk: true);
                }
                else
                {
                    stream.Flush();
                }
            }

            File.Move(TempPath, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                KvmLogEvents.MatrixFailed,
                ex,
                "Matrix file {Path}: {Operation} failed; the previous file is unchanged",
                FilePath,
                "Write");
            TryDeleteTemp();
            return false;
        }
    }

    private string? TryBackup()
    {
        var backup = $"{FilePath}.{_time.GetUtcNow():yyyyMMdd-HHmmss}.bak";
        try
        {
            File.Copy(FilePath, backup, overwrite: true);
            return backup;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                KvmLogEvents.MatrixFailed,
                ex,
                "Matrix file {Path}: {Operation} failed; the next save replaces the unreadable file",
                FilePath,
                "Backup");
            return null;
        }
    }

    private void TryDeleteTemp()
    {
        try
        {
            File.Delete(TempPath);
        }
        catch (Exception)
        {
            // The next write truncates it anyway.
        }
    }

    private sealed record MatrixDto(int Width, int Height, IReadOnlyList<SlotDto>? Slots);

    // Name and LastSeen are optional so matrix.json files written before
    // they were persisted still load.
    private sealed record SlotDto(int X, int Y, uint MachineId, string? Name = null, DateTimeOffset? LastSeen = null);
}

/// <summary>A layout read back from matrix.json.</summary>
/// <param name="LastSeen">When each machine was last seen connected; machines from older files have no entry.</param>
internal sealed record StoredMatrix(
    MachineMatrix Matrix,
    ImmutableDictionary<MachineId, string> Names,
    ImmutableDictionary<MachineId, DateTimeOffset> LastSeen);
