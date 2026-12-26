# otak-kvm logging and diagnostics

Three outputs, one pipeline (Serilog, configured in
`src/OtakKvm.Service/DiagnosticsLogging.cs`):

| Output | Level | Format | For |
|---|---|---|---|
| Console | Information | text | running the service in a terminal |
| `service-*.log` | Information | text | reading by eye |
| `diag-*.jsonl` | Debug (configurable) | one JSON object per line | scripts and "why did the cursor get stuck" analysis |

Every diagnostic log point carries a stable numeric **EventId** and **named
properties** (never string interpolation), so the JSON file can be analysed by
id without parsing prose.

## Where the files are

`%ProgramData%\otak-kvm\logs\` (the service runs as LocalSystem, so this is
`C:\ProgramData\otak-kvm\logs\` on a normal install).

| File | Rolls | Kept |
|---|---|---|
| `service-YYYYMMDD.log` | daily | 14 files (two weeks, today's included) |
| `diag-YYYYMMDD.jsonl`, `diag-YYYYMMDD_001.jsonl`, ... | daily and at `MaxFileSizeMegabytes` | `RetainedDays` days, and never more than `RetainedFileCount` files |

The files are opened shared, so they can be read while the service runs.

## Turning it on, off and up

Settings live under `OtakKvm:Diagnostics` in
`src/OtakKvm.Service/appsettings.json` (next to the service executable once
installed). They are read once at startup, from `appsettings.json` and
environment variables only (not from named profiles), so **restart the
service** after a change.

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `true` | Write `diag-*.jsonl`. `false` leaves console and `service-*.log` exactly as before (the health snapshot is still logged at Information). |
| `MinimumLevel` | `Debug` | Lowest level written to `diag-*.jsonl`: `Verbose`, `Debug`, `Information`, `Warning`, `Error` (case-insensitive). An unknown name falls back to `Debug` and 9003 is logged as a Warning. `Verbose` adds the guarded per-event Trace lines (2009, 3005): a lot of output, use it for a short capture only. |
| `HealthIntervalSeconds` | `60` | Seconds between health snapshots (9001). `0` or less turns them off. |
| `RetainedDays` | `14` | Days of diagnostics files kept: a file is deleted once its day is more than this many days old. `0` or less counts as 1. |
| `RetainedFileCount` | `30` | Upper bound on the diagnostics files kept (daily files plus size-roll parts), so a heavy day cannot fill the disk: at most this many times `MaxFileSizeMegabytes`. Whichever of this and `RetainedDays` is reached first deletes the oldest files. |
| `MaxFileSizeMegabytes` | `20` | Size at which a diagnostics file rolls to a new part. |

Environment variables use the double-underscore form and win over the file,
for example `OtakKvm__Diagnostics__MinimumLevel=Verbose`. For the Windows
Service set them machine-wide and restart the service.

`MinimumLevel` only affects `diag-*.jsonl`. The console and `service-*.log`
stay at Information. Categories starting with `Microsoft` and `System` are held
at Information everywhere so the Debug floor only exposes otak-kvm's own code.

The settings in effect are logged once at startup as event 9003.

## Reading one line

```json
{"Timestamp":"2026-10-07T22:54:02.3011841+09:00","Level":"Information",
 "RenderedMessage":"Cursor ownership \"0xA0000001\" -> \"0xBBBB0001\" (Hotkey)",
 "Properties":{"From":"0xA0000001","To":"0xBBBB0001","Cause":"Hotkey",
  "EventId":{"Id":3004,"Name":"OwnershipChanged"},
  "SourceContext":"OtakKvm.Input.Switching.MachineSwitcher"}}
