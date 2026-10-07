#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OtakKvm.Bridge;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using OtakKvm.Transport.Legacy.Crypto;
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
    IOtakKvmClock clock,
    ProfileStore profiles,
    MatrixStore matrixStore) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        var uptime = System.Diagnostics.Stopwatch.StartNew();
        router.SelfId = ResolveSelfId();
        var selfName = !string.IsNullOrWhiteSpace(opts.SelfNameOverride)
            ? opts.SelfNameOverride
            : Environment.MachineName;
        logger.LogInformation(
            "otak-kvm starting: self={SelfId} name='{Name}' nativePort={NativePort} legacyPort={LegacyPort}",
            router.SelfId, selfName, opts.NativeListenPort, opts.LegacyListenPort);
        LogDiagnosticsSettings(opts.Diagnostics);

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

        Func<System.Net.IPAddress, bool>? inboundValidator =
            opts.SameSubnetOnly
                ? OtakKvm.Transport.Native.Validation.SubnetValidator.IsSameSubnet
                : null;

        X509Certificate2? nativeCert = null;
        NativeQuicServer? nativeServer = null;
        try
        {
            nativeCert = SelfSignedCertificate.Generate();
            nativeServer = new NativeQuicServer(
                nativeCert, router.SelfId, selfName,
                new IPEndPoint(IPAddress.IPv6Any, opts.NativeListenPort),
                logger,
                pinnedPeers: pinnedPeers,
                pairing: pairing,
                inboundValidator: inboundValidator);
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
                    router.SelfId, selfName, opts.LegacySecurityCode, clock,
                    opts.LegacyCompat, SendKeepAlive: true,
                    InboundIpValidator: inboundValidator);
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

        OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardChannelServer? clipboardServer = null;
        if (!string.IsNullOrWhiteSpace(opts.LegacySecurityCode))
        {
            try
            {
                var clipCtx = new OtakKvm.Transport.Legacy.Clipboard.LegacyPeerLite(
                    router.SelfId, selfName, opts.LegacySecurityCode!, opts.LegacyCompat);
                clipboardServer = new OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardChannelServer(
                    clipCtx, new IPEndPoint(IPAddress.Any, opts.LegacyClipboardPort), logger);
                clipboardServer.Start();
                _ = RunClipboardAcceptLoopAsync(clipboardServer, stoppingToken);
                logger.LogInformation(
                    "Legacy clipboard/file listener up on {Endpoint}",
                    clipboardServer.LocalEndPoint);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to start legacy clipboard listener");
                clipboardServer = null;
            }
        }

        MdnsAdvertiser? mdns = null;
        if (opts.AdvertiseMdns && nativeServer is not null)
        {
            mdns = new MdnsAdvertiser(logger);
            mdns.Start(router.SelfId, selfName, (ushort)opts.NativeListenPort);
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
            var name = p?.GetProperty("displayName").GetString() ?? selfName;
            var inv = localPairing.CreateInvitation(name);
            logger.LogInformation("Pairing invitation created (expires {Expiry:u})", inv.ExpiresAtUtc);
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
                ?? selfName;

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
                ? $"{selfName}-{router.SelfId.Value:X8}"
                : null;
            return Task.FromResult(new ServiceStatusSnapshot(
                SelfId: router.SelfId.Value,
                SelfName: selfName,
                NativeEndpoint: nativeEndpoint,
                LegacyEndpoint: legacyEndpoint,
                MdnsInstance: mdnsInstance,
                CaptureEnabled: localOpts.CaptureInput,
                Peers: peers,
                LegacyCompat: localOpts.LegacyCompat.ToString(),
                LegacySecurityCodeConfigured: !string.IsNullOrWhiteSpace(localOpts.LegacySecurityCode),
                ActiveProfile: profiles.ReadActiveName()));
        });

        // ---- Profile management ----
        ipcServer.RegisterMethod<IReadOnlyList<ProfileSummary>>("listProfiles", (_, _) =>
        {
            var active = profiles.ReadActiveName();
            var list = profiles.ListNames()
                .Select(n =>
                {
                    var body = profiles.Load(n);
                    return new ProfileSummary(
                        Name: n,
                        IsActive: string.Equals(n, active, StringComparison.Ordinal),
                        OutboundPeerCount: body?.OutboundLegacyPeers.Count ?? 0,
                        LegacyCompat: (body?.LegacyCompat ?? OtakKvm.Transport.Legacy.Crypto.MwbCompat.Garage).ToString());
                })
                .ToArray();
            return Task.FromResult<IReadOnlyList<ProfileSummary>>(list);
        });
        ipcServer.RegisterMethod<ProfileBody?>("getProfile", (p, _) =>
        {
            var name = p?.GetProperty("name").GetString() ?? string.Empty;
            var loaded = profiles.Load(name);
            if (loaded is null)
            {
                return Task.FromResult<ProfileBody?>(null);
            }

            return Task.FromResult<ProfileBody?>(ProfileBodyFromOptions(loaded));
        });
        ipcServer.RegisterMethod<bool>("saveProfile", (p, _) =>
        {
            if (p is null)
            {
                return Task.FromResult(false);
            }

            var name = p.Value.GetProperty("name").GetString() ?? string.Empty;
            var body = p.Value.GetProperty("body");
            var opts = OptionsFromProfileBody(body);
            profiles.Save(name, opts);
            logger.LogInformation("Profile '{Name}' saved ({PeerCount} outbound peers)",
                name, opts.OutboundLegacyPeers.Count);
            return Task.FromResult(true);
        });
        ipcServer.RegisterMethod<bool>("deleteProfile", (p, _) =>
        {
            var name = p?.GetProperty("name").GetString() ?? string.Empty;
            var removed = profiles.Delete(name);
            if (removed)
            {
                logger.LogInformation("Profile '{Name}' deleted", name);
            }

            return Task.FromResult(removed);
        });
        ipcServer.RegisterMethod<bool>("restartService", (_, _) =>
        {
            logger.LogInformation("restartService requested via IPC — exiting with code 1");
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                Environment.Exit(1);
            });
            return Task.FromResult(true);
        });
        ipcServer.RegisterMethod<bool>("setActiveProfile", (p, _) =>
        {
            string? name = null;
            if (p is not null && p.Value.TryGetProperty("name", out var nameProp)
                && nameProp.ValueKind != System.Text.Json.JsonValueKind.Null)
            {
                name = nameProp.GetString();
            }

            try
            {
                profiles.SetActive(name);
                logger.LogInformation(
                    "Active profile set to {Name}. Restart the service to apply.", name ?? "(none)");
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to set active profile to {Name}", name);
                return Task.FromResult(false);
            }
        });

        ipcServer.RegisterMethod<MatrixSnapshot>("getMatrix", (_, _) =>
        {
            var current = matrixStore.Current;
            var slots = current.Slots
                .OrderBy(kvp => kvp.Key.Y).ThenBy(kvp => kvp.Key.X)
                .Select(kvp =>
                {
                    var id = kvp.Value;
                    var isSelf = id == router.SelfId;
                    var displayName = isSelf
                        ? selfName
                        : router.Peers.FirstOrDefault(p => p.Id == id)?.DisplayName
                            ?? matrixStore.NameOf(id)
                            ?? $"0x{id.Value:X8}";
                    return new MatrixSlot(kvp.Key.X, kvp.Key.Y, id.Value, displayName, isSelf);
                })
                .ToArray();
            return Task.FromResult(new MatrixSnapshot(current.Width, current.Height, slots));
        });
        ipcServer.RegisterMethod<bool>("saveMatrix", (p, _) =>
        {
            if (p is null || !p.Value.TryGetProperty("layout", out var layoutProp))
            {
                return Task.FromResult(false);
            }

            var width = layoutProp.GetProperty("Width").GetInt32();
            var height = layoutProp.GetProperty("Height").GetInt32();
            var builder = System.Collections.Immutable.ImmutableDictionary
                .CreateBuilder<(int, int), MachineId>();
            if (layoutProp.TryGetProperty("Slots", out var slotsProp))
            {
                foreach (var s in slotsProp.EnumerateArray())
                {
                    var x = s.GetProperty("X").GetInt32();
                    var y = s.GetProperty("Y").GetInt32();
                    var idValue = s.GetProperty("MachineId").GetUInt32();
                    builder[(x, y)] = new MachineId(idValue);
                }
            }

            matrixStore.Save(new MachineMatrix(width, height, builder.ToImmutable()));
            logger.LogInformation(
                "Matrix saved ({Width}x{Height}, {Count} slots)", width, height, builder.Count);
            return Task.FromResult(true);
        });
        ipcServer.RegisterMethod<bool>("switchActiveMachine", (p, _) =>
        {
            // Phase A: no live switcher yet (wired when CaptureInput=true in
            // a follow-up). Accept the request but treat as informational.
            var id = p?.GetProperty("machineId").GetUInt32() ?? 0;
            logger.LogInformation(
                KvmLogEvents.IpcSwitchRequested,
                "switchActiveMachine requested for {Target}; accepted but not acted on (no switcher is bound to IPC)",
                new MachineId(id));
            return Task.FromResult(true);
        });
        ipcServer.RegisterMethod<bool>("uploadFile", async (p, innerCt) =>
        {
            if (p is null || string.IsNullOrWhiteSpace(opts.LegacySecurityCode))
            {
                return false;
            }

            var host = p.Value.GetProperty("host").GetString()
                ?? throw new ArgumentException("host");
            var port = p.Value.TryGetProperty("port", out var portProp)
                ? portProp.GetInt32()
                : opts.LegacyClipboardPort;
            var path = p.Value.GetProperty("path").GetString()
                ?? throw new ArgumentException("path");

            var bytes = await File.ReadAllBytesAsync(path, innerCt).ConfigureAwait(false);
            var name = Path.GetFileName(path);
            var header = new OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardHeader(
                bytes.Length, $"file:{name}");

            var ctx = new OtakKvm.Transport.Legacy.Clipboard.LegacyPeerLite(
                router.SelfId, selfName, opts.LegacySecurityCode!, opts.LegacyCompat);
            var client = new OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardChannelClient(ctx, logger);

            var endpoint = new IPEndPoint(await ResolveHostAsync(host).ConfigureAwait(false), port);
            await client.SendAsync(endpoint, header, bytes, push: false, innerCt).ConfigureAwait(false);
            logger.LogInformation(
                "Uploaded {Bytes} bytes to {Endpoint} as '{Name}'", bytes.Length, endpoint, name);
            return true;
        });

        ipcServer.Start();
        logger.LogInformation("IPC server listening on pipe \\\\.\\pipe\\{Pipe}",
            OtakKvmIpcConstants.PipeName);

        // ---- Outbound legacy reconnectors ----
        var reconnectors = new List<LegacyReconnector>();
        if (opts.OutboundLegacyPeers.Count > 0)
        {
            foreach (var entry in opts.OutboundLegacyPeers)
            {
                if (string.IsNullOrWhiteSpace(entry.Host))
                {
                    continue;
                }

                var peerCode = !string.IsNullOrWhiteSpace(entry.SecurityCode)
                    ? entry.SecurityCode
                    : opts.LegacySecurityCode;
                if (string.IsNullOrWhiteSpace(peerCode))
                {
                    logger.LogWarning(
                        "Skipping outbound legacy peer {Host}:{Port} — no SecurityCode set (per-peer or top-level)",
                        entry.Host, entry.Port);
                    continue;
                }

                var candidates = BuildLegacyCandidates(entry, opts.LegacyCompat);
                var peerCodeLocal = peerCode!;   // capture non-null for the closure
                LegacyPeerContext BuildContext(MwbCompat compat) =>
                    new(router.SelfId, selfName, peerCodeLocal, clock,
                        compat, SendKeepAlive: true);

                var reconnector = new LegacyReconnector(
                    entry.Host, candidates, BuildContext,
                    async (peer, _) =>
                    {
                        try
                        {
                            // Owned by the reconnector, which disposes it
                            // after the drop.
                            bridge.AttachPeer(peer);
                            EnsurePeerInMatrix(peer);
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
                    "Legacy reconnector started for {Host} ({Count} candidate(s))",
                    entry.Host, candidates.Count);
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
        engine.EdgeDetector.BlockAtCorners = opts.BlockAtCorners;
        Task? captureDrain = null;

        // MachineSwitcher: wire regardless of CaptureInput so the hotkey
        // / matrix settings are ready when capture is later enabled via
        // profile switch.
        var ownership = new OtakKvm.Input.State.CursorOwnership(router.SelfId);
        var easyMouse = new OtakKvm.Input.State.EasyMouseState(
            engine.Modifiers, opts.EasyMouseMode);
        var switcher = new OtakKvm.Input.Switching.MachineSwitcher(
            ownership,
            () => matrixStore.Current,
            sendRemote: evt => _ = router.DispatchLocalAsync(evt, stoppingToken),
            parkLocalCursor: pos => OtakKvm.Input.Switching.CursorParker.SetCursorPosPx(pos.x, pos.y),
            logger: logger,
            easyMouse: easyMouse,
            isReachable: router.HasPeer);
        switcher.HideCursorWhenRemote = opts.HideCursorWhenRemote;
        engine.AttachSwitcher(switcher);
        engine.AttachOwnership(ownership);

        var sessionLoss = new SessionLossHandler(
            id => switcher.ReturnLocalIfUnreachable(id, OtakKvm.Input.Switching.SwitchTrigger.SessionLoss),
            () => router.Peers,
            EnsurePeerInMatrix,
            logger);
        bridge.PeerDetached += sessionLoss.OnPeerDetached;
        router.DeliverLocal = (_, evt) => RemoteInputDelivery.Deliver(evt, router.SelfId, engine.Inject);

        OtakKvm.Input.Switching.ScreenSaverGuard? screenSaverGuard = null;
        if (opts.BlockScreenSaverOnOtherMachines)
        {
            screenSaverGuard = new OtakKvm.Input.Switching.ScreenSaverGuard(
                ownership,
                send: evt => router.DispatchLocalAsync(evt, stoppingToken).AsTask(),
                logger);
            screenSaverGuard.Start();
            logger.LogInformation("Screen-saver guard enabled (30s nudges)");
        }
        engine.HotkeyFired += action =>
        {
            // Action is an enum name; the key combination itself is never logged.
            logger.LogInformation(KvmLogEvents.HotkeyFired, "Hotkey fired: {Action}", action);
            switch (action)
            {
                case OtakKvm.Input.Hotkeys.HotkeyAction.SwitchToMachine1:
                    switcher.SwitchToIndex(0); break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.SwitchToMachine2:
                    switcher.SwitchToIndex(1); break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.SwitchToMachine3:
                    switcher.SwitchToIndex(2); break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.SwitchToMachine4:
                    switcher.SwitchToIndex(3); break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.ToggleAllPcMode:
                    switcher.ToggleAllPcMode(); break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.ToggleEasyMouse:
                    var mode = easyMouse.Toggle();
                    logger.LogInformation("EasyMouse toggled → {Mode}", mode);
                    break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.LockThisMachine:
                    OtakKvm.Input.Switching.WorkstationLock.Lock();
                    break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.ReconnectAll:
                    foreach (var r in reconnectors) r.NotifyNetworkResume();
                    logger.LogInformation("Reconnect-all requested via hotkey");
                    break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.SendCad:
                    foreach (var evt in OtakKvm.Input.Injection.SecureAttentionSequence.Build(router.SelfId))
                    {
                        _ = router.DispatchLocalAsync(evt, stoppingToken);
                    }
                    logger.LogInformation("CAD sequence dispatched to peers");
                    break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.ScreenCapture:
                    _ = ipcServer.NotifyAsync("hotkeyFired", new { action = action.ToString() });
                    break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.ShowSettings:
                case OtakKvm.Input.Hotkeys.HotkeyAction.ExitApp:
                    _ = ipcServer.NotifyAsync("hotkeyFired", new { action = action.ToString() });
                    logger.LogInformation("Hotkey {Action} pushed to App", action);
                    break;
                default:
                    break;
            }
        };

        // Periodic health snapshot (EventId 9001) plus the duplicate-session
        // warning (9004). Observes only; started after every piece it reads exists.
        HealthReporter? healthReporter = null;
        if (opts.Diagnostics.HealthInterval is { } healthInterval)
        {
            healthReporter = new HealthReporter(
                () => HealthSnapshot.Collect(
                    router,
                    ownership.ActiveMachine,
                    matrixStore.Current,
                    matrixStore.NameOf,
                    switcher.CommittedSwitches,
                    switcher.RefusedAttempts,
                    uptime.Elapsed),
                logger,
                healthInterval,
                beforeSnapshot: () =>
                {
                    router.FlushSuppressedLogs();
                    switcher.FlushSuppressedLogs();
                });
            healthReporter.Start();
        }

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

        if (healthReporter is not null)
        {
            await healthReporter.DisposeAsync().ConfigureAwait(false);
        }

        // Stop injecting and reacting to drops before the engine and the
        // sessions are torn down underneath these callbacks.
        router.DeliverLocal = null;
        bridge.PeerDetached -= sessionLoss.OnPeerDetached;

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

        if (clipboardServer is not null)
        {
            await clipboardServer.DisposeAsync().ConfigureAwait(false);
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

        if (screenSaverGuard is not null)
        {
            await screenSaverGuard.DisposeAsync().ConfigureAwait(false);
        }

        nativeCert?.Dispose();
    }

    /// <summary>
    /// Build the list of (port, compat) pairs to probe for a given outbound
    /// peer. The first entry is the user's declared port + compat; if the
    /// user left compat blank, the opposite variant is tried at the same
    /// port too. When the port is one of MWB's two well-known defaults we
    /// also probe the other default — covers the common case where a user
    /// types in a host and expects us to figure the rest out.
    /// </summary>
    private static IReadOnlyList<LegacyConnectionCandidate> BuildLegacyCandidates(
        LegacyOutboundPeer entry, MwbCompat defaultCompat)
    {
        const int GarageDefaultPort = 15101;
        const int PowerToysDefaultPort = 15100;

        var preferredCompat = entry.Compat ?? defaultCompat;
        var oppositeCompat = preferredCompat == MwbCompat.Garage
            ? MwbCompat.PowerToys
            : MwbCompat.Garage;

        var ports = new List<int> { entry.Port };
        var wellKnown = new[] { GarageDefaultPort, PowerToysDefaultPort };
        if (wellKnown.Contains(entry.Port))
        {
            foreach (var alt in wellKnown)
            {
                if (alt != entry.Port)
                {
                    ports.Add(alt);
                }
            }
        }

        var compatsToTry = entry.Compat is null
            ? new[] { preferredCompat, oppositeCompat }
            : new[] { preferredCompat };

        // Dedup (port, compat) pairs while preserving insertion order so
        // the user-declared combo stays first.
        var seen = new HashSet<LegacyConnectionCandidate>();
        var list = new List<LegacyConnectionCandidate>();
        foreach (var port in ports)
        {
            foreach (var compat in compatsToTry)
            {
                var cand = new LegacyConnectionCandidate(port, compat);
                if (seen.Add(cand))
                {
                    list.Add(cand);
                }
            }
        }

        return list;
    }

    private static async Task<IPAddress> ResolveHostAsync(string host)
    {
        if (IPAddress.TryParse(host, out var ip))
        {
            return ip;
        }

        var addresses = await System.Net.Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
        return addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            ?? addresses.First();
    }

    private async Task RunClipboardAcceptLoopAsync(
        OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardChannelServer server,
        CancellationToken ct)
    {
        var downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads", "otak-kvm");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var transfer = await server.AcceptOneAsync(ct).ConfigureAwait(false);
                var label = transfer.Header.Label ?? string.Empty;

                if (label.StartsWith("file:", StringComparison.Ordinal))
                {
                    var fileName = Path.GetFileName(label.Substring(5));
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        logger.LogWarning(
                            "Clipboard file transfer from {Peer} had empty name; dropped",
                            transfer.PeerName);
                        continue;
                    }

                    Directory.CreateDirectory(downloadsDir);
                    var path = Path.Combine(downloadsDir, fileName);
                    await File.WriteAllBytesAsync(path, transfer.Payload, ct).ConfigureAwait(false);
                    logger.LogInformation(
                        "Received file from {Peer}: {Path} ({Bytes} bytes)",
                        transfer.PeerName, path, transfer.Payload.Length);
                }
                else
                {
                    logger.LogInformation(
                        "Received clipboard from {Peer}: label='{Label}' {Bytes} bytes (system-clipboard wiring pending)",
                        transfer.PeerName, label, transfer.Payload.Length);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Clipboard accept loop: one transfer failed");
            }
        }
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
                    // Inbound sessions have no other owner: the bridge
                    // disposes them once they leave the router.
                    bridge.AttachPeer(peer, disposeOnDetach: true);
                    EnsurePeerInMatrix(peer);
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

    /// <summary>
    /// Auto-populate the machine matrix so edge-cross works out of the box.
    /// Placement rules live in <see cref="MatrixStore.EnsurePeer"/>; MWB
    /// peers get a fresh MachineId every handshake, so the store matches
    /// them by display name and recycles slots of dead, nameless ids
    /// instead of piling up ghosts.
    /// </summary>
    private void EnsurePeerInMatrix(IPeer peer)
    {
        var placement = matrixStore.EnsurePeer(router.SelfId, peer.Id, peer.DisplayName, router.HasPeer);
        var level = placement.Kind switch
        {
            PeerPlacementKind.Ignored or PeerPlacementKind.AlreadyPresent => LogLevel.Debug,
            PeerPlacementKind.NoRoom => LogLevel.Warning,
            _ => LogLevel.Information,
        };
        logger.Log(
            level,
            KvmLogEvents.MatrixPlacement,
            "Matrix placement for {PeerId} '{Name}': {Placement} slot=({SlotX},{SlotY}) replaced={Replaced}",
            peer.Id,
            peer.DisplayName,
            placement.Kind,
            placement.X,
            placement.Y,
            placement.Replaced);
    }

    /// <summary>
    /// One line at startup stating what the diagnostics settings resolved to,
    /// so a log reader knows whether a missing file is configuration.
    /// </summary>
    private void LogDiagnosticsSettings(DiagnosticsOptions diagnostics)
    {
        logger.Log(
            diagnostics.MinimumLevelIsValid ? LogLevel.Information : LogLevel.Warning,
            KvmLogEvents.DiagnosticsConfigured,
            "Diagnostics: enabled={Enabled} directory={Directory} minimumLevel={MinimumLevel} minimumLevelValid={MinimumLevelValid} "
            + "healthIntervalSeconds={HealthIntervalSeconds} retainedFileCount={RetainedFileCount} maxFileSizeMegabytes={MaxFileSizeMegabytes}",
            diagnostics.Enabled,
            DiagnosticsLogging.DefaultLogDirectory,
            diagnostics.EffectiveMinimumLevel,
            diagnostics.MinimumLevelIsValid,
            diagnostics.HealthIntervalSeconds,
            diagnostics.RetainedFileCount,
            diagnostics.MaxFileSizeMegabytes);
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

    private static ProfileBody ProfileBodyFromOptions(OtakKvmOptions opts) =>
        new(
            LegacySecurityCode: opts.LegacySecurityCode,
            LegacyCompat: opts.LegacyCompat.ToString(),
            LegacyListenPort: opts.LegacyListenPort,
            NativeListenPort: opts.NativeListenPort,
            CaptureInput: opts.CaptureInput,
            AdvertiseMdns: opts.AdvertiseMdns,
            SelfNameOverride: opts.SelfNameOverride,
            OutboundLegacyPeers: [.. opts.OutboundLegacyPeers
                .Select(e => new ProfileOutboundPeer(
                    Host: e.Host,
                    Port: e.Port,
                    Compat: e.Compat?.ToString(),
                    SecurityCode: e.SecurityCode,
                    DisplayName: e.DisplayName))],
            IpMappings: opts.IpMappings);

    private static OtakKvmOptions OptionsFromProfileBody(System.Text.Json.JsonElement body)
    {
        static string? StrOrNull(System.Text.Json.JsonElement e, string prop) =>
            e.TryGetProperty(prop, out var v)
                && v.ValueKind is not System.Text.Json.JsonValueKind.Null
                ? v.GetString()
                : null;
        static int IntOr(System.Text.Json.JsonElement e, string prop, int fallback) =>
            e.TryGetProperty(prop, out var v)
                && v.ValueKind is System.Text.Json.JsonValueKind.Number
                ? v.GetInt32()
                : fallback;
        static bool BoolOr(System.Text.Json.JsonElement e, string prop, bool fallback) =>
            e.TryGetProperty(prop, out var v)
                && v.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                ? v.GetBoolean()
                : fallback;
        static OtakKvm.Transport.Legacy.Crypto.MwbCompat CompatOrDefault(string? raw) =>
            raw is not null
                && Enum.TryParse<OtakKvm.Transport.Legacy.Crypto.MwbCompat>(raw, true, out var parsed)
                ? parsed
                : OtakKvm.Transport.Legacy.Crypto.MwbCompat.Garage;

        var opts = new OtakKvmOptions
        {
            LegacySecurityCode = StrOrNull(body, "LegacySecurityCode"),
            LegacyCompat = CompatOrDefault(StrOrNull(body, "LegacyCompat")),
            LegacyListenPort = IntOr(body, "LegacyListenPort", 15101),
            NativeListenPort = IntOr(body, "NativeListenPort", 15201),
            CaptureInput = BoolOr(body, "CaptureInput", false),
            AdvertiseMdns = BoolOr(body, "AdvertiseMdns", true),
            SelfNameOverride = StrOrNull(body, "SelfNameOverride"),
        };

        if (body.TryGetProperty("IpMappings", out var mappings)
            && mappings.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var prop in mappings.EnumerateObject())
            {
                if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    opts.IpMappings[prop.Name] = prop.Value.GetString() ?? string.Empty;
                }
            }
        }

        if (body.TryGetProperty("OutboundLegacyPeers", out var peers)
            && peers.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var entry in peers.EnumerateArray())
            {
                var host = StrOrNull(entry, "Host");
                if (string.IsNullOrWhiteSpace(host))
                {
                    continue;
                }

                opts.OutboundLegacyPeers.Add(new LegacyOutboundPeer
                {
                    Host = host,
                    Port = IntOr(entry, "Port", 15101),
                    Compat = StrOrNull(entry, "Compat") is { } c
                        ? CompatOrDefault(c)
                        : null,
                    SecurityCode = StrOrNull(entry, "SecurityCode"),
                    DisplayName = StrOrNull(entry, "DisplayName"),
                });
            }
        }

        return opts;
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
