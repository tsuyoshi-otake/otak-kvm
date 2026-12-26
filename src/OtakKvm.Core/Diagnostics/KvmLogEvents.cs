using Microsoft.Extensions.Logging;

namespace OtakKvm.Core.Diagnostics;

/// <summary>
/// Stable <see cref="EventId"/> catalogue for every diagnostic log point.
/// Ids are an external contract: the diagnostics file (<c>diag-*.jsonl</c>)
/// is analysed by id (see <c>tools/Analyze-KvmDiag.ps1</c> and
/// <c>docs/LOGGING.md</c>), so an id is never renumbered or reused - retire
/// it instead. A reflection test keeps ids unique, inside their range and
/// documented.
/// </summary>
/// <remarks>
/// <para>Ranges: 1xxx session lifecycle and transport, 2xxx routing,
/// 3xxx switching / ownership / edge, 4xxx matrix, 5xxx IPC, 6xxx clipboard,
/// 9xxx health.</para>
/// <para>Log through <c>logger.LogXxx(KvmLogEvents.Foo, "template {Prop}", value)</c>
/// with named template properties - never string interpolation - so the JSON
/// sink carries each value as a property. The comment on every field names
/// its level and properties; <c>docs/LOGGING.md</c> carries the same table.</para>
/// <para>Privacy: no id may carry key codes, typed text, clipboard content,
/// file content, security codes, PINs, keys, certificates or tokens.</para>
/// </remarks>
public static class KvmLogEvents
{
    // ---- 1xxx: session lifecycle / transport -------------------------------

    /// <summary>Information. Peer registered with the bridge. PeerId, Kind, Name, Direction (Inbound | Outbound | Unknown), Endpoint (address:port, or null when unknown), DisposeOnDetach (true when the bridge owns the session).</summary>
    public static readonly EventId PeerAttached = new(1001, nameof(PeerAttached));

    /// <summary>Information. Peer session left the bridge. PeerId, Reason (PumpCompleted: connection lost | Explicit | Replaced: a newer session attached while it was Lost | Shutdown | StandbyLost: the standby session's connection was lost | StandbyReplaced: a newer session took the place of a Lost standby). The two Standby reasons raise no PeerDetached event: the primary session keeps the machine routed.</summary>
    public static readonly EventId PeerDetached = new(1003, nameof(PeerDetached));

    /// <summary>Debug. Disposing a detached peer threw. PeerId, Exception.</summary>
    public static readonly EventId PeerDisposeFailed = new(1004, nameof(PeerDisposeFailed));

    /// <summary>Warning. A PeerDetached subscriber threw. PeerId, Exception.</summary>
    public static readonly EventId PeerDetachedHandlerFailed = new(1005, nameof(PeerDetachedHandlerFailed));

    /// <summary>Debug. A peer's incoming channel completed with an error. PeerId, Exception.</summary>
    public static readonly EventId PumpEndedWithError = new(1006, nameof(PumpEndedWithError));

    /// <summary>Warning. The bridge rejected a new session (a live primary and a live standby session with the same id are already attached), so it was closed instead of staying connected but unrouted. Kind, Direction, PeerId, Name, Outcome (Disposed: an inbound session was disposed | Redial: an outbound session went back to its reconnector, which closes it and dials again after its backoff), Error, Exception.</summary>
    public static readonly EventId PeerAttachFailed = new(1007, nameof(PeerAttachFailed));

    /// <summary>Information. A second live session with the id of an attached peer was attached as its standby (#46): MWB keeps two connections to each machine, the one it dialled and the one it accepted, and writes every packet to both. The standby's events are delivered once, as coming from the primary session; it takes over when the primary is lost (1009). PeerId, Kind, Name, Direction, Endpoint, DisposeOnDetach (as 1001).</summary>
    public static readonly EventId PeerStandby = new(1008, nameof(PeerStandby));

    /// <summary>Information. The standby session of a peer became its primary session, without the machine leaving the router. PeerId, Direction, Endpoint (of the promoted session), Reason (PumpCompleted: the primary's connection was lost | Replaced: a newer session attached while the primary was Lost).</summary>
    public static readonly EventId PeerPromoted = new(1009, nameof(PeerPromoted));

    // 1010, 1013-1019 and 1035 are logged by both reconnectors: LegacyReconnector
    // (Host = the configured name) and NativeReconnector (#29; Host = the
    // dialled endpoint, no Candidates / Address / Port / Compat, 1014 always
    // Session). 1011 and 1012 are legacy only.

    /// <summary>Information (Trace for the quiet rounds of an outage: neither its first round nor the one after a wake). Reconnect round starting. Host, Attempt (1-based round number), Candidates (legacy only).</summary>
    public static readonly EventId ReconnectAttemptStarted = new(1010, nameof(ReconnectAttemptStarted));