```

(wrapped here; the file has one object per line)

* `Properties.EventId.Id` is the key to filter on; `Name` is the same id in words.
* Machine ids are hex strings (`0xA0000001`), enums are names, `Exception` (when
  present) is one top-level string with the stack trace.
* `RenderedMessage` is the human sentence. Serilog quotes string values in it;
  use `Properties.*` for exact values.
* Structured collections (`Peers`, `Links` in 9001, `Matrix` in 9007,
  `Sessions` in 9004) are arrays of objects.
* Timestamps carry the local UTC offset. Compare them as instants, not as text.

## Rate limiting: what "suppressed" means

Failures that can repeat per input event (send failures, routing failures,
routing drops, switch refusals) are logged by a small per-key limiter
(`LogRateLimiter`, window `PacketRouter.DefaultLogWindow` = 30 s):

1. The first occurrence of a key is logged immediately with `Suppressed = 0`.
2. Further occurrences inside the window are only counted.
3. The first occurrence after the window is logged with `Suppressed` = the
   count swallowed since the previous report.
4. Where a summary event exists, a count that never gets a next occurrence is
   reported by it: at the latest at the next health snapshot after the window
   elapsed, immediately when the peer detaches or the switch streak ends.

So the **true number of occurrences** is
`count(main event) + sum(main event.Suppressed) + sum(summary event.Suppressed)`
for the same key. The analyzer does exactly this.

| Main event | Summary event | Key |
|---|---|---|
| 1030 SendFailed | 1031 SendFailuresSuppressed | PeerId |
| 2002 RoutingDrop | 2003 RoutingDropsSuppressed | Reason |
| 3002 SwitchRefused | 3003 SwitchRefusalsSuppressed | Target + Reason |
| 2004 RouteFailed | none | PeerId |
| 2005 LocalDeliveryFailed | none | PeerId |

2004 and 2005 have no summary event: failures after the last logged line are
not reported individually. For 2005 the cumulative `DeliveryFailures` counter
in every 9001 snapshot is the exact total; 2004 has no counter, so treat its
`Suppressed` values as a lower bound.

Injection failures (2010) are reported per streak instead: one 2010 when
`SendInput` starts failing, then nothing until the next success logs 2011
with the number of events lost. A 2010 without a later 2011 means injection
was still failing when the log ended.

## Health snapshot (9001) and duplicate sessions (9004)

Every `HealthIntervalSeconds` (and once at start) event 9001 records, at
Information: uptime, self id, active (cursor-owning) machine, peer count,
occupied matrix slots, cumulative counters (`RoutedIn`, `RoutedLocal`,
`RoutedOut`, `EchoDropped`, `UnknownTargetDropped`, `DeliveredLocal`,
`DeliveryFailures`, `SendFailures`, `StalledSkipped`, `CommittedSwitches`,
`RefusedSwitchAttempts`),
the peer list (`Peers[]`: Id, Name, Kind, State, Direction, Endpoint), the
configured outbound links
(`Links[]`: Target, Transport, Phase, Error, Since, Attempts; `LinksDown` counts
the ones whose Phase is not `Up`) and the process that runs the KVM
(`ProcessId`, `ProcessStartedAt`). Counters are cumulative since service
start, so look at differences between snapshots.

The matrix rarely changes, so it is not repeated in every snapshot: event
**9007 MatrixLayout** (`SlotCount`, `Matrix[]`: X, Y, Id, Name) is logged
right before the first 9001 and again right before the first 9001 that sees
the layout changed (a slot moved, appeared, went away or was renamed). The
layout in effect at any snapshot is the last 9007 before it.

A link's `Since` is when its current phase began; while attempts keep failing
it stays at the first failure, so "down since 22:39" survives every retry.
`Error` is the kind of the last failure (NameResolution, Unreachable, Timeout,
Refused, Handshake, Dropped, Other); the failure text is in that attempt's
1015 line. An outbound connection cannot tell a wrong security code or a
subnet refusal from the peer hanging up, so both read as `Handshake`. Links come
from the Legacy reconnectors and, since #29, from the native reconnectors
(Transport `Native`, Target = the dialled endpoint; the link goes away when its
pairing is removed).
A new `ProcessId` or `ProcessStartedAt` means the session agent was restarted.

MWB keeps two connections to each machine, the one it dialled and the one it
accepted. Both carry the machine's own MachineId (the `Src` of its
HandshakeAck, #46), so the bridge keeps the second one as the **standby** of
the first (1008) instead of a second machine: input goes to the machine once,
and the standby takes over when the primary is lost (1009). Before #46 the id
came from the random `Src` of the Handshake, so the two sessions got different
ids and broadcast input could be delivered twice; sessions of one machine
under different ids still point to a peer that changed its id.
When two or more sessions that are not `Lost` share a display name
(case-insensitive), the snapshot also logs **9004 DuplicatePeerSessions** at
Warning, once per snapshot while it holds, listing both sessions with their
Direction and Endpoint. The attach event (1001) carries the same Direction and
Endpoint, so the two sessions can be traced back to their origin.

## Native reconnects (#29)

The native reconnector (`NativeReconnector`, one per pin this host joined)
logs the same 1010, 1013-1019 and 1035 events with "Native reconnector"
templates. Host is the dialled endpoint (`address:port`); 1010 has no
Candidates, 1013 no Address / Port / Compat, and 1014 DetectedBy is always
Session. The quiet-round rules below apply unchanged.

## Reconnect outages: quiet rounds and 1035

A peer that is switched off makes its reconnector fail a round about every
30 s. Writing every round at Debug and above filled about 36 MB a day with the
same lines and stacks, so during one outage only these rounds log as usual:

* the first failed round (all of 1010, 1011, 1012, 1015, 1016, with the
  stacks);
* the round right after a wake (1017): the same lines, without stacks;
* a round whose Reason differs from the previous round's: its 1015 only, at
  Warning, without a stack.

The other rounds are **quiet**: their 1010, 1011, 1012, 1015, 1016 and 1026
lines are Trace, so the default `Debug` floor drops them. Instead, **1035
ReconnectStillFailing** is logged at Warning every 10 minutes of the outage
with the round count, how long the peer has been down, and the latest Reason
and Error. A session that connects (1013) ends the outage; the next failure
starts a new one with a full first round. To see every round, set
`MinimumLevel` to `Verbose` for a short capture.

## EventId table

Ids are an external contract: never renumbered, never reused (retire instead).
`tests/OtakKvm.Core.Tests/KvmLogEventsTests.cs` keeps this table, the code
(`src/OtakKvm.Core/Diagnostics/KvmLogEvents.cs`) and the ranges in sync.
Ranges: 1xxx session and transport, 2xxx routing, 3xxx switching / ownership /
edge, 4xxx matrix, 5xxx IPC, 6xxx clipboard, 9xxx health.

The Exception property, when listed, is the top-level `Exception` string.

### 1xxx session lifecycle and transport

| Id | Name | Level | Meaning | Properties |
|---|---|---|---|---|
| 1001 | PeerAttached | Information | Peer registered with the bridge. | PeerId, Kind, Name, Direction (Inbound / Outbound / Unknown), Endpoint (address:port or null), DisposeOnDetach (true when the bridge owns the session) |
| 1003 | PeerDetached | Information | A peer session left the bridge. | PeerId, Reason (PumpCompleted: connection lost / Explicit / Replaced: a newer session attached while it was Lost / Shutdown / StandbyLost: the standby's connection was lost / StandbyReplaced: a newer session took the place of a Lost standby). After StandbyLost and StandbyReplaced the machine stays attached through its primary session. |
| 1004 | PeerDisposeFailed | Debug | Disposing a detached peer threw. | PeerId, Exception |
| 1005 | PeerDetachedHandlerFailed | Warning | A PeerDetached subscriber threw. | PeerId, Exception |
| 1006 | PumpEndedWithError | Debug | A peer's incoming channel completed with an error. | PeerId, Exception |
| 1007 | PeerAttachFailed | Warning | The bridge rejected a new session (a live primary and a live standby session with the same id are already attached), so it was closed instead of staying connected but unrouted. | Kind, Direction, PeerId, Name, Outcome (Disposed: an inbound session was disposed / Redial: an outbound session went back to its reconnector, which closes it and dials again after its backoff), Error, Exception |
| 1008 | PeerStandby | Information | A second live session with the id of an attached peer became its standby (#46). Its events reach the router once, as coming from the primary session. | PeerId, Kind, Name, Direction, Endpoint, DisposeOnDetach (as 1001) |
| 1009 | PeerPromoted | Information | The standby session became the primary; the machine never left the router. | PeerId, Direction, Endpoint (of the promoted session), Reason (PumpCompleted: the primary's connection was lost / Replaced: a newer session attached while the primary was Lost) |
| 1010 | ReconnectAttemptStarted | Information (Trace in a quiet round, see below) | Reconnect round starting. | Host, Attempt (1-based round number), Candidates |
| 1011 | ReconnectCandidateProbing | Debug (Trace in a quiet round) | Probing one candidate on one resolved address. The host is looked up once per round; an endpoint that refused or timed out is not dialled again for another compat in the same round. | Host, Address, Port, Compat |
| 1012 | ReconnectCandidateRejected | Debug (Trace in a quiet round) | One candidate did not accept on one address. | Host, Address, Port, Compat, Reason (Unreachable / Timeout / Refused / Handshake / Other), Exception (first round of an outage only) |
| 1013 | ReconnectConnected | Information | Reconnect connect succeeded. | Host, Address, Port (the endpoint actually dialled; an IPv6 address carries its zone id), Compat (the MWB key derivation that worked: Garage / PowerToys / ...), Attempt (1-based round it connected on; 1 = first try), PeerId, Name |
| 1014 | ReconnectPeerDropped | Information | A connected session dropped and the loop will redial. | PeerId, DetectedBy (Session: the session ended itself, its 1021 / 1022 line says why; SocketPoll: the 1 s socket poll found the connection closed before the read pump did, and the reason is unknown) |
| 1015 | ReconnectAttemptFailed | Warning for the first failed round of an outage, the round after a wake and a round whose Reason differs from the previous round's; Trace for the other rounds (about every 30 s per offline peer once the backoff is at its ceiling) | A reconnect round failed on every candidate. | Host, Attempt (failed rounds so far, this one included), Reason (the furthest stage any attempt reached: NameResolution / Unreachable / Timeout / Refused / Handshake / Other), Error, Exception (first failed round of a streak only) |
| 1016 | ReconnectBackoff | Information (Trace after a quiet failed round) | Sleeping before the next round. The delay climbs 1, 2, 4, 8, 16, 30 s (±20 % jitter) with every round that ends, and starts over only after a session that lasted 60 s or a resume notification. | Host, Attempt (failed rounds so far; 0 after a clean session end), DelayMs |
| 1017 | ReconnectWoken | Information | Backoff cut short by a network-resume notification. Further notifications within 200 ms join the same round. | Host |
| 1018 | ReconnectLoopStopped | Information (Error when faulted) | The reconnect loop ended. | Host, Reason (Cancelled / Faulted), Exception when Faulted |
| 1019 | ReconnectDisposeFailed | Debug | Disposing the dropped peer threw. | Host, PeerId, Exception |
| 1020 | PeerStateChanged | Debug | Peer state transition. | PeerId, Kind, From, To |
| 1021 | PumpEnded | Information (Debug, see Meaning) | A transport read pump ended because the remote closed the stream. For a legacy session this is the reason it ended; a pump that stops after the session already ended for another reason logs Debug with Reason AfterSessionEnded, and a session its owner disposed before any pump ended logs Debug with Pump Session, Reason Disposed. A native session ends with Information, Pump Session, Reason PairingRemoved when the pairing that authenticated it is removed, re-paired under another id or missing from a reloaded peers.json (#27). | PeerId, Kind, Pump (Read, Session), Reason (StreamEnded, AfterSessionEnded, Disposed, PairingRemoved), Exception |
| 1022 | PumpFailed | Warning | A transport pump failed or gave up. For a legacy or native session only the first failure is logged here: it is the reason the session ended. Reset = the peer reset the connection; Aborted = the local stack aborted it; TcpTimeout = TCP keep-alive probes or retransmissions went unanswered (about 8 s; the host is gone); WriteTimeout = one write took longer than 5 s (the peer stopped reading); IdleTimeout = nothing arrived for 15 s from a peer that had been sending heartbeats every few seconds (otak-kvm), or for `LegacyMaxSilenceSeconds` from any peer; any other SocketError name as is. | PeerId, Kind, Pump (Read / Write / KeepAlive / Liveness), Reason (Reset / Aborted / TcpTimeout / WriteTimeout / IdleTimeout / InvalidPacketThreshold / Exception / a SocketError name), SilenceMs, LimitMs, Steady (IdleTimeout), TimeoutMs (WriteTimeout), Exception when one was thrown |
| 1023 | PeerTeardownStepFailed | Debug | A best-effort teardown step failed or timed out. | PeerId, Kind, Step, Exception when it threw |
| 1024 | ControlPacketSendFailed | Debug | A keep-alive or hello control packet could not be sent. | PeerId, Kind, PacketType, Exception |
| 1025 | PacketSkipped | Debug | A received legacy packet failed its magic or checksum check and was skipped. Clipboard drops (6003) count these per transfer. | PeerId, Kind, Outcome (InvalidMagic, InvalidChecksum) |
| 1026 | ReconnectResolveFailed | Information (Trace in a quiet round) | A reconnect round's name lookup failed or timed out (5 s). The round dials the last address that worked instead; with none, it fails with Reason NameResolution. | Host, Error, Fallback (address, or none) |
| 1027 | ReconnectHistoryFailed | Warning | `%ProgramData%\otak-kvm\legacy-endpoints.json` (the control port, scheme and address each outbound legacy peer last connected on) could not be read or written, or some entries were unusable. Reconnects still work; the first round after a start probes every candidate. | Path, Operation (read, written) or Count, Exception |
| 1028 | NetworkChanged | Information (Warning when waking the reconnectors threw) | A burst of network change notifications (address changes, network available / unavailable) settled: logged once per burst, after 1.5 s without a change or at the latest 5 s after the first one. Wakes every legacy and native reconnector (cutting its backoff short) unless no network is available. Logged even without reconnectors, to line up with inbound disconnects. | Changes, SpanMs (first to last change), Kinds (AddressChanged, Available, Unavailable, in first-seen order), Available, Notified (reconnectors woken), Exception |
| 1029 | PowerModeChanged | Information (Debug for StatusChange) | The system suspended or resumed. A resume wakes every legacy and native reconnector; a suspend only marks the time, so the disconnects that follow can be matched to it. StatusChange is a battery / AC change. | Mode (Suspend, Resume, StatusChange), Notified |
| 1030 | SendFailed | Warning (rate-limited per peer) | Sending one event to a peer failed; that event is lost for that peer (reconnecting is the transport's job). | PeerId, Type (event type name), Suppressed, Exception |
| 1031 | SendFailuresSuppressed | Warning | Send failures after the last 1030 that were never reported individually. | PeerId, Suppressed, WindowSeconds |
| 1032 | SendQueueBackedUp | Warning (once per episode) | A session's send queue (legacy or native) holds 256 events: the connection is not keeping up. Mouse moves now merge into the last queued move (the cursor still ends in the right place) until half the queue is written; keys, buttons and everything else are always queued. If a legacy session's writes stay stuck, 1022 WriteTimeout ends it. | PeerId, Kind, Capacity |
| 1033 | InboundRejected | Warning (SubnetPolicy, Error) / Information (the rest) | The legacy listener closed an inbound connection before it became a session. Logged once per source (an IPv4 address, a global IPv6 /64, or a whole link-local address) and 60 s; NotLogged on the next line of that source counts the rejections left out since its previous line. | Endpoint, Reason (SubnetPolicy: refused by the same-subnet policy / SourceCoolingDown: 3 setups from this source failed within 30 s, so it is refused for 30 s / SourceBusy: 2 connections from this source are already in setup / ServerBusy: 4 connections are in setup in all (these three before any setup work) / DetectTimeout: too few bytes to identify the encryption scheme within 10 s, or a PowerToys 0.103 peer that did not finish its stream setup in that time / UnknownScheme: no scheme decoded the first packet, so a different shared key or not MWB / SecurityCodeMismatch: a PowerToys 0.103 (or later) peer with a different shared key; the older schemes cannot tell and report UnknownScheme / ClosedDuringSetup: the client closed or reset during setup / HandshakeTimeout: detected but did not finish the handshake within 10 s / PeerClosed, NonceMismatch, TooManyInvalidPackets: the handshake failed / InvalidIdentification: a PowerToys 0.103 peer with the right shared key sent something other than its machine id and name / Malformed: a PowerToys 0.103 peer whose record failed to authenticate, or was too long, after the stream setup / Reflected: the handshake carried this host's own machine id or nonces, so this host's packets came back (an endpoint that echoes them) or another machine has the same id / Error: unexpected, with Exception), ElapsedMs (since the TCP accept), NotLogged, Exception |
| 1034 | InboundAccepted | Information | The legacy listener finished the handshake with an inbound client; the session goes to the bridge next (1001, or 1007 when rejected). | Endpoint, PeerId, Name, Compat (detected scheme), ElapsedMs |
| 1035 | ReconnectStillFailing | Warning | A reconnect outage is still going on: logged by the failed round that crosses each whole 10 minutes since the outage's first failed round started, while the quiet rounds log at Trace. | Host, Attempt (failed rounds so far), DownForSeconds, Reason (of that round), Error |
| 1036 | NativeInboundRejected | Warning (SubnetPolicy, NotPaired, IdentityMismatch, Error) / Information (the rest) | The native QUIC listener (15201/udp) closed an inbound connection before it became a session. Logged once per Reason and 60 s; NotLogged on the next line of that Reason counts the rejections left out since its previous line. | Endpoint (not when the handshake itself failed: HandshakeFailed, or an Error from the accept), Reason (SubnetPolicy: refused by the same-subnet policy before this host presented its certificate / HandshakeFailed: the QUIC or TLS handshake failed, for example a client certificate that is not paired while no pairing invitation is open (that client also logs NotPaired, with its Endpoint); Error names the exception / NotPaired: the client presented no certificate or one that is not paired, at the TLS handshake while no pairing invitation is open or at its hello while one is (an invitation lets it pair, never start a session) / IdentityMismatch: its hello names another MachineId than the one its certificate was paired as / ServerBusy: 16 connections are already waiting for their first frame / HandshakeTimeout: no first frame within 10 s of the accept / ClosedDuringSetup: the client closed or reset before its first frame / InvalidHello: the first frame was not a hello or pairing request, longer than 4 KiB, or malformed / Error: unexpected, with Exception), Error, ElapsedMs (since the accept: HandshakeTimeout, ClosedDuringSetup, InvalidHello, Error, and NotPaired / IdentityMismatch at the hello), NotLogged, Exception |
| 1037 | UnknownEventSkipped | Warning (once per session) | A native peer sent an event type this build does not know (a newer peer); it is skipped and the session goes on. Later unknown events of that session are skipped without a line. | PeerId, Kind, Type (the envelope type, at most 64 characters) |
| 1038 | NativePairing | Information (Paired) / Warning (Refused, Closed) | A native pairing request on this host (the inviter) ended. Pairing is a SPAKE2 run over the invitation code, which never crosses the wire; every request that reaches the pairing handler while an invitation is open costs it one of its 5 attempts, and the invitation closes when the 5th fails. Refused lines are logged once per Reason and 60 s, with NotLogged. | Endpoint (not on Closed), Outcome (Paired: the joiner proved the code and its certificate is pinned, with PeerId and Name / Refused / Closed: the invitation's last allowed attempt failed, with Attempts), Reason (Refused only. NotEnabled: this host has no pairing service / NoCertificate: the joiner presented no certificate / NoInvitation: no invitation is open, or it expired / AttemptsExhausted: the open invitation has started all 5 attempts / InvalidShare: the joiner's first message is not a valid SPAKE2 share / NotConfirmed: the joiner closed, timed out (10 s) or sent something else instead of its key confirmation; a joiner that typed a wrong code, or a relay in the middle, ends here / ConfirmationMismatch: the joiner's key confirmation did not match / InvitationEnded: the invitation was replaced, cancelled or expired while the attempt ran), AttemptsLeft, NotLogged. Never the code, keys or certificate fingerprints |
| 1039 | SwitchTrace | Information (WindowEnded) / Warning (the session ended first) | What a legacy (MWB) session wrote and read in the first second after this PC switched to that peer (#6: MWB has reset the connection within a second of a switch). Starts when the switch reaches that session's writer; a switch during a running trace is counted in it (Switches). Ends after 1 s (WindowEnded) or when the session ends first; then Outcome is the 1021 / 1022 Reason and this line comes just before that one. Packet types, wire sizes, destination kinds and timing only: never coordinates, key codes or clipboard content. Destination: Peer / Self (that session's machine / this PC), All (255), None (0, which otak-kvm's own Hello and Heartbeat use), Other. InvalidMagic / InvalidChecksum are frames that failed the checks. | PeerId, Kind, Direction (Inbound / Outbound), Outcome, ElapsedMs (switch to outcome), Switches, SentPackets, SentBytes, ReceivedPackets, ReceivedBytes, Packets (the first 16, "+12ms Out Mouse:Move 32B Peer", then "and N more"), Counts (per direction and type, e.g. "In Heartbeat=1, Out Mouse:Move=40") |

### 2xxx routing

| Id | Name | Level | Meaning | Properties |
|---|---|---|---|---|
| 2001 | PeerRegistered | Information | Peer added to the router. | PeerId, Kind |
| 2002 | RoutingDrop | Debug (rate-limited per Reason) | Event dropped by the router. EchoGuard: this machine sent it, it was already seen, or it is clipboard content that came back through another peer. | Reason (EchoGuard / UnknownTarget), Type, Origin, Target, Suppressed |
| 2003 | RoutingDropsSuppressed | Debug | Routing drops after the last 2002 that were never reported individually. | Reason, Suppressed, WindowSeconds |
| 2004 | RouteFailed | Warning (rate-limited per peer) | The bridge failed to route one event from a peer. | PeerId, Type, Suppressed, Exception |
| 2005 | LocalDeliveryFailed | Warning (rate-limited per peer) | Applying a remote event locally failed. | PeerId, Type, Suppressed, Exception |
| 2009 | RoutingDropTrace | Trace (per event, only when the level is enabled) | Event dropped by the router. | Reason, Type, Origin, Target |
| 2010 | InjectionFailing | Warning (once per failure streak) | `SendInput` started rejecting injected input; expected while the workstation is locked or a secure desktop (UAC, Ctrl+Alt+Del) is shown. | Type (event type name), Win32Error |
| 2011 | InjectionRecovered | Information | Injection works again after a 2010 streak. | Failures (events lost in the streak), FailedForMs |
| 2012 | SecureAttentionRequested | Information when sent, Warning otherwise | A peer sent Ctrl+Alt+Del and the agent asked Windows for the secure attention sequence (`SendSAS`). PolicyNotSet means the `SoftwareSASGeneration` policy does not allow services (needs 1 or 3); the keys are then injected as ordinary input, which Windows ignores for SAS. | Result (Sent / PolicyNotSet / Failed), PolicyValue (-1 when absent); Exception when Failed |
| 2013 | PeerSendStalled | Warning | A send to a peer did not complete at once. The router skips that peer (counted in `StalledSkipped`) until the send completes, so input to the other peers is not delayed. Both transports queue sends, so this points at a transport that blocks; once per stall. | Type, PeerId, Kind |
| 2014 | PeerSendResumed | Information | The send behind 2013 completed (a failure is also reported as 1030); the peer gets events again. | PeerId, Kind, StalledMs, Skipped |

### 3xxx switching, ownership and edge

| Id | Name | Level | Meaning | Properties |
|---|---|---|---|---|
| 3001 | SwitchDecision | Information (Warning when reverted) | A switch finished. | Target, Previous, Trigger (Edge / RemoteEdge / Hotkey / Api / SessionLoss / Revert / Unspecified), Result (Committed / RevertedSessionDropped) |
| 3002 | SwitchRefused | Information for NoLiveSession, Debug for the other reasons (first of a streak, then at most once per window) | A switch attempt did not happen. An edge walks past empty slots and machines without a session (no wrap) to the first live machine; NoLiveNeighbour means machines lay beyond the edge but none was connected. | Target (0x00000000 when the edge had no target; for NoLiveNeighbour the nearest machine passed over), Trigger, Reason (NoLiveSession / EasyMouseBlocked / NoNeighbour / NoLiveNeighbour / NoMatrixSlot / MouseButtonHeld: an edge push during a drag, a mouse button still held on the machine that owns the input), Suppressed |
| 3003 | SwitchRefusalsSuppressed | Same level as the matching 3002 | Refusals counted but not logged before the streak ended (a switch committed, or the window elapsed). | Target, Reason, Suppressed |
| 3004 | OwnershipChanged | Information | Cursor ownership changed. | From, To, Cause (the switch trigger) |
| 3005 | SwitchNoChange | Trace (only when the level is enabled) | A switch to the already-active machine was a no-op. | Target, Trigger |
| 3010 | RemoteEdgePush | Debug | A push past the remote screen's edge led to a switch. | Active, Direction, Neighbour, Action (ReturnLocal / MoveOn) |
| 3020 | SessionLossReturn | Warning | The input owner dropped while owning input and no live session with its id remains; control was returned to the local machine. Not logged when a replacement session with the same id already owns input. | PeerId, Name |
| 3030 | HotkeyFired | Information | A global hotkey fired. | Action (an enum name, never a key code) |
| 3040 | HeldInputReleased | Information | Keys or mouse buttons still held were released so none stays down. Switch: the input moved away from Peer (the previous owner); its releases were injected on this PC or sent to Peer. PeerLost: Peer disconnected while keys it pressed on this PC were down; they were released here. DesktopSwitch or a session reason (SessionLock, SessionUnlock, ConsoleConnect, ...): logged next to 3041; keys recorded as held on Peer were released because their key-ups could no longer be seen. | Released (count, never which keys), Peer, Reason (Switch / PeerLost / DesktopSwitch / a SessionSwitchReason name) |
| 3041 | InputStateReset | Information | The input desktop (lock screen, UAC prompt, Ctrl+Alt+Del screen) or the session changed. The hooks see no input meanwhile, so the hook's modifier state was cleared and held keys were released (3040 per machine) to keep a lost Ctrl / Alt release from turning a later key into a hotkey. | Reason (DesktopSwitch or a SessionSwitchReason name), ModifiersWereDown (true when a stale Ctrl / Alt / Shift was cleared) |
| 3050 | InputHookFault | Error (first at once, then at most once a minute per hook) | A low-level hook callback threw. The event went on to Windows and the hook keeps running; Count is the number since the previous report. | Kind (Mouse / Keyboard), Count, ExceptionType, StackTrace (of the first; never the exception message) |
| 3051 | InputHookSlow | Warning (at most once a minute per hook) | Hook callbacks ran for ThresholdMs (100 ms, a third of the 300 ms LowLevelHooksTimeout) or longer. Windows skips a callback that times out and, after repeated timeouts, removes the hook without notice. | Kind, Count, MaxMs, ThresholdMs |
| 3052 | InputHookSilent | Warning for the first reinstall of an outage, Debug for later ones | Windows saw input (GetLastInputInfo) more than 3 s newer than the hooks' last callback while the hook thread's desktop had input, so the hooks were reinstalled. Later attempts back off from 10 s, doubling to 5 min. PumpUnresponsive: the hook thread did not run the reinstall within 2 s (it is stuck); no second one is queued until it has run. | SilentMs, Outcome (Reinstalled / Failed / PumpUnresponsive), Reinstalls (attempts in this outage), Exception when Failed |
| 3053 | InputHookResumed | Information | The hooks saw input again after the 3052 reinstalls; the outage is over. | Reinstalls, SinceReinstallMs |
| 3054 | InputHooksStartFailed | Critical | Installing the hooks threw or did not finish within the deadline (5 s). Input capture did not start; the agent stops and the launcher starts it again. | TimeoutMs, Exception |
| 3055 | ScreenGeometry | Information when PerMonitorV2, Warning otherwise or when the geometry could not be read | Logged once when input capture starts. The agent's manifest declares PerMonitorV2: the hook's points, GetSystemMetrics and SetCursorPos are then all physical pixels. Any other awareness means they disagree at display scaling other than 100%, and edges and the parked cursor are off. | DpiAwareness (PerMonitorV2 / PerMonitor / System / UnawareGdiScaled / Unaware / Invalid), MonitorCount, VirtualLeft, VirtualTop, VirtualWidth, VirtualHeight, PrimaryWidth, PrimaryHeight; Exception when not read |
| 3056 | CursorHideUnavailable | Warning | Logged at start when `HideCursorWhenRemote` is on but the window that hides the local cursor could not be created (or not within 5 s). The cursor then stays visible while another machine has the input; switching works as before. | Exception |
| 3057 | CursorHideFailed | Warning | A request to hide or show the local cursor could not be applied, so the cursor stays as it was until the next request. CursorPosition: the cursor position could not be read. SetWindowPos: the window could not be shown or hidden. WindowThread: the window's thread no longer runs. The agent stopping always shows the cursor, because its window goes with it. | Request (Hide / Show), Step (CursorPosition / SetWindowPos / WindowThread), Win32Error (0 for WindowThread), Exception (WindowThread only) |
| 3058 | MouseCaptureChanged | Information | The mouse hook is installed only while it has a use (#81). Off: no peer is connected and this PC has the input, so Windows no longer wakes the agent for every mouse event; edge pushes are not seen, so no 3002 is logged for them. On: a peer connected (within about 1 s, or when a drag in progress ends) or another machine got the input. The keyboard hook and the hotkeys stay. At start only Off is logged. | State (On / Off) |
| 3060 | EasyMouseMode | Information | Logged once at start: the Easy Mouse mode (#48) the agent uses for screen-edge switching and where it came from. Locked: an environment variable (`OTAKKVM__EASYMOUSEMODE`) or the command line sets it, so neither the App nor the hotkey can change it. Saved: `%ProgramData%\otak-kvm\easy-mouse.json`, written when the App or the hotkey changed the mode. Configured: appsettings or the active profile (default Enable), used when nothing is saved. | Mode (Disable / Enable / Ctrl / Shift), Source (Locked / Saved / Configured) |
| 3061 | EasyMouseModeChanged | Information | The Easy Mouse mode changed; the next screen edge uses it, and it is saved to `easy-mouse.json` for the next start. App: chosen on the App's General page. Hotkey: Ctrl+Alt+E, which swaps Enable and Disable as MWB does. Picking the mode already in use saves it without this event. | Previous, Mode, Source (App / Hotkey) |
| 3062 | EasyMouseChangeRefused | Information | A change of the Easy Mouse mode was not made; the mode stays as it was. Locked: an environment variable or the command line fixes it. UnknownMode: the App sent a name this Service does not know (a newer App). HotkeyNeedsEnableOrDisable: Ctrl+Alt+E only swaps Enable and Disable, as in MWB, so in Ctrl or Shift mode it does nothing. | Source (App / Hotkey), Reason (Locked / UnknownMode / HotkeyNeedsEnableOrDisable), Mode (the mode kept) |
| 3063 | EasyMouseStoreFailed | Warning | `easy-mouse.json` could not be used. Read: the file could not be read or holds no valid mode name, so the configured mode applies; the file is left as it is. Write: the new mode applies until the agent stops, but the next start does not have it. | Path, Operation (Read / Write), Exception |

### 4xxx matrix

| Id | Name | Level | Meaning | Properties |
|---|---|---|---|---|
| 4001 | MatrixPlacement | Debug for Ignored and AlreadyPresent, Information for placements, Warning for NoRoom | A peer was placed in (or found in) the matrix. | PeerId, Name, Placement (placement kind name), SlotX, SlotY (-1 when not placed), Replaced (previous occupant, 0x00000000 when none; for MovedToSameName the disconnected machine of the same name whose slot the peer took, leaving its own slot empty) |
| 4002 | MatrixFailed | Warning | matrix.json could not be used. Read: it is unreadable or not a valid layout (bad JSON, two slots at one place, a machine in two slots, a slot outside the size); a copy was kept as Backup and the layout starts empty. Write: the previous file is unchanged; a save from the App reports WriteFailed, a placement keeps the slot in memory and the next placement writes again. Backup: the copy of an unreadable file failed (then Read follows with Backup empty). | Path, Operation (Read, Write, Backup), Backup (`matrix.json.<UTC yyyyMMdd-HHmmss>.bak`, Read only), Exception |
| 4003 | MatrixPlacementFailed | Warning | Placing a session in the matrix threw. The session stays connected and routes input; placement runs again when it next connects. A file that cannot be written is 4002, not this. | PeerId, Name, Exception |
| 4004 | MatrixSaved | Information for Saved, Merged and Stale, Warning for Invalid and WriteFailed | The App saved the layout. Merged: peers connected while the user edited and were kept (Kept) or did not fit (Dropped). Stale: the edit started from a layout this process does not know (a restart, more than 32 changes since, or an App without revisions); nothing was stored and the App reloads. | Outcome, Width, Height, SlotCount, BaseRevision (the revision the edit started from, 0 when unknown), Revision (stored, or current when nothing was stored), Kept, Dropped, Exception (Invalid) |
| 4005 | MatrixGhostsRemoved | Information | Slots of machines without a name that had not been connected for the retention (7 days) were removed while a peer was placed. Named, connected and this machine's slots are never removed. The last-seen time is kept per slot in matrix.json (`LastSeen`, written at most once a day per machine). | Count, RetentionDays, Ids |

### 5xxx IPC

| Id | Name | Level | Meaning | Properties |
|---|---|---|---|---|
| 5001 | IpcClientConnected | Trace | An IPC client connected (the tray connects for every poll). | (none) |
| 5002 | IpcClientDisconnected | Trace when the client closed the pipe (Reason Closed), Debug otherwise | An IPC client disconnected. | Reason (Closed / Cancelled / Failed / RequestTooLarge / NotifyTimeout), RemainingClients, Exception when Failed |
| 5003 | IpcSwitchRequested | Information | An IPC client asked to move the input (switchActiveMachine). Switched: the input moved; AlreadyActive: the target already had it; Refused: the switcher refused (no live session to the peer); NotReady: the service was still starting; CaptureOff: input capture is off; InvalidRequest: no numeric machineId. The last three are returned to the client as errors. | Target, Result |
| 5004 | IpcClientRejected | Warning | A pipe client from another Windows session (RDP, fast user switching) was refused before it could send anything. The session agent also accepts its launcher (the Service in session 0) by process id, so the liveness check is never refused. | ClientSession (4294967295 when it could not be read) |
| 5005 | IpcAcceptFailed | Warning | Creating or connecting a pipe instance failed; the accept loop waits with exponential backoff and jitter before the next try. | Failures (in a row), RetryDelayMs, Exception |
| 5006 | IpcRequestTooLarge | Warning | A request line passed the limit (14,046,552 characters: room for a clipboard image of 10 MiB in base64); the client gets an error response and the connection is closed. | MaxChars |
| 5007 | IpcNotifyTimedOut | Information | A client did not take a push notification within the timeout and was disconnected so it cannot delay the other clients. | Method, TimeoutMs |

### 6xxx clipboard

Clipboard content is never logged: only its size. For transfers on the
MWB clipboard/file port (15100) neither the label nor the file name is
logged either, since a label carries the file name: only the kind and
the size.

| Id | Name | Level | Meaning | Properties |
|---|---|---|---|---|
| 6001 | ClipboardReceived | Information | Remote clipboard text or an image was handed to the user session (tray app), which sets the clipboard. | Origin, Chars (text) or Bytes (image) |
| 6002 | ClipboardPublished | Information | Local clipboard text or an image from the user session was sent to the peers. | Chars (text) or Bytes (image) |
| 6003 | ClipboardDropped | Warning; Information for NoPeer, and for Unsupported, Superseded and SessionEnded of an image transfer | Clipboard text or an image was not shared. NoPeer: it was copied while no peer was connected; copying it again sends it. TooLarge: text over 1,000,000 characters, or an image over 10 MiB as PNG or over 64 Mi pixels. The App refuses a copy over the character or byte limit itself, without a line here. Undecodable: the data is not the text or the PNG it should be. Unsupported: a transfer on a clipboard port that is neither an image nor a file (inbound push), or content a peer announced that is not an image (inbound pull). UnknownPeer: an image arrived on 15100 from a machine that has no MWB session with this one. The rest are image transfers over 1 MiB between this machine and the clipboard port of an MWB peer. PeerUnreachable: no connection to that port, or an image could not be fetched from it. NotReceived: the peer answered but did not take the pushed image (it refused, closed early, or did nothing for 30 s; an otak-kvm peer also when it could not share it). TransferTimeout: it took more than 60 s. Superseded: newer clipboard content replaced it. SessionEnded: the session with the peer closed first. | Direction (Inbound / Outbound), Reason (Disabled / TooLarge / Undecodable / NoUserSession / NoPeer / Unsupported / UnknownPeer / PeerUnreachable / NotReceived / TransferTimeout / Superseded / SessionEnded), Size (chars for text; bytes for images and for TooLarge / Undecodable on the wire), Kind and PeerId where the line is about one peer |
| 6004 | ClipboardTransferRejected | Warning (SubnetPolicy, TooLarge, Error), Information otherwise | A connection to 15100 ended without a transfer. SubnetPolicy: the address failed the same-subnet gate. SetupTimeout: scheme detection, handshake and header took longer than 10 s. UnknownScheme: no MWB scheme decrypted the first packet (different key, or not MWB). SecurityCodeMismatch: a PowerToys 0.103 (or later) peer with a different key. Unsupported: a PowerToys 0.103 peer asked for this host's clipboard instead of sending its own; otak-kvm does not serve it. Malformed: the handshake or header did not parse, or, from a PowerToys 0.103 peer, a record failed to authenticate or more data came than announced. TooLarge: the header announced more than 100 MB, or a negative size, so nothing was allocated. IdleTimeout: 30 s passed without payload data. TransferTimeout: the transfer passed 10 minutes in all. PeerClosed: the peer hung up early (a PowerToys 0.103 peer: also without saying that the transfer was complete). SourceCoolingDown: 3 setups from this source failed within 30 s, so it is refused for 30 s. SourceBusy: 2 connections from this source are already in setup. ServerBusy: 4 connections are in setup in all, refused before any setup work (as on 1033). The listener keeps accepting after every one of them. Logged once per source (an IPv4 address, a global IPv6 /64, or a whole link-local address) and 60 s; NotLogged on the next line of that source counts the rejections left out since its previous line. | Endpoint, Reason, ElapsedMs, NotLogged, Exception (Error only) |
| 6005 | ClipboardTransferReceived | Information | A complete transfer arrived on 15100 and is handed on (files to 6006, images to 6001, the rest to 6003 Unsupported). | Kind (Text / Image / File / Other), Bytes, PeerId, Name, Compat, ElapsedMs |
| 6006 | ReceivedFile | Information (Saved), Warning otherwise | What happened to a received file. It is written as the user signed in to the agent's session (the installed agent runs as SYSTEM and impersonates that user), so the folder and the file belong to that user. Saved: written under that user's Downloads\otak-kvm (a redirected Downloads folder included); an existing file of the same name is kept and the new one is saved as `name (1).ext` and so on. Folders in the sent name are dropped and only its last part is used. UnsafeName: that part was empty, a reserved device name (CON, NUL, COM1, ...), contained a character Windows does not allow (such as `:`), ended in a dot or a space, or was longer than 240 characters. NoUserSession: nobody is signed in to the session, so the file was not saved. WriteFailed: the user, the folder or the file could not be looked up or written; ErrorCode is the HRESULT (a Win32 error `n` shows as `0x8007` followed by `n` in 4 hex digits, for example 0x80070005 for access denied). In every case but Saved the connection is reset, so an otak-kvm sender reports the file as not received. | Outcome, PeerId, Bytes, ExceptionType and ErrorCode (WriteFailed only; never the message, which names the path) |
| 6007 | ClipboardTransferSent | Information | An image over 1 MiB was pushed to the clipboard port of an MWB peer, which read all of it. | Kind, Bytes, PeerId, ElapsedMs |

### 9xxx health

| Id | Name | Level | Meaning | Properties |
|---|---|---|---|---|
| 9001 | HealthSnapshot | Information | Periodic health snapshot; counters are cumulative since start. | UptimeSeconds, SelfId, ActiveMachine, PeerCount, OccupiedSlots, RoutedIn, RoutedLocal, RoutedOut, EchoDropped, UnknownTargetDropped, DeliveredLocal, DeliveryFailures, SendFailures, StalledSkipped, CommittedSwitches, RefusedSwitchAttempts, Peers[] (Id, Name, Kind, State, Direction, Endpoint), LinksDown, Links[] (Target, Transport, Phase, Error, Since, Attempts), ProcessId, ProcessStartedAt |
| 9002 | HealthSnapshotFailed | Warning | Producing a health snapshot failed (the loop keeps running). | Exception |
| 9003 | DiagnosticsConfigured | Information (Warning when MinimumLevel is not a known level name) | Diagnostics settings in effect, logged once at startup. | Enabled, Directory, MinimumLevel, MinimumLevelValid, HealthIntervalSeconds, RetainedDays, RetainedFileCount, MaxFileSizeMegabytes |
| 9004 | DuplicatePeerSessions | Warning (once per health snapshot while it holds) | Two or more live (not Lost) sessions share one display name, compared case-insensitively. Typically one machine connected both inbound and outbound under different MWB ids, so broadcast input can arrive twice. | Name, SessionCount, Sessions[] (Id, Name, Kind, State, Direction, Endpoint) |
| 9005 | SessionAgentLauncher | Information (Warning when the agent exits, cannot start, misses a liveness check or the status file cannot be written; Error when it survives termination) | The installed Service's session-agent supervision: launcher start/stop, agent started / stopped / exited and the restart delay, console session changes, liveness checks (`getAgentHealth` every 10 s: each miss with its Reason, the answer after misses, the restart after 3 misses in a row) and whether `launcher-status.json` could be written (once per streak). | Pid, Session, From, To, ExitCode, RanForMs, DelayMs, Failures, GraceMs, Reason, Misses, MaxMisses; Exception when a start or stop fails or the status file cannot be written |
| 9006 | SessionAgentLifetime | Information (Error when the stop event or the launcher process cannot be opened) | The session agent's own lifetime: started under the launcher, or stopping because the Service asked (StopRequested) or the launcher exited (LauncherExited). | ParentPid, Session, Reason |
| 9007 | MatrixLayout | Information | The machine matrix, logged right before the first health snapshot and again right before the first snapshot that sees it changed. | SlotCount, Matrix[] (X, Y, Id, Name) |
| 9008 | SessionAgentToken | Information (Warning when the token holds a privilege outside SeChangeNotifyPrivilege, SeTcbPrivilege and SeImpersonatePrivilege, or cannot be read) | The session agent's token privileges, logged once at agent startup like `whoami /priv` (#35). The launcher deletes every other privilege from the agent's token, so a Warning means the agent was started without that restriction. | Privileges[] (name, ` (disabled)` appended when not enabled), Unneeded[]; Win32Error when the token cannot be read |
| 9009 | SelfIdentity | Information (Warning when `machine-id.json` could not be read or written) | This PC's own machine id, logged once at startup (#23). The first start derives it from the MAC of the first adapter that is up and the host name (the derivation earlier versions ran on every start) and keeps it in `%ProgramData%\otak-kvm\machine-id.json`; later starts read it back, so an adapter added later (VPN, Hyper-V) does not change it. A different host name (renamed PC, cloned image) or an unreadable file derives a new one. When Saved is false the id is not kept and the next start derives again. | MachineId, Source (Stored, NewFile, HostRenamed, Unreadable), Path, Saved, Exception |
| 9010 | ProcessPriority | Information (Warning when the class cannot be read or set) | The KVM process's priority class, logged once at startup (#64). The session agent (and the console in development) raises itself to AboveNormal, so a program that keeps every CPU busy at Normal does not starve the hooks, the transports and the IPC; its hook thread runs at Highest. A class already AboveNormal or higher (set by hand) is kept. | PriorityClass, Outcome (Raised, Kept, Failed), Before, Wanted, Exception |
| 9011 | SharedFramework | Information (Warning when the runtime was uninstalled and no installer runs any more) | The installed Service's watch on the .NET runtime it runs on (#67), checked every 10 s. Logged at start with the frameworks it started on (Outcome Watching), then only when the state changes. A framework counts as uninstalled when its `<Name>.deps.json` is gone: Microsoft Update removes the previous patch when it installs a new one, and a process started on it can no longer load anything it had not loaded yet. Waiting: an installer still runs (the uninstall can roll back). Restarting: another release of the same major version is installed, so the Service stops with exit code 1157 (ERROR_DLL_NOT_FOUND) and SCM starts it, and a new session agent, on that runtime 5 s later. NoReplacement: nothing of that major version is left, so it keeps running. Restored: the uninstall rolled back. | Outcome (Watching, Waiting, Restarting, NoReplacement, Restored), Frameworks[] ("Name Version"), Removed ("Name Version"), ExitCode |

## Privacy rules

The diagnostics file is meant to be attached to bug reports, so what it may
contain is fixed:

* **Never logged**: key codes (virtual key or scan code), typed text, clipboard
  text or image bytes, file contents or transferred file names, security codes,
  pre-shared keys, PINs, private keys, certificates, tokens.
* **Allowed**: machine display names, machine ids (hex), IP endpoints
  (address:port), event type names (`MouseMoveEvent`), enum names (a hotkey is
  logged as its action name, for example `SwitchToMachine2`), counters,
  durations.
* Exceptions are logged as text. Their messages and stack traces can contain
  local build paths and, for socket errors, endpoint addresses; review a file
  before sharing it outside the team.
* Hook callback faults (3050) carry the exception type and stack trace only:
  an exception message raised while handling a key can contain its key code.
  The hook callbacks themselves never log; the watchdog reports for them.
* Per-event logging (mouse move at about 1 kHz, every routed packet) is never at
  Information or Debug; it exists only at Trace (2009, 3005), guarded by an
  `IsEnabled` check, and only runs when `MinimumLevel` is `Verbose`.

When adding a log point: pick an unused id in the right range, add it to
`KvmLogEvents.cs` and to the table above in the same change, use a template with
named properties, and keep key codes, text and secrets out of its properties.

## Analysing a diagnostics file

`tools/Analyze-KvmDiag.ps1` (PowerShell 7) reads the file line by line (it never
loads a whole file) and prints a report.

```powershell
# whole log directory, oldest file first (default: %ProgramData%\otak-kvm\logs)
pwsh -NoProfile -File tools/Analyze-KvmDiag.ps1

