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
    private readonly Func<MulticastService> _createService;
    private MulticastService? _mdns;
    private ServiceDiscovery? _sd;

    public MdnsAdvertiser(ILogger? logger = null)
        : this(logger, static () => new MulticastService())
    {
    }

    /// <param name="createService">Creates the multicast service; tests make it fail.</param>
    internal MdnsAdvertiser(ILogger? logger, Func<MulticastService> createService)
    {
        _logger = logger ?? NullLogger.Instance;
        _createService = createService ?? throw new ArgumentNullException(nameof(createService));
    }

    /// <summary>
    /// Begin announcing. Must be followed by <see cref="Dispose"/> to stop.
    /// </summary>
    /// <returns>
    /// False when mDNS could not start (no usable interface, the socket
    /// refused, ...): the failure is logged, nothing is left running, and
    /// the host goes on without being discoverable (#30). Peers can still
    /// be added by address.
    /// </returns>
    public bool Start(MachineId selfId, string selfName, ushort port)
    {
        var instanceName = $"{selfName}-{selfId.Value:X8}";
        try
        {
            _mdns = _createService();
            _sd = new ServiceDiscovery(_mdns);

            var profile = new ServiceProfile(instanceName, ServiceType, port)
            {
                HostName = $"{instanceName}.local",
            };
            profile.AddProperty("id", $"{selfId.Value:X8}");
            profile.AddProperty("name", selfName);
            profile.AddProperty("v", "otak-kvm/1");

            _sd.Advertise(profile);
            _mdns.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex, "mDNS advertising as {Instance} could not start; this host is not discoverable", instanceName);
            Dispose();
            return false;
        }

        _logger.LogInformation(
            "mDNS advertising as {Instance} on UDP port {Port}", instanceName, port);
        return true;
    }

    public void Dispose()
    {
        var sd = _sd;
        var mdns = _mdns;
        _sd = null;
        _mdns = null;
        try
        {
            sd?.Dispose();
            mdns?.Stop();
        }
        finally
        {
            mdns?.Dispose();
        }
    }
}