    /// <summary>Debug (Trace in the quiet rounds of an outage). Probing one candidate on one resolved address. Host, Address, Port, Compat.</summary>
    public static readonly EventId ReconnectCandidateProbing = new(1011, nameof(ReconnectCandidateProbing));

    /// <summary>Debug (Trace in the quiet rounds of an outage). One candidate did not accept on one address. Host, Address, Port, Compat, Reason (Unreachable | Timeout | Refused | Handshake | Other); Exception only in the first round of an outage.</summary>
    public static readonly EventId ReconnectCandidateRejected = new(1012, nameof(ReconnectCandidateRejected));

    /// <summary>Information. Connect succeeded. Host, Address, Port (legacy only: the endpoint actually dialled), Attempt (1-based round it connected on; 1 = first try), PeerId, Name.</summary>
    public static readonly EventId ReconnectConnected = new(1013, nameof(ReconnectConnected));

    /// <summary>Information. A connected session dropped and the loop will redial. PeerId, DetectedBy (Session: the peer ended it, see its 1021 / 1022 Reason | SocketPoll: the socket was found closed before the read pump noticed).</summary>
    public static readonly EventId ReconnectPeerDropped = new(1014, nameof(ReconnectPeerDropped));

    /// <summary>Warning on the first failed round of an outage, the round after a wake and a round whose Reason differs from the previous one; Trace for the other rounds (see 1035). A reconnect round failed on every candidate. Host, Attempt (failed rounds so far, this one included), Reason (furthest stage reached: NameResolution | Unreachable | Timeout | Refused | Handshake | Other), Error; Exception only on the first failed round.</summary>
    public static readonly EventId ReconnectAttemptFailed = new(1015, nameof(ReconnectAttemptFailed));

    /// <summary>Information (Trace after a quiet failed round). Sleeping before the next round. Host, Attempt (failed rounds so far; 0 after a clean session end), DelayMs.</summary>
    public static readonly EventId ReconnectBackoff = new(1016, nameof(ReconnectBackoff));

    /// <summary>Information. Backoff cut short by a network-resume notification. Host.</summary>
    public static readonly EventId ReconnectWoken = new(1017, nameof(ReconnectWoken));

    /// <summary>Information (Error when faulted). The reconnect loop ended. Host, Reason (Cancelled | Faulted).</summary>
    public static readonly EventId ReconnectLoopStopped = new(1018, nameof(ReconnectLoopStopped));

    /// <summary>Debug. Disposing the dropped peer threw. Host, PeerId, Exception.</summary>
    public static readonly EventId ReconnectDisposeFailed = new(1019, nameof(ReconnectDisposeFailed));

    /// <summary>Debug. Peer state transition. PeerId, Kind, From, To.</summary>
    public static readonly EventId PeerStateChanged = new(1020, nameof(PeerStateChanged));

    /// <summary>Information. A transport read pump ended because the remote closed the stream. PeerId, Kind, Pump (Read), Reason (StreamEnded). Debug for the legacy pumps that end after the session already ended for an earlier reason (Reason AfterSessionEnded) or when the owner disposed it first (Pump Session, Reason Disposed). Information with Pump Session, Reason PairingRemoved when the pairing that authenticated a native session is removed (#27).</summary>
    public static readonly EventId PumpEnded = new(1021, nameof(PumpEnded));

    /// <summary>Warning. A transport pump failed or gave up; for a legacy session this is the reason it ended. PeerId, Kind, Pump (Read | Write | KeepAlive | Liveness), Reason (Reset | Aborted | TcpTimeout | another SocketError name | WriteTimeout | IdleTimeout | InvalidPacketThreshold | Exception), SilenceMs / LimitMs / Steady for IdleTimeout, TimeoutMs for WriteTimeout, Exception when one was thrown.</summary>
    public static readonly EventId PumpFailed = new(1022, nameof(PumpFailed));

    /// <summary>Debug. A best-effort teardown step failed or timed out. PeerId, Kind, Step, Exception when it threw.</summary>
    public static readonly EventId PeerTeardownStepFailed = new(1023, nameof(PeerTeardownStepFailed));

    /// <summary>Debug. A keep-alive or hello control packet could not be sent. PeerId, Kind, PacketType, Exception.</summary>
    public static readonly EventId ControlPacketSendFailed = new(1024, nameof(ControlPacketSendFailed));

    /// <summary>Debug. A received legacy packet failed its magic or checksum check and was skipped. PeerId, Kind, Outcome (InvalidMagic|InvalidChecksum).</summary>
    public static readonly EventId PacketSkipped = new(1025, nameof(PacketSkipped));

    /// <summary>Information (Trace in the quiet rounds of an outage). A reconnect round's name lookup failed or timed out. Host, Error, Fallback (the last address that worked, or none).</summary>
    public static readonly EventId ReconnectResolveFailed = new(1026, nameof(ReconnectResolveFailed));

