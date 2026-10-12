using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service;

/// <summary>
/// This PC's own <see cref="MachineId"/> (#23). It is derived once, with the
/// derivation every earlier version ran on every start (the MAC of the
/// first network adapter that is up and the host name, see
/// <see cref="MachineId.FromMachine"/>), and kept in
/// <c>%ProgramData%\otak-kvm\machine-id.json</c>. A VPN or Hyper-V adapter
/// that later comes first therefore no longer changes the id, which used
/// to put a new id at (0,0) of the layout (<c>MatrixStore.EnsurePeer</c>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>The file holds the id and a SHA-256 of the upper-case
/// host name, never the name. A different host name (a renamed PC, a cloned
/// disk image) derives a new id, so clones do not share one.</description></item>
/// <item><description>A missing file, or one that cannot be read or lacks the
/// id or the host key, derives a new id and replaces the file.</description></item>
/// <item><description>A write goes to <c>machine-id.json.tmp</c>, is flushed
/// to disk and renamed over the file, like matrix.json, and inherits the
/// folder's access rules (<see cref="ProgramDataAcl"/>). When it fails the
/// derived id is used for this run and the next start derives again;
/// nothing is thrown.</description></item>
/// <item><description>Each call logs 9009 SelfIdentity once: Information,
/// Warning when the file could not be read or written.</description></item>
/// </list>
/// The adapters are listed only when an id is derived; a failure to list
/// them is thrown, as it was before.
/// </remarks>
internal static class SelfIdStore
{
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "otak-kvm",
        "machine-id.json");

    /// <summary>The id kept in <see cref="DefaultPath"/> for this host.</summary>
    public static MachineId Resolve(ILogger logger) =>
        Resolve(DefaultPath, Environment.MachineName, NetworkInterface.GetAllNetworkInterfaces, logger);

    /// <param name="adapters">Listed only when an id has to be derived.</param>
    public static MachineId Resolve(
        string path, string hostName, Func<IEnumerable<NetworkInterface>> adapters, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(hostName);
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(logger);

        var hostKey = HostKey(hostName);
        Exception? readError = null;
        string source;
        if (!File.Exists(path))
        {
            source = "NewFile";
        }
        else
        {
            try
            {
                var stored = JsonSerializer.Deserialize<SelfIdDto>(File.ReadAllBytes(path))
                    ?? throw new JsonException("The file holds no id.");
                if (stored.MachineId == 0 || string.IsNullOrEmpty(stored.HostKey))
                {
                    throw new JsonException("The file lacks the id or the host key.");
                }

                if (string.Equals(stored.HostKey, hostKey, StringComparison.OrdinalIgnoreCase))
                {
                    var id = new MachineId(stored.MachineId);
                    Log(logger, id, "Stored", saved: true, path, error: null);
                    return id;
                }

                source = "HostRenamed";
            }
            catch (Exception ex)
            {
                readError = ex;
                source = "Unreadable";
            }
        }

        var derived = Derive(hostName, adapters());
        var saved = TryWrite(path, derived, hostKey, out var writeError);
        Log(logger, derived, source, saved, path, writeError ?? readError);
        return derived;
    }

    /// <summary>
    /// <see cref="MachineId.FromMachine"/> with the MAC of the first adapter
    /// that is up (<see cref="PhysicalAddress.None"/> when none is).
    /// </summary>
    internal static MachineId Derive(string hostName, IEnumerable<NetworkInterface> adapters)
    {
        var mac = adapters
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Select(n => n.GetPhysicalAddress())
            .FirstOrDefault() ?? PhysicalAddress.None;
        return MachineId.FromMachine(hostName, mac);
    }

    /// <summary>Hex SHA-256 of the upper-case host name.</summary>
    internal static string HostKey(string hostName) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hostName.ToUpperInvariant())));

    private static bool TryWrite(string path, MachineId id, string hostKey, out Exception? error)
    {
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new SelfIdDto(id.Value, hostKey));
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
            error = null;
            return true;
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

            error = ex;
            return false;
        }
    }

    private static void Log(ILogger logger, MachineId id, string source, bool saved, string path, Exception? error) =>
        logger.Log(
            source == "Unreadable" || !saved ? LogLevel.Warning : LogLevel.Information,
            KvmLogEvents.SelfIdentity,
            error,
            "This PC's machine id is {MachineId} ({Source}); kept in {Path}: {Saved}",
            id,
            source,
            path,
            saved);

    private sealed record SelfIdDto(uint MachineId, string? HostKey);
}
