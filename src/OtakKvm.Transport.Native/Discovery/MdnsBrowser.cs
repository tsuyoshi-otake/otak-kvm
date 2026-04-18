using System.Threading.Channels;
using Makaretu.Dns;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OtakKvm.Transport.Native.Discovery;

/// <summary>
/// Candidate peer observed via multicast DNS advertisement.
/// </summary>
public readonly record struct DiscoveredNativePeer(
    string InstanceName,
    string DisplayName,
    string IdHex,
    int Port,
    IReadOnlyList<string> Addresses);

/// <summary>
/// Browses <c>_otak-kvm._udp.local.</c> announcements and surfaces
/// <see cref="DiscoveredNativePeer"/> entries on a channel. The channel
/// never completes on its own — callers dispose the browser to shut it
/// down.
/// </summary>
public sealed class MdnsBrowser : IDisposable
{
    private readonly ILogger _logger;
    private readonly Channel<DiscoveredNativePeer> _channel;
    private MulticastService? _mdns;
    private ServiceDiscovery? _sd;

    public MdnsBrowser(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _channel = Channel.CreateUnbounded<DiscoveredNativePeer>();
    }

    public ChannelReader<DiscoveredNativePeer> Discovered => _channel.Reader;

    public void Start()
    {
        _mdns = new MulticastService();
        _sd = new ServiceDiscovery(_mdns);

        _sd.ServiceInstanceDiscovered += (_, args) =>
        {
            try
            {
                HandleInstance(args);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "mDNS instance handler failed");
            }
        };

        _mdns.Start();
        _sd.QueryServiceInstances(MdnsAdvertiser.ServiceType);
        _logger.LogInformation("mDNS browser started, querying {Service}", MdnsAdvertiser.ServiceType);
    }

    private void HandleInstance(ServiceInstanceDiscoveryEventArgs args)
    {
        // Service instance names come through as `instance._otak-kvm._udp.local`
        var instanceName = args.ServiceInstanceName?.ToString() ?? string.Empty;
        if (!instanceName.Contains(MdnsAdvertiser.ServiceType, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var txt = args.Message.AdditionalRecords
            .OfType<TXTRecord>()
            .FirstOrDefault();
        var srv = args.Message.AdditionalRecords
            .OfType<SRVRecord>()
            .FirstOrDefault();
        var addresses = args.Message.AdditionalRecords
            .OfType<AddressRecord>()
            .Select(a => a.Address.ToString())
            .ToList();

        if (srv is null || txt is null)
        {
            return;
        }

        var id = ExtractProperty(txt, "id") ?? string.Empty;
        var name = ExtractProperty(txt, "name") ?? instanceName;

        var peer = new DiscoveredNativePeer(
            InstanceName: instanceName,
            DisplayName: name,
            IdHex: id,
            Port: srv.Port,
            Addresses: addresses);

        _ = _channel.Writer.TryWrite(peer);
    }

    private static string? ExtractProperty(TXTRecord txt, string key)
    {
        foreach (var line in txt.Strings)
        {
            if (line.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
            {
                return line[(key.Length + 1)..];
            }
        }

        return null;
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _sd?.Dispose();
        _mdns?.Stop();
        _mdns?.Dispose();
    }
}