    /// <summary>Warning. The remembered legacy endpoints (legacy-endpoints.json) could not be read or written, or had unusable entries; reconnects then probe every candidate. Path, Operation (read|written) or Count, Exception.</summary>
    public static readonly EventId ReconnectHistoryFailed = new(1027, nameof(ReconnectHistoryFailed));

    /// <summary>Information (Warning when waking the reconnectors threw). A burst of network changes settled (1.5 s quiet, at most 5 s after its first change); the legacy and native reconnectors were woken unless no network is available. Changes, SpanMs (first to last change), Kinds (AddressChanged, Available, Unavailable), Available, Notified, Exception.</summary>
    public static readonly EventId NetworkChanged = new(1028, nameof(NetworkChanged));

    /// <summary>Information (Debug for StatusChange). The system suspended or resumed; a resume wakes the legacy and native reconnectors. Mode (Suspend|Resume|StatusChange), Notified.</summary>
    public static readonly EventId PowerModeChanged = new(1029, nameof(PowerModeChanged));

    /// <summary>Warning (rate-limited per peer). Sending to a peer failed. PeerId, Type, Suppressed (failures since the last report), Exception.</summary>
    public static readonly EventId SendFailed = new(1030, nameof(SendFailed));

    /// <summary>Warning. Send failures after the last <see cref="SendFailed"/> that were never reported individually. PeerId, Suppressed, WindowSeconds.</summary>
    public static readonly EventId SendFailuresSuppressed = new(1031, nameof(SendFailuresSuppressed));

    /// <summary>Warning. A peer's send queue is full (the connection is not keeping up): mouse moves merge into the last queued one until half the queue is written; keys and buttons are never dropped. Once per episode. PeerId, Kind, Capacity.</summary>
    public static readonly EventId SendQueueBackedUp = new(1032, nameof(SendQueueBackedUp));

    /// <summary>Warning for SubnetPolicy and Error, Information otherwise. The legacy listener closed an inbound connection before it became a session. One line per source and 60 s. Endpoint, Reason (SubnetPolicy | SourceCoolingDown | SourceBusy | ServerBusy | DetectTimeout | UnknownScheme | SecurityCodeMismatch | ClosedDuringSetup | HandshakeTimeout | PeerClosed | NonceMismatch | TooManyInvalidPackets | InvalidIdentification | Malformed | Reflected | Error), ElapsedMs, NotLogged (that source's rejections left out since its previous line), Exception (Error only).</summary>
    public static readonly EventId InboundRejected = new(1033, nameof(InboundRejected));

    /// <summary>Information. The legacy listener finished the handshake with an inbound client; the session goes to the bridge next. Endpoint, PeerId, Name, Compat, ElapsedMs.</summary>
    public static readonly EventId InboundAccepted = new(1034, nameof(InboundAccepted));

    /// <summary>Warning. A reconnect outage (legacy or native) is still going on; logged every 10 minutes of it while the quiet rounds log at Trace. Host, Attempt (failed rounds so far), DownForSeconds (since the outage's first failed round started), Reason (of the latest round), Error.</summary>
    public static readonly EventId ReconnectStillFailing = new(1035, nameof(ReconnectStillFailing));

    /// <summary>Warning for SubnetPolicy, NotPaired, IdentityMismatch and Error, Information otherwise. The native QUIC listener closed an inbound connection before it became a session. One line per Reason and 60 s. Endpoint (none when the handshake itself failed: HandshakeFailed, or an Error from the accept), Reason (SubnetPolicy | HandshakeFailed | NotPaired | IdentityMismatch | ServerBusy | HandshakeTimeout | ClosedDuringSetup | InvalidHello | Error), Error (HandshakeFailed: what failed), ElapsedMs (after the accept: the last four, and NotPaired / IdentityMismatch at the hello), NotLogged (rejections of that Reason left out since its previous line), Exception (Error only).</summary>
    public static readonly EventId NativeInboundRejected = new(1036, nameof(NativeInboundRejected));

    /// <summary>Warning, once per session. A native peer sent an event type this build does not know; it and later ones of any unknown type are skipped and the session goes on. PeerId, Kind, Type (at most 64 characters).</summary>
    public static readonly EventId UnknownEventSkipped = new(1037, nameof(UnknownEventSkipped));

    /// <summary>Information for Paired, Warning otherwise. A native pairing request on this host (the inviter) ended. Paired: Endpoint, Outcome, PeerId, Name (the joiner's, now pinned). Refused (one line per Reason and 60 s): Endpoint, Outcome, Reason (NotEnabled | NoCertificate | NoInvitation | AttemptsExhausted | InvalidShare | NotConfirmed | ConfirmationMismatch | InvitationEnded), AttemptsLeft (on the open invitation, 0 when none is open), NotLogged. Closed (once per invitation, when its last allowed attempt failed): Outcome, Attempts.</summary>
    public static readonly EventId NativePairing = new(1038, nameof(NativePairing));