# one file, only the last two hours
pwsh -NoProfile -File tools/Analyze-KvmDiag.ps1 -Path C:\ProgramData\otak-kvm\logs\diag-20261007.jsonl -Since 2h

# usage
pwsh -NoProfile -File tools/Analyze-KvmDiag.ps1 -Help
```

| Parameter | Meaning |
|---|---|
| `-Path` | A `diag-*.jsonl` file or a directory containing them. |
| `-Since` | Ignore lines before this point: a date-time (`2026-10-07 22:00`) or an age (`90s`, `30m`, `2h`, `1d`). |
| `-OwnerDropWindowSeconds` | How long after the owner's session drops the cursor must be back on the local machine (default 2). |
| `-RefusalThreshold` | Refusals of one switch (same target and reason) that count as "repeated" (default 5). |
| `-Help` | Print the usage block. |

Report sections: per-peer session timeline (attach, detach, pump end, reconnect
rounds with reasons), switch decisions and refusal counts, ownership change
timeline, send failures per peer, health trend, and an **Anomalies** list:

| Flag | Raised when |
|---|---|
| OwnerDroppedWithoutReturn | The machine that owned the cursor detached (not Replaced) and no 3004 back to the local machine, 3020 or 3010 ReturnLocal followed within `-OwnerDropWindowSeconds`. |
| ReconnectLoopFaulted | A 1018 with Reason Faulted. |
| ReconnectLoopStoppedEarly | A 1018 with Reason Cancelled although the log continues for more than 10 s afterwards. |
| ReconnectLoopStalled | After a clean session end (last event a 1016 with Attempt 0) the log ran on well past that delay without the next round (1010) or a stop (1018). During an outage the rounds after the first log at Trace, so a host whose last event is a failed round (1015), its backoff (1016 with Attempt 1 or more) or a 1035 counts as stalled only when the log ran on for more than 15 minutes past it: a live loop logs 1035 every 10 minutes, and one backoff plus one slow round can push it a few minutes later. |
| RepeatedRefusals | At least `-RefusalThreshold` refusals of the same switch (true count including suppressed ones). |
| DuplicateLiveSessions | Event 9004 was logged, or two sessions with the same name were attached at the same time per the 1001 / 1003 events. |

Ad-hoc questions without the script:

```powershell
# every ownership change, one per line
Get-Content diag-20261007.jsonl | Where-Object { $_ -like '*"Id":3004,*' } | ForEach-Object { ($_ | ConvertFrom-Json).RenderedMessage }

