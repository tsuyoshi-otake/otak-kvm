#pragma warning disable CA2252   // System.Net.Quic preview APIs

using System.Net;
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
using OtakKvm.Service.SessionAgent;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;
using OtakKvm.Transport.Native.Crypto;
using OtakKvm.Transport.Native.Discovery;
using OtakKvm.Transport.Native.Pairing;
using OtakKvm.Transport.Native.Quic;
using OtakKvm.Transport.Native.Session;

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
    MatrixStore matrixStore,
    LegacyEndpointHistory endpointHistory,
    ConfigurationLocks locks,
    AgentCommandLine? agent = null) : BackgroundService
{
    // How long getAgentHealth waits for the hook thread; under the
    // launcher's own 5 s deadline for the whole answer (#15).
    internal static readonly TimeSpan AgentHealthHookTimeout = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        var uptime = System.Diagnostics.Stopwatch.StartNew();
        var agentProcess = AgentProcess.Current();
        router.SelfId = SelfIdStore.Resolve(logger);
        var selfName = !string.IsNullOrWhiteSpace(opts.SelfNameOverride)
            ? opts.SelfNameOverride
            : Environment.MachineName;
        logger.LogInformation(
            "otak-kvm starting: self={SelfId} name='{Name}' nativePort={NativePort} legacyPort={LegacyPort}",
            router.SelfId, selfName, opts.NativeListenPort, opts.LegacyListenPort);
        LogDiagnosticsSettings(opts.Diagnostics);

        await using var bridge = new BridgeService(router, logger);

        // What the tray, getState and the health line show about each link
        // and listener (#14). The listeners and reconnectors below write it.
        var connectionStatus = new ConnectionStatusRegistry(logger: logger);

        // Placement rules live in MatrixStore.EnsurePeer. A peer can come
        // back under another MachineId (a renamed host, or an MWB peer seen
        // by a version before #46, which took the random id of its
        // Handshake), so the store matches by display name and recycles
        // slots of dead, nameless ids instead of piling up ghosts.
        var attachment = new PeerAttachment(
            (peer, disposeOnDetach) => bridge.AttachPeer(peer, disposeOnDetach),
            peer => matrixStore.EnsurePeer(router.SelfId, peer.Id, peer.DisplayName, router.HasPeer),
            logger);

        var pinnedPeers = new PeerCertificateStore();
        try
        {
            var movedAside = await pinnedPeers.LoadAsync(stoppingToken).ConfigureAwait(false);
            if (movedAside is not null)
            {
                logger.LogWarning(
                    "Paired peers file {Path} is not valid JSON; moved it to {MovedTo} and starting with no paired peers",
                    pinnedPeers.FilePath, movedAside);
            }
            else
            {
                logger.LogInformation("Loaded {Count} paired peers from {Path}",
                    pinnedPeers.Snapshot().Count, pinnedPeers.FilePath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The file stays; the first save keeps it as peers.json.bak.
            logger.LogWarning(ex, "Could not load paired peers from {Path}", pinnedPeers.FilePath);
        }

        var pairing = new PairingService();

        Func<System.Net.IPAddress, bool>? inboundValidator =
            opts.SameSubnetOnly
                ? OtakKvm.Transport.Native.Validation.SubnetValidator.IsSameSubnet
                : null;

        X509Certificate2? nativeCert = null;
        NativeQuicServer? nativeServer = null;
        var nativeEndpoint = new IPEndPoint(IPAddress.IPv6Any, opts.NativeListenPort);
        try
        {
            // The persisted key keeps the pin peers hold across restarts (#29).
            nativeCert = NativeIdentity.LoadOrCreate();
            nativeServer = new NativeQuicServer(
                nativeCert, router.SelfId, selfName,
                nativeEndpoint,
                logger,
                pinnedPeers: pinnedPeers,
                pairing: pairing,
                inboundValidator: inboundValidator);
            await nativeServer.StartAsync(stoppingToken).ConfigureAwait(false);
            _ = PumpAcceptedAsync(nativeServer.AcceptedPeers, attachment, stoppingToken);
            logger.LogInformation(
                "Native QUIC listener up on {Endpoint}", nativeServer.LocalEndPoint);
            connectionStatus.ListenerStarted("Native", (nativeServer.LocalEndPoint ?? nativeEndpoint).ToString());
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
            connectionStatus.ListenerFailed("Native", nativeEndpoint.ToString(), ListenerFailure.ErrorCodeOf(ex), ex.Message);
            nativeCert?.Dispose();
            nativeCert = null;
            nativeServer = null;
        }

        // Keeps every inviter this host joined connected (#29); the peers
        // that joined this host dial in instead.
        NativeReconnectorSet? nativeReconnectors = null;
        if (nativeCert is not null)
        {
            var dialCert = nativeCert;
            nativeReconnectors = new NativeReconnectorSet(
                async (pin, endpoint, ct) => await NativeQuicClient.ConnectAsync(
                    endpoint, dialCert, router.SelfId, selfName, logger, ct,
                    pinnedPeers: pinnedPeers,
                    expectedFingerprint: pin.FingerprintHex).ConfigureAwait(false),
                (peer, _) =>
                {
                    // Owned by the reconnector, which disposes it after the
                    // drop; a session the bridge rejects throws back to it.
                    attachment.AttachOutbound(peer);
                    return Task.CompletedTask;
                },
                logger,
                registry: connectionStatus);
        }

        // After a pairing or an unpairing, and at start.
        async Task SyncNativeReconnectorsAsync(CancellationToken ct)
        {
            if (nativeReconnectors is null)
            {
                return;
            }

            try
            {
                await nativeReconnectors.SyncAsync(pinnedPeers.Snapshot(), ct).ConfigureAwait(false);
                logger.LogInformation(
                    "Native reconnectors running for {Count} paired peer(s)", nativeReconnectors.Fingerprints.Count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not update the native reconnectors from the paired peers");
            }
        }

        await SyncNativeReconnectorsAsync(stoppingToken).ConfigureAwait(false);

        LegacyTcpServer? legacyServer = null;

        // One for all MWB sessions: a machine announces what it copied on
        // each of its connections.
        var clipboardPulls = opts.ShareClipboard ? new OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardPulls() : null;

        // The MWB listeners need the shared code and refuse a weak one even
        // when it reached the options without the App (appsettings, env, an
        // edited profile file).
        var sharedCodeUsable = SecurityCodeRules.IsAcceptable(opts.LegacySecurityCode);
        if (sharedCodeUsable)
        {
            var legacyEndpoint = new IPEndPoint(IPAddress.IPv6Any, opts.LegacyListenPort);
            try
            {
                var legacyCtx = new LegacyPeerContext(
                    router.SelfId, selfName, opts.LegacySecurityCode!, clock,
                    opts.LegacyCompat, SendKeepAlive: true,
                    InboundIpValidator: inboundValidator,
                    Liveness: LegacyLivenessFrom(opts),
                    ClipboardPulls: clipboardPulls);
                // The IPv6 wildcard listens dual-mode (IPv4 and IPv6), like
                // the QUIC listener; the clipboard listener does the same.
                legacyServer = new LegacyTcpServer(legacyCtx, legacyEndpoint, logger);
                legacyServer.Start();
                _ = PumpAcceptedAsync(legacyServer.AcceptedPeers, attachment, stoppingToken);
                logger.LogInformation(
                    "Legacy MWB listener up on {Endpoint}", legacyServer.LocalEndPoint);
                connectionStatus.ListenerStarted("Legacy", legacyServer.LocalEndPoint.ToString());
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to start legacy MWB listener");
                connectionStatus.ListenerFailed("Legacy", legacyEndpoint.ToString(), ListenerFailure.ErrorCodeOf(ex), ex.Message);
                legacyServer = null;
            }
        }
        else if (SecurityCodeRules.IsUnset(opts.LegacySecurityCode))
        {
            logger.LogInformation(
                "No shared MWB key is configured; the MWB listeners stay off.");
        }
        else
        {
            logger.LogWarning(
                "The configured shared MWB key is shorter than {MinLength} characters or is not printable ASCII; the MWB listeners stay off.",
                SecurityCodeRules.MinLength);
        }

        OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardChannelServer? clipboardServer = null;
        Task? clipboardRun = null;
        if (sharedCodeUsable)
        {
            var clipboardEndpoint = new IPEndPoint(IPAddress.IPv6Any, opts.LegacyClipboardPort);
            try
            {
                var clipCtx = new OtakKvm.Transport.Legacy.Clipboard.LegacyPeerLite(
                    router.SelfId, selfName, opts.LegacySecurityCode!, opts.LegacyCompat);
                clipboardServer = new OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardChannelServer(
                    clipCtx, clipboardEndpoint, logger, inboundValidator);
                clipboardServer.Start();
                clipboardRun = RunClipboardServerAsync(
                    clipboardServer, image => TryRouteReceivedImage(router, image, stoppingToken), clock, stoppingToken);
                logger.LogInformation(
                    "Legacy clipboard/file listener up on {Endpoint}",
                    clipboardServer.LocalEndPoint);
                connectionStatus.ListenerStarted("LegacyClipboard", clipboardServer.LocalEndPoint.ToString());
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to start legacy clipboard listener");
                connectionStatus.ListenerFailed("LegacyClipboard", clipboardEndpoint.ToString(), ListenerFailure.ErrorCodeOf(ex), ex.Message);
                clipboardServer = null;
            }
        }

        MdnsAdvertiser? mdns = null;
        if (opts.AdvertiseMdns && nativeServer is not null)
        {
            // A failure to advertise only costs discovery (#30).
            mdns = new MdnsAdvertiser(logger);
            if (!mdns.Start(router.SelfId, selfName, (ushort)opts.NativeListenPort))
            {
                mdns = null;
            }
        }

        // The one owner of the Easy Mouse mode (#48): the App changes it at
        // once, the hotkey toggles it as MWB does, and both are saved.
        var easyMouseSetting = new EasyMouseSetting(
            opts.EasyMouseMode,
            locks.Keys.Contains(EasyMouseSetting.ConfigurationKey, StringComparer.OrdinalIgnoreCase),
            logger);

        // ---- IPC ----
        // As the session agent, the launcher in session 0 must reach the pipe
        // for its liveness check; every other client must be in this session.
        await using var ipcServer = new NdjsonRpcServer(OtakKvmIpcConstants.PipeName, logger, new NdjsonRpcServerOptions
        {
            AuthorizeClient = PipeAccess.AllowSessionOrProcess(agent?.ParentProcessId),
        });
        var localNativeServer = nativeServer;
        var localLegacyServer = legacyServer;
        var localMdns = mdns;
        var localOpts = opts;
        var localNativeCert = nativeCert;
        var localPinnedPeers = pinnedPeers;
        var localPairing = pairing;
        ipcServer.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));

        // The launcher's liveness check (#15): this process answered, and the
        // hook thread still runs work. Set once input capture has started.
        InputEngine? hookEngine = null;
        ipcServer.RegisterMethod<AgentHealthSnapshot>(OtakKvmIpcConstants.GetAgentHealthMethod, async (_, _) =>
            new AgentHealthSnapshot(
                Environment.ProcessId,
                hookEngine is { } hooks ? await hooks.HookThreadRespondsAsync(AgentHealthHookTimeout).ConfigureAwait(false) : null));

        // A link going up or down, or a listener result, reaches the tray at
        // once instead of on its next poll; it reads the rest with getState.
        // NotifyAsync never throws for a client; stopping cancels it.
        void PushLinkChanged() =>
            _ = ipcServer.NotifyAsync(OtakKvmIpcConstants.LinkChangedNotification, new { }, stoppingToken);
        connectionStatus.Changed += PushLinkChanged;
        var clipboardRelay = new ClipboardRelay(
            router.SelfId,
            opts.ShareClipboard,
            dispatch: (evt, innerCt) => router.DispatchLocalAsync(evt, innerCt),
            notify: (method, payload) => ipcServer.NotifyAsync(method, payload, stoppingToken),
            hasUserSession: () => ipcServer.HasClients,
            hasPeer: () => router.Peers.Count > 0,
            clock,
            logger);
        ipcServer.RegisterMethod<bool>(OtakKvmIpcConstants.PublishClipboardTextMethod, clipboardRelay.HandlePublishRequestAsync);
        ipcServer.RegisterMethod<bool>(OtakKvmIpcConstants.PublishClipboardImageMethod, clipboardRelay.HandlePublishImageRequestAsync);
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

            JoinRequest request;
            try
            {
                request = IpcPayloadReader.ReadJoinRequest(p.Value, selfName);
            }
            catch (ArgumentException ex)
            {
                // A bad host or port is the caller's mistake, not a failed pairing (#30).
                return new JoinResult(false, null, null, ex.Message);
            }

            try
            {
                var outcome = await NativeQuicClient.PairAsync(
                    request.Remote,
                    localNativeCert,
                    router.SelfId, request.DisplayName,
                    request.Pin,
                    localPinnedPeers,
                    innerCt).ConfigureAwait(false);
                if (outcome.Paired)
                {
                    await SyncNativeReconnectorsAsync(stoppingToken).ConfigureAwait(false);
                }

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
                await SyncNativeReconnectorsAsync(stoppingToken).ConfigureAwait(false);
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
                ActiveProfile: profiles.ReadActiveName(),
                LockedSettings: locks.Keys,
                Links: [.. connectionStatus.Links.Select(LinkSnapshot.From)],
                Listeners: [.. connectionStatus.Listeners.Select(ListenerSnapshot.From)],
                AgentStartedAt: agentProcess.StartedAt,
                AgentProcessId: agentProcess.Id,
                EasyMouseMode: easyMouseSetting.Mode.ToString()));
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

            return Task.FromResult<ProfileBody?>(IpcPayloadReader.ToProfileBody(loaded));
        });
        ipcServer.RegisterMethod<bool>("saveProfile", (p, _) =>
        {
            if (p is null)
            {
                return Task.FromResult(false);
            }

            var name = p.Value.GetProperty("name").GetString() ?? string.Empty;
            var body = p.Value.GetProperty("body");
            // Codes the App left as "keep" come from the stored profile; a
            // weak code throws and the App shows the message.
            var opts = IpcPayloadReader.ReadProfileOptions(body, profiles.Load(name));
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

        var matrixRequests = new MatrixIpcHandler(matrixStore, router.SelfId, selfName, () => router.Peers, logger);
        ipcServer.RegisterMethod<MatrixSnapshot>("getMatrix", matrixRequests.GetAsync);
        ipcServer.RegisterMethod<MatrixSaveResult>("saveMatrix", matrixRequests.SaveAsync);
        // The switcher is built after the server starts; requests fail with
        // an error until it is bound below (#13).
        var switchRequests = new IpcSwitchHandler(logger);
        ipcServer.RegisterMethod<bool>("switchActiveMachine", switchRequests.HandleAsync);
        var uploads = new FileUploadHandler(opts, () => router.Peers, router.SelfId, selfName, logger);
        ipcServer.RegisterMethod<bool>("uploadFile", uploads.HandleAsync);
        ipcServer.RegisterMethod<bool>("setEasyMouseMode", (p, _) =>
        {
            string? mode = null;
            if (p is { ValueKind: System.Text.Json.JsonValueKind.Object } payload
                && payload.TryGetProperty("mode", out var modeProp)
                && modeProp.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                mode = modeProp.GetString();
            }

            return Task.FromResult(easyMouseSetting.SetFromApp(mode));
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

                var peerCode = !SecurityCodeRules.IsUnset(entry.SecurityCode)
                    ? entry.SecurityCode
                    : opts.LegacySecurityCode;
                if (SecurityCodeRules.IsUnset(peerCode))
                {
                    logger.LogWarning(
                        "Skipping outbound legacy peer {Host}:{Port}: no MWB key for it (per-peer or shared)",
                        entry.Host, entry.Port);
                    continue;
                }

                if (!SecurityCodeRules.IsAcceptable(peerCode))
                {
                    logger.LogWarning(
                        "Skipping outbound legacy peer {Host}:{Port}: its MWB key is shorter than {MinLength} characters or is not printable ASCII",
                        entry.Host, entry.Port, SecurityCodeRules.MinLength);
                    continue;
                }

                var candidates = LegacyCompatPlanner.BuildCandidates(entry, opts.LegacyCompat);
                var peerCodeLocal = peerCode!;   // capture non-null for the closure
                LegacyPeerContext BuildContext(MwbCompat compat) =>
                    new(router.SelfId, selfName, peerCodeLocal, clock,
                        compat, SendKeepAlive: true, Liveness: LegacyLivenessFrom(opts),
                        ClipboardPulls: clipboardPulls);

                var reconnector = new LegacyReconnector(
                    entry.Host, candidates, BuildContext,
                    (peer, _) =>
                    {
                        // Owned by the reconnector, which disposes it after
                        // the drop; a session the bridge rejects throws back
                        // to it, so it is closed and redialled.
                        attachment.AttachOutbound(peer);
                        return Task.CompletedTask;
                    },
                    logger,
                    endpointHistory.OptionsFor(entry.Host) with
                    {
                        Status = connectionStatus.Register(entry.Host, "Legacy"),
                    });
                reconnector.Start();
                reconnectors.Add(reconnector);
                var remembered = endpointHistory.Get(entry.Host);
                logger.LogInformation(
                    "Legacy reconnector started for {Host} ({Count} candidate(s), remembered {Remembered})",
                    entry.Host,
                    candidates.Count,
                    remembered is null
                        ? "none"
                        : $"{remembered.Candidate.Port} [{remembered.Candidate.Compat}]"
                            + (candidates.Contains(remembered.Candidate) ? string.Empty : " (no longer offered)")
                            + $" at {remembered.Address}");
            }
        }

        // A resume or a settled network change cuts every reconnector's
        // backoff short. Both are subscribed even without reconnectors so
        // the log shows them next to inbound disconnects (1028, 1029).
        int WakeReconnectors()
        {
            foreach (var r in reconnectors)
            {
                r.NotifyNetworkResume();
            }

            nativeReconnectors?.WakeAll();
            return reconnectors.Count + (nativeReconnectors?.Fingerprints.Count ?? 0);
        }

        void OnPowerModeChanged(object? _, Microsoft.Win32.PowerModeChangedEventArgs args) =>
            PowerModeWake.Handle(args.Mode, logger, WakeReconnectors);

        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        var networkMonitor = new NetworkChangeMonitor(
            new SystemNetworkChangeSource(), TimeProvider.System, logger, WakeReconnectors);

        using var engine = new InputEngine(logger);
        engine.EdgeDetector.BlockAtCorners = opts.BlockAtCorners;
        Task? captureDrain = null;

        // MachineSwitcher: wire regardless of CaptureInput so the hotkey
        // / matrix settings are ready when capture is later enabled via
        // profile switch.
        var ownership = new OtakKvm.Input.State.CursorOwnership(router.SelfId);
        var easyMouse = new OtakKvm.Input.State.EasyMouseState(
            engine.Modifiers, () => easyMouseSetting.Mode);
        // A window of its own thread hides the cursor: ShowCursor only acts
        // on a thread whose window is under the cursor (#21).
        using var cursorCloak = opts.HideCursorWhenRemote
            ? OtakKvm.Input.Switching.CursorCloak.TryStart(logger)
            : null;
        var switcher = new OtakKvm.Input.Switching.MachineSwitcher(
            ownership,
            () => matrixStore.Current,
            // The router never waits for a peer (#20); the discarded task is already complete.
            sendRemote: evt => _ = router.DispatchLocalAsync(evt, stoppingToken),
            parkLocalCursor: pos => OtakKvm.Input.Switching.CursorParker.SetCursorPosPx(pos.x, pos.y),
            logger: logger,
            easyMouse: easyMouse,
            isReachable: router.HasPeer,
            // No switch during a drag (#37).
            isButtonHeld: engine.IsMouseButtonHeldOn,
            setCursorHidden: cursorCloak is { } cloak ? cloak.SetHidden : null);
        switcher.HideCursorWhenRemote = opts.HideCursorWhenRemote;
        engine.AttachSwitcher(switcher);
        engine.AttachOwnership(ownership);
        engine.AttachPeerPresence(() => router.HasPeers);

        var sessionLoss = new SessionLossHandler(
            id => switcher.ReturnLocalIfUnreachable(id, OtakKvm.Input.Switching.SwitchTrigger.SessionLoss),
            () => router.Peers,
            attachment.PlaceInMatrix,
            logger);
        bridge.PeerDetached += sessionLoss.OnPeerDetached;
        var remoteInput = new RemoteInputDelivery(
            router.SelfId, engine.Inject, new OtakKvm.Input.Injection.SoftwareSas(logger), logger: logger);
        router.DeliverLocal = (source, evt) =>
        {
            if (!clipboardRelay.TryDeliverRemote(evt))
            {
                remoteInput.Deliver(source, evt);
            }
        };
        // A session that drops while its keys are down here must not leave them stuck (#9).
        Action<IPeer> releaseHeldInput = remoteInput.ReleaseHeldFrom;
        bridge.PeerDetached += releaseHeldInput;

        // Lock, unlock and session changes hide key-ups from the hooks, so
        // the captured key state is cleared on each one (#38). Desktop
        // switches (UAC, Ctrl+Alt+Del screen) are caught by the engine.
        void OnSessionSwitch(object? _, Microsoft.Win32.SessionSwitchEventArgs args) =>
            engine.ResetInputState(args.Reason.ToString());
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;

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
                    // Logs 3061 or 3062; the file is written off this thread.
                    easyMouseSetting.ToggleFromHotkey();
                    break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.LockThisMachine:
                    OtakKvm.Input.Switching.WorkstationLock.Lock();
                    break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.ReconnectAll:
                    foreach (var r in reconnectors) r.NotifyNetworkResume();
                    nativeReconnectors?.WakeAll();
                    logger.LogInformation("Reconnect-all requested via hotkey");
                    break;
                case OtakKvm.Input.Hotkeys.HotkeyAction.SendCad:
                    // Only the machine that has the input gets it (#25);
                    // None (ALL PC mode) still reaches every peer.
                    var cadTarget = ownership.ActiveMachine;
                    if (cadTarget == router.SelfId)
                    {
                        logger.LogInformation("CAD hotkey ignored: this PC has the input");
                        break;
                    }
                    foreach (var evt in OtakKvm.Input.Injection.SecureAttentionSequence.Build(router.SelfId, cadTarget))
                    {
                        _ = router.DispatchLocalAsync(evt, stoppingToken);
                    }
                    logger.LogInformation("CAD sequence dispatched to {Target}", cadTarget);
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
                    uptime.Elapsed,
                    connectionStatus.Links,
                    agentProcess),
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
            // Throws when the hooks fail or do not install within the
            // deadline (3054): the host stops and the launcher starts the
            // agent again, instead of running on with no capture (#36).
            engine.Start(router.SelfId);
            hookEngine = engine;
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

        switchRequests.Bind(switcher, ownership, captureEnabled: opts.CaptureInput);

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
        bridge.PeerDetached -= releaseHeldInput;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;

        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        networkMonitor.Dispose();
        connectionStatus.Changed -= PushLinkChanged;

        foreach (var r in reconnectors)
        {
            await r.DisposeAsync().ConfigureAwait(false);
        }

        if (nativeReconnectors is not null)
        {
            await nativeReconnectors.DisposeAsync().ConfigureAwait(false);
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

        if (clipboardRun is not null)
        {
            // Returns once the transfers in progress have seen the stop.
            await clipboardRun.ConfigureAwait(false);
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

    private async Task RunClipboardServerAsync(
        OtakKvm.Transport.Legacy.Clipboard.LegacyClipboardChannelServer server,
        Func<ClipboardImageEvent, bool> deliverImage,
        IOtakKvmClock clock,
        CancellationToken ct)
    {
        var handler = new ReceivedTransferHandler(logger, IReceivedFilesLocation.ForThisProcess(), clock, deliverImage);
        try
        {
            await server.RunAsync(handler.HandleAsync, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The legacy clipboard listener stopped");
        }
    }

    /// <summary>
    /// Routes an image that a machine sent to the clipboard port like one
    /// from its session. False when it has no MWB session: knowing the shared
    /// code is not enough to speak for a machine that is not connected, or
    /// for one that is connected in another way.
    /// </summary>
    internal static bool TryRouteReceivedImage(PacketRouter router, ClipboardImageEvent image, CancellationToken ct)
    {
        var source = router.Peers.FirstOrDefault(p => p.Id == image.Origin && p.Kind == PeerKind.Legacy);
        if (source is null)
        {
            return false;
        }

        // Always completed: the router never waits for a peer.
        _ = router.DispatchRemoteAsync(source, image, ct);
        return true;
    }

    private static async Task PumpAcceptedAsync<TPeer>(
        System.Threading.Channels.ChannelReader<TPeer> reader,
        PeerAttachment attachment,
        CancellationToken ct)
        where TPeer : IPeer
    {
        try
        {
            await foreach (var peer in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // Inbound sessions have no other owner: the bridge disposes
                // them once they leave the router, and a rejected one is
                // disposed here. Never throws.
                await attachment.AttachInboundAsync(peer).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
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
            + "healthIntervalSeconds={HealthIntervalSeconds} retainedDays={RetainedDays} retainedFileCount={RetainedFileCount} maxFileSizeMegabytes={MaxFileSizeMegabytes}",
            diagnostics.Enabled,
            DiagnosticsLogging.DefaultLogDirectory,
            diagnostics.EffectiveMinimumLevel,
            diagnostics.MinimumLevelIsValid,
            diagnostics.HealthIntervalSeconds,
            diagnostics.RetainedDays,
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

    /// <summary>Liveness for every legacy session: the defaults plus <see cref="OtakKvmOptions.LegacyMaxSilenceSeconds"/> when it is above 0.</summary>
    internal static LegacyLiveness LegacyLivenessFrom(OtakKvmOptions opts) => LegacyLiveness.Default with
    {
        MaxSilence = opts.LegacyMaxSilenceSeconds > 0 ? TimeSpan.FromSeconds(opts.LegacyMaxSilenceSeconds) : null,
    };
}