    /// <summary>Information for WindowEnded, Warning otherwise. What a legacy session wrote and read in the first second after this PC switched to that peer (#6): packet types, wire sizes, destination kinds and timing, never coordinates, key codes or clipboard content. One line per trace; a switch during a running trace is counted in it. PeerId, Kind, Direction (Inbound|Outbound), Outcome (WindowEnded, or the reason the session ended: the 1021/1022 Reason), ElapsedMs (switch to outcome), Switches, SentPackets, SentBytes, ReceivedPackets, ReceivedBytes, Packets (the first 16 as "+ms Out|In Type[:mouse kind] sizeB Peer|Self|All|None|Other", then "and N more"), Counts (packets per direction and type).</summary>
    public static readonly EventId SwitchTrace = new(1039, nameof(SwitchTrace));

    // ---- 2xxx: routing -----------------------------------------------------

    /// <summary>Information. Peer added to the router. PeerId, Kind.</summary>
    public static readonly EventId PeerRegistered = new(2001, nameof(PeerRegistered));

    /// <summary>Debug (rate-limited per Reason). Event dropped by the router. Reason (EchoGuard | UnknownTarget), Type, Origin, Target, Suppressed.</summary>
    public static readonly EventId RoutingDrop = new(2002, nameof(RoutingDrop));

    /// <summary>Debug. Routing drops after the last <see cref="RoutingDrop"/> that were never reported individually. Reason, Suppressed, WindowSeconds.</summary>
    public static readonly EventId RoutingDropsSuppressed = new(2003, nameof(RoutingDropsSuppressed));

    /// <summary>Warning (rate-limited per peer). The bridge failed to route one event from a peer. PeerId, Type, Suppressed, Exception.</summary>
    public static readonly EventId RouteFailed = new(2004, nameof(RouteFailed));

    /// <summary>Warning (rate-limited per peer). Applying a remote event locally failed. PeerId, Type, Suppressed, Exception.</summary>
    public static readonly EventId LocalDeliveryFailed = new(2005, nameof(LocalDeliveryFailed));

    /// <summary>Trace (per event, guarded by IsEnabled). Event dropped by the router. Reason, Type, Origin, Target.</summary>
    public static readonly EventId RoutingDropTrace = new(2009, nameof(RoutingDropTrace));

    /// <summary>Warning (once per failure streak). <c>SendInput</c> started rejecting injected input - expected while the workstation is locked or a secure desktop is shown. Type (event type name), Win32Error.</summary>
    public static readonly EventId InjectionFailing = new(2010, nameof(InjectionFailing));

    /// <summary>Information. Injection works again after a <see cref="InjectionFailing"/> streak. Failures (events lost in the streak), FailedForMs.</summary>
    public static readonly EventId InjectionRecovered = new(2011, nameof(InjectionRecovered));

    /// <summary>Information when sent, Warning otherwise. A peer sent Ctrl+Alt+Del and the agent asked Windows for the secure attention sequence. Result (Sent | PolicyNotSet | Failed), PolicyValue (SoftwareSASGeneration, -1 when absent); Exception when Failed.</summary>
    public static readonly EventId SecureAttentionRequested = new(2012, nameof(SecureAttentionRequested));

    /// <summary>Warning (once per stall). A send to a peer did not complete at once; the router skips that peer until it does, so the other peers are not delayed. Type, PeerId, Kind.</summary>
    public static readonly EventId PeerSendStalled = new(2013, nameof(PeerSendStalled));

    /// <summary>Information. The send behind a <see cref="PeerSendStalled"/> completed (or failed, see 1030); the peer gets events again. PeerId, Kind, StalledMs, Skipped (events not sent to it meanwhile).</summary>
    public static readonly EventId PeerSendResumed = new(2014, nameof(PeerSendResumed));

    // ---- 3xxx: switching / ownership / edge --------------------------------

    /// <summary>Information (Warning when reverted). A switch finished. Target, Previous, Trigger (Edge | RemoteEdge | Hotkey | Api | SessionLoss | Revert | Unspecified), Result (Committed | RevertedSessionDropped).</summary>
    public static readonly EventId SwitchDecision = new(3001, nameof(SwitchDecision));

    /// <summary>Information for NoLiveSession, Debug for the other reasons (first of a streak, then at most once per window). A switch attempt did not happen. Target, Trigger, Reason (NoLiveSession | EasyMouseBlocked | NoNeighbour | NoMatrixSlot | NoLiveNeighbour: an edge with machines beyond it but none connected; Target is the nearest | MouseButtonHeld: an edge push during a drag, a mouse button still held on the machine that owns the input, #37), Suppressed (refusals since the last report).</summary>
    public static readonly EventId SwitchRefused = new(3002, nameof(SwitchRefused));

