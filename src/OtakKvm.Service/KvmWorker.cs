using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;

namespace OtakKvm.Service;

/// <summary>
/// Placeholder background service. As transport, input HAL, and bridge
/// components come online, this worker will compose them: start mDNS and QUIC
/// listeners, register transports with the <see cref="PacketRouter"/>, and
/// host the named-pipe IPC for the tray app.
/// </summary>
internal sealed class KvmWorker(ILogger<KvmWorker> logger, PacketRouter router) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("otak-kvm service starting (self={SelfId})", router.SelfId);
        router.SelfId = MachineId.FromMachine(
            Environment.MachineName,
            System.Net.NetworkInformation.NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .Select(n => n.GetPhysicalAddress())
                .FirstOrDefault() ?? System.Net.NetworkInformation.PhysicalAddress.None);
        logger.LogInformation("self machine id resolved: {SelfId}", router.SelfId);

        // TODO: wire Transport.Native + Transport.Legacy + Input HAL + Bridge.
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
        }
    }
}