# all warnings and errors
Get-Content diag-20261007.jsonl | ConvertFrom-Json | Where-Object Level -in 'Warning','Error' | Select-Object Timestamp, RenderedMessage
```

(`Get-Content` and `ConvertFrom-Json` are fine for a few thousand lines; use the
script for a full day.)

### Triage by symptom

| Symptom | Look at |
|---|---|
| Cursor stuck on a remote machine | 3004 timeline, then 1003 / 1021 / 1022 of that machine, then 3020 (did control return?) |
| The mouse stalls, a switch sends nothing or the peer drops while another program keeps the CPU busy | 3051 MaxMs in seconds and 3052 at that time (the hook thread got no time slice), then 9010 at the last start: PriorityClass below AboveNormal (Outcome Failed) leaves the KVM competing with that program |
| The Service restarted by itself after Windows Update (System event 7024 with "One of the library files needed to run this application cannot be found"), or the tray ended with `FileNotFoundException` for a framework assembly such as `UIAutomationProvider` | 9011 (Restarting: the runtime it ran on was uninstalled and it moved to the installed one; NoReplacement: nothing to move to). The tray restarts itself the same way; its app log has "on a removed .NET runtime" for an exception it did not show |
| The local cursor stays visible while another machine has the input, or stays hidden after control returned | `HideCursorWhenRemote` (off: it is never hidden), 3056 (the window that hides it was not created), 3057 Request / Step (a hide or show failed); a topmost window opened later over the parked cursor shows it too |
| Edge crossing and hotkeys stop working while the service runs | 3052 (the hooks went silent and were reinstalled; 3053 when they work again), 3051 (callbacks ran long, the usual reason Windows removes a hook), 3050 (callbacks threw), 3054 (the hooks never started) |
| Switching does nothing | 3058 State=Off as the last one: no peer is connected, so the edges are not watched. Otherwise 3002 Reason: NoLiveSession (session is down), EasyMouseBlocked (the Easy Mouse mode stops it: see the next row), NoNeighbour (no machine on that edge), NoLiveNeighbour (machines beyond the edge, none connected; Target is the nearest), NoMatrixSlot, MouseButtonHeld (a button is held, or its release was never seen: one click clears it); 3055 (DPI awareness other than PerMonitorV2 shifts the edges under display scaling) |
| The screen edge switches without Ctrl, or only while Ctrl / Shift is held, or never | 3060 Mode / Source at start (Locked: fixed by `OTAKKVM__EASYMOUSEMODE` or the command line; Saved: `easy-mouse.json`; Configured: appsettings or the profile), 3061 (changed later by the App or Ctrl+Alt+E), 3062 (a change refused), 3063 (the file could not be read or written). Choose the mode on the App's General page; Ctrl+Alt+E only swaps Enable and Disable |
| This PC shows up as a new machine on a peer, or its own slot moved | 9009 at that start: Source HostRenamed or Unreadable means the id was derived again; Saved false means it was not kept and can change with the next start (check that the service can write `%ProgramData%\otak-kvm`) |
| Input arrives twice on a remote machine | 9004 and the two 1001 lines (Direction, Endpoint): one machine under two ids. Two sessions under one id are a primary and its standby (1001 + 1008) and deliver once |
| A peer connects but never gets input | 1007 (the bridge rejected the session; Outcome Redial means the reconnector dials again), 4003 (no matrix slot was saved), 1001 / 1008 PeerId of an MWB peer changing on every connection (a version without #46 took the random Handshake id) |
| A saved layout is not what the App showed, or the layout came back empty | 4004 Outcome (Merged: peers that connected during the edit were added; Stale / Invalid / WriteFailed: nothing was stored), 4002 Operation Read with Backup (the old file is kept there) or Write |
| A machine moved or disappeared from the layout | 4001 Placement ReplacedSameName / MovedToSameName (a reconnect under a new id took the slot of its disconnected namesake; Replaced names it), 4005 (a nameless machine away for 7 days was removed) |
| A peer cannot connect to this machine | 1033 Reason for its address (SubnetPolicy, UnknownScheme or SecurityCodeMismatch for a different security code, HandshakeTimeout; SourceCoolingDown after 3 failed setups in 30 s, let in again 30 s later); no 1033 or 1034 at all means the connection never reached the listener (firewall: the installer allows domain and private networks only, so a network Windows calls public blocks it; port; address) |
| A native (otak-kvm) peer cannot connect or pair with this machine | 1036 Reason (SubnetPolicy; NotPaired: its certificate is not paired, so pair again; IdentityMismatch: its MachineId changed since pairing (another network adapter or host name) or another machine presents its certificate, so pair again; HandshakeFailed: logged with NotPaired for an unpaired certificate, or for a pairing attempt while no invitation with attempts left is open; ServerBusy; HandshakeTimeout; InvalidHello); 1038 for pairing (NotConfirmed: a wrong code, or a relay in the middle; NoInvitation / AttemptsExhausted / Closed: open a new invitation); no 1036 or 1038 at all means the connection never reached 15201/udp (firewall, port, address) |
| A peer keeps reconnecting | 1015 Error text, 1016 DelayMs, 1021 / 1022 for the previous session; during a long outage one 1035 every 10 minutes (set `MinimumLevel` to `Verbose` to see every round) |
| A configured PC never connects (tray icon red) | 9001 `Links[]` of that Target: Phase, Error and Since say what fails and since when; then that host's 1015 lines for the exact text. A listener that did not start is a 1xxx / service Error line at start (the tray names the port) |
| The session agent restarted | 9001 `ProcessId` / `ProcessStartedAt` changed between snapshots (the analyser marks the row `*restart`) |
| The tray says the agent is restarting or does not respond | 9005 in `service-*.log`: "did not answer the liveness check" (Reason: no answer, another pid, hook thread not responding) and "stopped after 3 missed liveness checks"; `logs\launcher-status.json` holds the launcher's current phase |
| Sessions dropped all at once | 1029 Mode Suspend / Resume and 1028 NetworkChanged just before the 1003 lines |
| Input is slow or lost to one peer | 1030 / 1031 counts per peer, 1032 (the connection fell behind), 1022 Pump |
| A peer drops right after the cursor moves to it | 1039 of that peer: Outcome (Reset: its MWB closed the socket), ElapsedMs, and Packets / Counts (what this PC sent first, any InvalidMagic from it); compare with the peer's MWB log at the same time. A WindowEnded line of an earlier switch shows what a switch that worked looked like |
| Why did a session end | 1022 Reason (Reset / TcpTimeout / WriteTimeout / IdleTimeout) or 1021 StreamEnded of that peer (1021 PairingRemoved: its pairing was removed on this machine); 1014 DetectedBy SocketPoll means the reason was not seen |
| Is the service alive and routing | 9001: `RoutedIn` / `RoutedOut` rising between snapshots |