    /// <summary>Same level as the matching <see cref="SwitchRefused"/>. Refusals counted but not logged before the streak ended (a switch committed, or the window elapsed). Target, Reason, Suppressed.</summary>
    public static readonly EventId SwitchRefusalsSuppressed = new(3003, nameof(SwitchRefusalsSuppressed));

    /// <summary>Information. Cursor ownership changed. From, To, Cause (the switch trigger).</summary>
    public static readonly EventId OwnershipChanged = new(3004, nameof(OwnershipChanged));

    /// <summary>Trace (guarded by IsEnabled). A switch to the already-active machine was a no-op. Target, Trigger.</summary>
    public static readonly EventId SwitchNoChange = new(3005, nameof(SwitchNoChange));

    /// <summary>Debug. A push past the remote screen's edge led to a switch. Active, Direction, Neighbour, Action (ReturnLocal | MoveOn).</summary>
    public static readonly EventId RemoteEdgePush = new(3010, nameof(RemoteEdgePush));

    /// <summary>Warning. The input owner dropped while owning input; control is returned. PeerId, Name.</summary>
    public static readonly EventId SessionLossReturn = new(3020, nameof(SessionLossReturn));

    /// <summary>Information. A global hotkey fired. Action (an enum name - never a key code).</summary>
    public static readonly EventId HotkeyFired = new(3030, nameof(HotkeyFired));

    /// <summary>Information. Keys or mouse buttons still held were released so none stays down: on an ownership switch (Reason=Switch, Peer = the previous owner; releases are injected locally or sent to it) or when a peer that pressed them on this PC disconnected (Reason=PeerLost, Peer = that peer). Released (count - never which keys), Peer, Reason.</summary>
    public static readonly EventId HeldInputReleased = new(3040, nameof(HeldInputReleased));

    /// <summary>Information. The input desktop or the session changed (lock, unlock, UAC prompt, Ctrl+Alt+Del screen, session connect / disconnect), so the hook's modifier state was cleared and keys or buttons still recorded as held were released (each batch logged as 3040 with the same Reason). Reason (DesktopSwitch or a SessionSwitchReason name), ModifiersWereDown (true when a stale Ctrl / Alt / Shift was cleared).</summary>
    public static readonly EventId InputStateReset = new(3041, nameof(InputStateReset));

    /// <summary>Error. A low-level hook callback threw; the event went on to Windows and the hook keeps running. The first report is immediate, later ones at most once a minute per hook with the count since the previous report. Kind (Mouse | Keyboard), Count, ExceptionType, StackTrace (of the first; never the exception message, which can carry a key code).</summary>
    public static readonly EventId InputHookFault = new(3050, nameof(InputHookFault));

    /// <summary>Warning. Low-level hook callbacks ran for the threshold (100 ms, a third of LowLevelHooksTimeout) or longer; Windows skips and eventually removes a hook that keeps timing out. At most once a minute per hook. Kind, Count, MaxMs, ThresholdMs.</summary>
    public static readonly EventId InputHookSlow = new(3051, nameof(InputHookSlow));

    /// <summary>Warning for the first reinstall of an outage, Debug for the later ones (10 s backoff doubling to 5 min). Windows saw input the hooks did not (they were probably removed), so they were reinstalled. SilentMs (how much newer the input was than the hooks' last callback), Outcome (Reinstalled | Failed | PumpUnresponsive), Reinstalls (attempts in this outage), Exception when Failed.</summary>
    public static readonly EventId InputHookSilent = new(3052, nameof(InputHookSilent));

    /// <summary>Information. The hooks saw input again after 3052 reinstalls; the outage is over. Reinstalls, SinceReinstallMs.</summary>
    public static readonly EventId InputHookResumed = new(3053, nameof(InputHookResumed));

    /// <summary>Critical. Installing the hooks failed or did not finish within the deadline, so input capture did not start and the agent stops (the launcher starts it again). TimeoutMs, Exception.</summary>
    public static readonly EventId InputHooksStartFailed = new(3054, nameof(InputHooksStartFailed));

    /// <summary>Information when the agent is PerMonitorV2 DPI aware, Warning otherwise (the hook reports physical points while GetSystemMetrics and SetCursorPos are scaled for the process, so at display scaling other than 100% the edges and the parked cursor are off, #37), Warning with the exception when the geometry could not be read. Logged once when input capture starts. DpiAwareness (PerMonitorV2 | PerMonitor | System | UnawareGdiScaled | Unaware | Invalid), MonitorCount, VirtualLeft, VirtualTop, VirtualWidth, VirtualHeight, PrimaryWidth, PrimaryHeight.</summary>
    public static readonly EventId ScreenGeometry = new(3055, nameof(ScreenGeometry));

