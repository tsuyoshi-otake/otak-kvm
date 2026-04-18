using Makaretu.Dns;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;

namespace OtakKvm.Transport.Native.Discovery;

/// <summary>
/// Announces this host as an <c>_otak-kvm._udp.local.</c> service on the
/// local network using multicast DNS. TXT records include the self machine
/// id (as hex) and display name so receivers can pre-populate the Peers
/// view before any QUIC handshake.
/// </summary>
/// <remarks>
/// PIN pairing (M5-next) will add an X25519 public-key fingerprint as a
/// TXT record so receivers can filter discovered-but-unpaired from
/// trusted-paired peers.
/// </remarks>
public sealed class MdnsAdvertiser : IDisposable
{
    public const string ServiceType = "_otak-kvm._udp.local";

    private readonly ILogger _logger;
    private MulticastService? _mdns;
    private ServiceDiscovery? _sd;

    public MdnsAdvertiser(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Begin announcing. Must be followed by <see cref="Dispose"/> to stop.
    /// </summary>
    public void Start(MachineId selfId, string selfName, ushort port)
    {
        _mdns = new MulticastService();
        _sd = new ServiceDiscovery(_mdns);

        var instanceName = $"{selfName}-{selfId.Value:X8}";
        var profile = new ServiceProfile(instanceName, ServiceType, port)
        {
            HostName = $"{instanceName}.local",
        };
        profile.AddProperty("id", $"{selfId.Value:X8}");
        profile.AddProperty("name", selfName);
        profile.AddProperty("v", "otak-kvm/1");

        _sd.Advertise(profile);
        _mdns.Start();
        _logger.LogInformation(
            "mDNS advertising as {Instance} on UDP port {Port}", instanceName, port);
    }

    public void Dispose()
    {
        _sd?.Dispose();
        _mdns?.Stop();
        _mdns?.Dispose();
    }
}
