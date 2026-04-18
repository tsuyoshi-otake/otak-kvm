#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OtakKvm.Bridge;
using OtakKvm.Core;
using OtakKvm.Input;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Discovery;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;

namespace OtakKvm.Service;

/// <summary>
/// Composes every long-lived moving part of otak-kvm:
///
/// <list type="bullet">
/// <item><description><see cref="NativeQuicServer"/> on configurable UDP port.</description></item>
/// <item><description><see cref="LegacyTcpServer"/> on configurable TCP port (MWB-compatible).</description></item>
/// <item><description><see cref="MdnsAdvertiser"/> broadcasting this host on <c>_otak-kvm._udp.local.</c></description></item>
/// <item><description><see cref="BridgeService"/> fanning every peer's events through <see cref="PacketRouter"/>.</description></item>
/// <item><description><see cref="InputEngine"/> (opt-in) capturing local hook events and replaying remote events.</description></item>
/// </list>
/// </summary>
internal sealed class KvmWorker(
    ILogger<KvmWorker> logger,
    IOptions<OtakKvmOptions> options,
    PacketRouter router,
    IOtakKvmClock clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        router.SelfId = ResolveSelfId();
        logger.LogInformation(
            "otak-kvm starting: self={SelfId} name='{Name}' nativePort={NativePort} legacyPort={LegacyPort}",
            router.SelfId, Environment.MachineName, opts.NativeListenPort, opts.LegacyListenPort);

        await using var bridge = new BridgeService(router, logger);

        var pinnedPeers = new PeerCertificateStore();
        try
        {
            await pinnedPeers.LoadAsync(stoppingToken).ConfigureAwait(false);
            logger.LogInformation("Loaded {Count} paired peers from {Path}",
                pinnedPeers.Snapshot().Count, pinnedPeers.FilePath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not load paired peers from {Path}", pinnedPeers.FilePath);
        }

        var pairing = new PairingService();

        X509Certificate2? nativeCert = null;
        NativeQuicServer? nativeServer = null;
        try
        {
            nativeCert = SelfSignedCertificate.Generate();
            nativeServer = new NativeQuicServer(
                nativeCert, router.SelfId, Environment.MachineName,
                new IPEndPoint(IPAddress.IPv6Any, opts.NativeListenPort),
                logger,
                pinnedPeers: pinnedPeers,
                pairing: pairing);
            await nativeServer.StartAsync(stoppingToken).ConfigureAwait(false);
            _ = PumpAcceptedAsync(nativeServer.AcceptedPeers, bridge, "native", stoppingToken);
            logger.LogInformation(
                "Native QUIC listener up on {Endpoint}", nativeServer.LocalEndPoint);
        }
        catch (PlatformNotSupportedException ex)
        {
            logger.LogWarning(ex, "QUIC unavailable on this host; native transport disabled");
            nativeCert?.Dispose();
            nativeCert = null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start native QUIC listener");
            nativeCert?.Dispose();
            nativeCert = null;
            nativeServer = null;
        }

        LegacyTcpServer? legacyServer = null;
        if (!string.IsNullOrWhiteSpace(opts.LegacySecurityCode))
        {
            try
            {
                var legacyCtx = new LegacyPeerContext(
                    router.SelfId, Environment.MachineName, opts.LegacySecurityCode, clock);
                legacyServer = new LegacyTcpServer(
                    legacyCtx, new IPEndPoint(IPAddress.Any, opts.LegacyListenPort), logger);
                legacyServer.Start();
                _ = PumpAcceptedAsync(legacyServer.AcceptedPeers, bridge, "legacy", stoppingToken);
                logger.LogInformation(
                    "Legacy MWB listener up on {Endpoint}", legacyServer.LocalEndPoint);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to start legacy MWB listener");
                legacyServer = null;
            }
        }
        else
        {
            logger.LogInformation(
                "OtakKvm:LegacySecurityCode not set — legacy MWB listener disabled.");
        }

        MdnsAdvertiser? mdns = null;
        if (opts.AdvertiseMdns && nativeServer is not null)
        {
            mdns = new MdnsAdvertiser(logger);
            mdns.Start(router.SelfId, Environment.MachineName, (ushort)opts.NativeListenPort);
        }

        // ---- IPC ----
        await using var ipcServer = new NdjsonRpcServer(OtakKvmIpcConstants.PipeName, logger);
        var localNativeServer = nativeServer;
        var localLegacyServer = legacyServer;
        var localMdns = mdns;
        var localOpts = opts;
        var localNativeCert = nativeCert;
        var localPinnedPeers = pinnedPeers;
        var localPairing = pairing;
        ipcServer.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        ipcServer.RegisterMethod<IReadOnlyList<PairedPeerSnapshot>>("listPairedPeers", (_, _) =>
        {
            var snapshot = localPinnedPeers.Snapshot()
                .Select(p => new PairedPeerSnapshot(p.Id, p.Name, p.FingerprintHex, p.PairedAtUnixSeconds))
                .ToArray();
            return Task.FromResult<IReadOnlyList<PairedPeerSnapshot>>(snapshot);
        });
        ipcServer.RegisterMethod<InvitationSnapshot>("beginInvite", (p, _) =>
        {
            var name = p?.GetProperty("displayName").GetString() ?? Environment.MachineName;
            var inv = localPairing.CreateInvitation(name);
            logger.LogInformation("Pairing invitation created (PIN expires {Expiry:u})", inv.ExpiresAtUtc);
            return Task.FromResult(new InvitationSnapshot(inv.Pin, inv.ExpiresAtUtc));
        });
        ipcServer.RegisterMethod<bool>("cancelInvite", (p, _) =>
        {
            var pin = p?.GetProperty("pin").GetString() ?? string.Empty;
            return Task.FromResult(localPairing.Cancel(pin));
        });
        ipcServer.RegisterMethod<JoinResult>("joinPeer", async (p, innerCt) =>
        {
            if (p is null || localNativeCert is null)
            {
                return new JoinResult(false, null, null,
                    "native transport is not initialized");
            }

            var host = p.Value.GetProperty("host").GetString() ?? string.Empty;
            var port = p.Value.GetProperty("port").GetInt32();
            var pin = p.Value.GetProperty("pin").GetString() ?? string.Empty;
            var displayName = p.Value.GetProperty("displayName").GetString()
                ?? Environment.MachineName;

            try
            {
                var outcome = await NativeQuicClient.PairAsync(
                    new IPEndPoint(IPAddress.Parse(host), port),
                    localNativeCert,
                    router.SelfId, displayName,
                    pin,
                    localPinnedPeers,
                    innerCt).ConfigureAwait(false);
                return new JoinResult(
                    outcome.Paired, outcome.RemoteName,
                    outcome.RemoteFingerprintHex, outcome.Reason);
            }
            catch (Exception ex)
            {
                return new JoinResult(false, null, null, $"{ex.GetType().Name}: {ex.Message}");
            }
        });
        ipcServer.RegisterMethod<bool>("removePairedPeer", async (p, innerCt) =>
        {
            var fp = p?.GetProperty("fingerprintHex").GetString() ?? string.Empty;
            var removed = localPinnedPeers.Remove(fp);
            if (removed)
            {
                await localPinnedPeers.SaveAsync(innerCt).ConfigureAwait(false);
            }

            return removed;
        });
        ipcServer.RegisterMethod<ServiceStatusSnapshot>("getState", (_, _) =>
        {
            var peers = router.Peers
                .Select(p => new PeerSnapshot(p.Id.Value, p.DisplayName, p.Kind.ToString(), p.State.ToString()))
                .ToArray();
            var nativeEndpoint = localNativeServer?.LocalEndPoint?.ToString();
            var legacyEndpoint = localLegacyServer?.LocalEndPoint?.ToString();
            var mdnsInstance = localMdns is not null
                ? $"{Environment.MachineName}-{router.SelfId.Value:X8}"
                : null;
            return Task.FromResult(new ServiceStatusSnapshot(
                SelfId: router.SelfId.Value,
                SelfName: Environment.MachineName,
                NativeEndpoint: nativeEndpoint,
                LegacyEndpoint: legacyEndpoint,
                MdnsInstance: mdnsInstance,
                CaptureEnabled: localOpts.CaptureInput,
                Peers: peers));
        });
        ipcServer.Start();
        logger.LogInformation("IPC server listening on pipe \\\\.\\pipe\\{Pipe}",
            OtakKvmIpcConstants.PipeName);

        // ---- Outbound legacy reconnectors ----
        var reconnectors = new List<LegacyReconnector>();
        if (!string.IsNullOrWhiteSpace(opts.LegacySecurityCode)
            && opts.OutboundLegacyPeers.Count > 0)
        {
            foreach (var entry in opts.OutboundLegacyPeers)
            {
                if (string.IsNullOrWhiteSpace(entry.Host))
                {
                    continue;
                }

                var legacyCtx = new LegacyPeerContext(
                    router.SelfId, Environment.MachineName, opts.LegacySecurityCode, clock);
                var reconnector = new LegacyReconnector(
                    entry.Host, entry.Port, legacyCtx,
                    async (peer, _) =>
                    {
                        try
                        {
                            bridge.AttachPeer(peer);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Failed to attach outbound legacy peer {Id}", peer.Id);
                        }
                        await Task.CompletedTask;
                    },
                    logger);
                reconnector.Start();
                reconnectors.Add(reconnector);
                logger.LogInformation(
                    "Legacy reconnector started for {Host}:{Port}", entry.Host, entry.Port);
            }
        }

        void OnPowerModeChanged(object? _, Microsoft.Win32.PowerModeChangedEventArgs args)
        {
            if (args.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                logger.LogInformation(
                    "System resume detected; notifying {Count} reconnector(s)", reconnectors.Count);
                foreach (var r in reconnectors)
                {
                    r.NotifyNetworkResume();
                }
            }
        }

        if (reconnectors.Count > 0)
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        using var engine = new InputEngine(logger);
        Task? captureDrain = null;
        if (opts.CaptureInput)
        {
            engine.Start(router.SelfId);
            captureDrain = Task.Run(
                () => DrainCapturedAsync(engine, stoppingToken),
                CancellationToken.None);
            logger.LogInformation("Input capture enabled");
        }
        else
        {
            logger.LogInformation(
                "Input capture disabled (set OtakKvm:CaptureInput=true to enable).");
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown
        }

        logger.LogInformation("otak-kvm shutting down");

        if (reconnectors.Count > 0)
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }

        foreach (var r in reconnectors)
        {
            await r.DisposeAsync().ConfigureAwait(false);
        }

        mdns?.Dispose();
        if (legacyServer is not null)
        {
            await legacyServer.DisposeAsync().ConfigureAwait(false);
        }

        if (nativeServer is not null)
        {
            await nativeServer.DisposeAsync().ConfigureAwait(false);
        }

        if (captureDrain is not null)
        {
            try { await captureDrain.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        nativeCert?.Dispose();
    }

    private async Task PumpAcceptedAsync<TPeer>(
        System.Threading.Channels.ChannelReader<TPeer> reader,
        BridgeService bridge,
        string kind,
        CancellationToken ct)
        where TPeer : IPeer
    {
        try
        {
            await foreach (var peer in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    bridge.AttachPeer(peer);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to attach {Kind} peer {Id}", kind, peer.Id);
                    await peer.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task DrainCapturedAsync(InputEngine engine, CancellationToken ct)
    {
        try
        {
            await foreach (var evt in engine.Captured.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await router.DispatchLocalAsync(evt, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static MachineId ResolveSelfId()
    {
        var mac = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Select(n => n.GetPhysicalAddress())
            .FirstOrDefault() ?? PhysicalAddress.None;
        return MachineId.FromMachine(Environment.MachineName, mac);
    }
}