    /// <summary>Warning. The window that hides the local cursor while another machine has the input (HideCursorWhenRemote) could not be created, so the cursor stays visible then; switching works as before (#21). Exception.</summary>
    public static readonly EventId CursorHideUnavailable = new(3056, nameof(CursorHideUnavailable));

    /// <summary>Warning. A request to hide or show the local cursor could not be applied, so the cursor stays as it was until the next request; the agent stopping always shows it (#21). Request (Hide | Show), Step (CursorPosition | SetWindowPos | WindowThread), Win32Error (0 for WindowThread); Exception for WindowThread.</summary>
    public static readonly EventId CursorHideFailed = new(3057, nameof(CursorHideFailed));

    /// <summary>Information. The mouse hook was removed because no peer is connected and this PC has the input (State=Off), or installed again (State=On); the keyboard hook stays (#81). Also logged at start when it is Off. State (On | Off).</summary>
    public static readonly EventId MouseCaptureChanged = new(3058, nameof(MouseCaptureChanged));

    /// <summary>Information. Logged once at start: the Easy Mouse mode the edge gate uses and where it came from (#48). Mode (Enable | Ctrl | Shift | Disable), Source (Locked: EasyMouseMode set by an environment variable or the command line | Saved: easy-mouse.json | Configured: appsettings or the active profile).</summary>
    public static readonly EventId EasyMouseMode = new(3060, nameof(EasyMouseMode));

    /// <summary>Information. The Easy Mouse mode changed and applies to the next edge hit (#48). Previous, Mode, Source (App | Hotkey).</summary>
    public static readonly EventId EasyMouseModeChanged = new(3061, nameof(EasyMouseModeChanged));

    /// <summary>Information. A change of the Easy Mouse mode was not made (#48). Source (App | Hotkey), Mode (the current mode), Reason (Locked: an environment variable or the command line fixes it | UnknownMode: the App asked for a mode that does not exist | HotkeyNeedsEnableOrDisable: the hotkey only switches between Enable and Disable, as in MWB).</summary>
    public static readonly EventId EasyMouseChangeRefused = new(3062, nameof(EasyMouseChangeRefused));

    /// <summary>Warning. easy-mouse.json could not be used (#48). Operation Read: unreadable or not a valid mode, so the configured mode applies. Operation Write: the mode in memory still applies until the agent restarts, the file keeps the previous mode. Path, Operation (Read | Write), Exception.</summary>
    public static readonly EventId EasyMouseStoreFailed = new(3063, nameof(EasyMouseStoreFailed));

    // ---- 4xxx: matrix ------------------------------------------------------

    /// <summary>Debug for Ignored and AlreadyPresent, Information for placements, Warning for NoRoom. A peer was placed in (or found in) the matrix. PeerId, Name, Placement (PeerPlacementKind name), SlotX, SlotY (-1 when not placed), Replaced (previous occupant, 0x00000000 when none; for MovedToSameName the disconnected session whose slot it took).</summary>
    public static readonly EventId MatrixPlacement = new(4001, nameof(MatrixPlacement));

    /// <summary>Warning. matrix.json could not be used. Operation Read: unreadable or not a valid layout; a copy was kept as Backup (null when the copy failed too) and the layout starts empty. Operation Write: the previous file is unchanged (the layout in memory still applies; the next placement writes again). Operation Backup: the copy of an unreadable file failed. Path, Operation (Read | Write | Backup), Backup, Exception.</summary>
    public static readonly EventId MatrixFailed = new(4002, nameof(MatrixFailed));

    /// <summary>Warning. Placing a session in the matrix threw. The session stays connected and routes input; placement runs again when it next connects. PeerId, Name, Exception.</summary>
    public static readonly EventId MatrixPlacementFailed = new(4003, nameof(MatrixPlacementFailed));

    /// <summary>Information for Saved, Merged and Stale, Warning for Invalid and WriteFailed. The App saved the layout (saveMatrix). Outcome (MatrixSaveOutcome name), BaseRevision (the revision the edit started from), Revision (stored, or current when nothing was stored), SlotCount (slots sent), Kept (peers placed since BaseRevision that were added), Dropped (such peers that did not fit), Exception for Invalid.</summary>
    public static readonly EventId MatrixSaved = new(4004, nameof(MatrixSaved));

    /// <summary>Information. Nameless machines that were not connected for the retention period (7 days) were taken out of the matrix when a peer connected (#11). Count, RetentionDays, Ids (comma-separated).</summary>
    public static readonly EventId MatrixGhostsRemoved = new(4005, nameof(MatrixGhostsRemoved));

    // ---- 5xxx: IPC ---------------------------------------------------------

