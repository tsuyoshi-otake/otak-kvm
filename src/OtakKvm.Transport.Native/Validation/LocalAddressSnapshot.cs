using System.Net;
using System.Net.NetworkInformation;

namespace OtakKvm.Transport.Native.Validation;

/// <summary>
/// The local unicast addresses <see cref="SubnetValidator"/> compares a
/// peer with: enumerated on first use and kept until <see cref="Invalidate"/>,
/// so an inbound connection does not walk every NIC.
/// </summary>
internal sealed class LocalAddressSnapshot
{
    private readonly Func<UnicastIPAddressInformation[]> _enumerate;
    private readonly Lock _gate = new();
    private UnicastIPAddressInformation[]? _current;
    private long _generation;

    public LocalAddressSnapshot(Func<UnicastIPAddressInformation[]> enumerate)
    {
        ArgumentNullException.ThrowIfNull(enumerate);
        _enumerate = enumerate;
    }

    /// <summary>
    /// The addresses of this machine's Up interfaces, loopback left out,
    /// refreshed after Windows reports an address or availability change.
    /// The subscriptions last as long as the process.
    /// </summary>
    public static LocalAddressSnapshot ForThisMachine()
    {
        var snapshot = new LocalAddressSnapshot(EnumerateUpInterfaces);
        NetworkChange.NetworkAddressChanged += (_, _) => snapshot.Invalidate();
        NetworkChange.NetworkAvailabilityChanged += (_, _) => snapshot.Invalidate();
        return snapshot;
    }

    /// <summary>
    /// The cached addresses, or a fresh enumeration when there are none.
    /// Concurrent first callers may each enumerate; that is harmless.
    /// </summary>
    public UnicastIPAddressInformation[] Get()
    {
        var current = Volatile.Read(ref _current);
        if (current is not null)
        {
            return current;
        }

        long generation;
        lock (_gate)
        {
            generation = _generation;
        }

        var fresh = _enumerate();
        lock (_gate)
        {
            // A change reported while enumerating may be missing from
            // `fresh`: use it for this call, and let the next call
            // enumerate again.
            if (_generation == generation)
            {
                _current = fresh;
            }
        }

        return fresh;
    }

    /// <summary>Drops the cached addresses; the next <see cref="Get"/> enumerates.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _generation++;
            _current = null;
        }
    }

    private static UnicastIPAddressInformation[] EnumerateUpInterfaces() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.OperationalStatus == OperationalStatus.Up)
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
            .Where(ua => !IPAddress.IsLoopback(ua.Address))
            .ToArray();
}