    /// <summary>Trace. An IPC client connected. (no properties)</summary>
    public static readonly EventId IpcClientConnected = new(5001, nameof(IpcClientConnected));

    /// <summary>Trace when the client closed the pipe (Reason Closed), Debug otherwise. An IPC client disconnected. Reason (Closed | Cancelled | Failed | RequestTooLarge | NotifyTimeout), RemainingClients; Exception when Failed.</summary>
    public static readonly EventId IpcClientDisconnected = new(5002, nameof(IpcClientDisconnected));

    /// <summary>Information. An IPC client asked to move the input (switchActiveMachine). Target, Result (Switched | AlreadyActive | Refused | NotReady | CaptureOff | InvalidRequest).</summary>
    public static readonly EventId IpcSwitchRequested = new(5003, nameof(IpcSwitchRequested));

    /// <summary>Warning. A pipe client from another Windows session was refused. ClientSession (uint.MaxValue when it could not be read).</summary>
    public static readonly EventId IpcClientRejected = new(5004, nameof(IpcClientRejected));

    /// <summary>Warning. Creating or connecting a pipe instance failed; the accept loop backs off. Failures (in a row), RetryDelayMs, Exception.</summary>
    public static readonly EventId IpcAcceptFailed = new(5005, nameof(IpcAcceptFailed));

    /// <summary>Warning. A request line passed the size limit; the connection is closed. MaxChars.</summary>
    public static readonly EventId IpcRequestTooLarge = new(5006, nameof(IpcRequestTooLarge));

    /// <summary>Information. A client did not take a push notification in time and was disconnected. Method, TimeoutMs.</summary>
    public static readonly EventId IpcNotifyTimedOut = new(5007, nameof(IpcNotifyTimedOut));

    // ---- 6xxx: clipboard ---------------------------------------------------

    /// <summary>Information. Remote clipboard text or an image was handed to the user session. Origin, Chars (text) or Bytes (image). Never the content.</summary>
    public static readonly EventId ClipboardReceived = new(6001, nameof(ClipboardReceived));

    /// <summary>Information. Local clipboard text or an image from the user session was sent to the peers. Chars (text) or Bytes (image). Never the content.</summary>
    public static readonly EventId ClipboardPublished = new(6002, nameof(ClipboardPublished));

    /// <summary>Warning; Information for NoPeer, and for Unsupported, Superseded and SessionEnded of an image transfer. Clipboard text or an image was not shared. Direction (Inbound | Outbound), Reason (Disabled | TooLarge | Undecodable | NoUserSession | NoPeer | Unsupported | UnknownPeer | PeerUnreachable | TransferTimeout | Superseded | SessionEnded), Size (chars for text, bytes for images and on the wire), Kind and PeerId where one peer is concerned. Never the content.</summary>
    public static readonly EventId ClipboardDropped = new(6003, nameof(ClipboardDropped));

    /// <summary>Warning for SubnetPolicy, TooLarge and Error, Information otherwise. A connection to the MWB clipboard/file port (15100) ended without a transfer. One line per source and 60 s. Endpoint, Reason (SubnetPolicy | SourceCoolingDown | SourceBusy | ServerBusy | SetupTimeout | UnknownScheme | SecurityCodeMismatch | Unsupported | Malformed | TooLarge | IdleTimeout | TransferTimeout | PeerClosed | Error), ElapsedMs, NotLogged (that source's rejections left out since its previous line), Exception (Error only). Never the label.</summary>
    public static readonly EventId ClipboardTransferRejected = new(6004, nameof(ClipboardTransferRejected));

    /// <summary>Information. A complete transfer arrived on the MWB clipboard/file port (15100). Kind (Text | Image | File | Other), Bytes, PeerId, Name, Compat, ElapsedMs. Never the label, file name or content.</summary>
    public static readonly EventId ClipboardTransferReceived = new(6005, nameof(ClipboardTransferReceived));

    /// <summary>Information when saved, Warning otherwise. What happened to a file received on 15100; it is written as the user signed in to the agent's session, into their Downloads\otak-kvm. Outcome (Saved | UnsafeName | NoUserSession | WriteFailed), PeerId, Bytes, ExceptionType and ErrorCode (an HRESULT) for WriteFailed only (never the message, which names the path). Never the file name or path.</summary>
    public static readonly EventId ReceivedFile = new(6006, nameof(ReceivedFile));

    /// <summary>Information. A clipboard image was sent to a peer's MWB clipboard port (15100). Kind, Bytes, PeerId, ElapsedMs. Never the content.</summary>
    public static readonly EventId ClipboardTransferSent = new(6007, nameof(ClipboardTransferSent));

    // ---- 9xxx: health ------------------------------------------------------

    /// <summary>Information. Periodic health snapshot; counters are cumulative since start. UptimeSeconds, SelfId, ActiveMachine, PeerCount, OccupiedSlots, RoutedIn, RoutedLocal, RoutedOut, EchoDropped, UnknownTargetDropped, DeliveredLocal, DeliveryFailures, SendFailures, StalledSkipped, CommittedSwitches, RefusedSwitchAttempts, Peers[] (Id, Name, Kind, State, Direction, Endpoint), LinksDown, Links[], ProcessId, ProcessStartedAt. The matrix is in 9007.</summary>
    public static readonly EventId HealthSnapshot = new(9001, nameof(HealthSnapshot));

    /// <summary>Warning. Producing a health snapshot failed. Exception.</summary>
    public static readonly EventId HealthSnapshotFailed = new(9002, nameof(HealthSnapshotFailed));

    /// <summary>Information (Warning when MinimumLevel is not a known level name). Diagnostics settings in effect, logged once at startup. Enabled, Directory, MinimumLevel, MinimumLevelValid, HealthIntervalSeconds, RetainedDays, RetainedFileCount, MaxFileSizeMegabytes.</summary>
    public static readonly EventId DiagnosticsConfigured = new(9003, nameof(DiagnosticsConfigured));

    /// <summary>Warning (once per health snapshot while it holds). Two or more live (not Lost) sessions share one display name, compared case-insensitively - typically one machine connected both inbound and outbound under different MWB ids, so broadcast input can arrive twice. Name, SessionCount, Sessions[] (Id, Name, Kind, State, Direction, Endpoint).</summary>
    public static readonly EventId DuplicatePeerSessions = new(9004, nameof(DuplicatePeerSessions));

    /// <summary>Information (Warning when the agent exits or cannot start, Error when it survives termination). The installed Service's session-agent supervision: launcher start/stop, agent started / stopped / exited / restart delay, console session changes. Pid, Session, From, To, ExitCode, RanForMs, DelayMs, Failures, GraceMs, Reason; Exception when a start or stop fails.</summary>
    public static readonly EventId SessionAgentLauncher = new(9005, nameof(SessionAgentLauncher));

    /// <summary>Information (Error when the stop event or the launcher process cannot be opened). The session agent's own lifetime: started under launcher ParentPid, or stopping because the Service asked (Reason=StopRequested) or the launcher exited (Reason=LauncherExited). ParentPid, Session, Reason.</summary>
    public static readonly EventId SessionAgentLifetime = new(9006, nameof(SessionAgentLifetime));

    /// <summary>Information. The machine matrix, logged with the first health snapshot and again before the first snapshot that sees it changed. SlotCount, Matrix[] (X, Y, Id, Name).</summary>
    public static readonly EventId MatrixLayout = new(9007, nameof(MatrixLayout));

    /// <summary>Information (Warning when it holds a privilege outside the kept set or cannot be read). The session agent's token privileges, logged once at startup like whoami /priv (#35): the launcher deletes all but SeChangeNotifyPrivilege, SeTcbPrivilege and SeImpersonatePrivilege. Privileges[] (Name, " (disabled)" appended when not enabled), Unneeded[], Win32Error.</summary>
    public static readonly EventId SessionAgentToken = new(9008, nameof(SessionAgentToken));

    /// <summary>Information (Warning when machine-id.json could not be read or written). This PC's own machine id, logged once at startup (#23). The first start derives it from the MAC of the first adapter that is up and the host name and keeps it in machine-id.json; later starts read it back, so an adapter added later (VPN, Hyper-V) does not change it. MachineId, Source (Stored, NewFile, HostRenamed, Unreadable), Path, Saved (the file holds this id), Exception.</summary>
    public static readonly EventId SelfIdentity = new(9009, nameof(SelfIdentity));

    /// <summary>Information (Warning when the class cannot be read or set). The KVM process's priority class, logged once at startup (#64): it raises itself to AboveNormal so a program that keeps every CPU busy at Normal does not starve the hooks, the transports and the IPC; a class already AboveNormal or higher is kept. PriorityClass, Outcome (Raised, Kept, Failed), Before, Wanted, Exception.</summary>
    public static readonly EventId ProcessPriority = new(9010, nameof(ProcessPriority));

    /// <summary>Information (Warning when the runtime was uninstalled and no installer runs any more). The installed Service's watch on the .NET runtime it runs on (#67): the frameworks it started on, logged at start, then each change. A framework whose deps.json is gone was uninstalled (Microsoft Update removes the previous patch); the Service then stops with 1157 so SCM starts it, and a new session agent, on the installed runtime. Outcome (Watching, Waiting: an installer still runs, Restarting, NoReplacement: no release of that major version is left, so it keeps running, Restored: the uninstall rolled back), Frameworks[] ("Name Version"), Removed ("Name Version"), ExitCode.</summary>
    public static readonly EventId SharedFramework = new(9011, nameof(SharedFramework));
}
