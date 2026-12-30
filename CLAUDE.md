# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project summary

otak-kvm is a Windows-only software KVM that aims to replace Microsoft Mouse
Without Borders (MWB) while retaining wire-level compatibility with it.
The full rationale and architecture live in [`docs/DESIGN.md`](docs/DESIGN.md).
Read that before making non-trivial design decisions — this file is the
operational crib sheet, not the source of truth.

Runtime: **.NET 10 GA**, SDK `10.0.303` pinned via `global.json`
(`rollForward: latestPatch`). `Directory.Packages.props` uses central package
management, so add package versions there, not in csprojs. Every project
commits a `packages.lock.json` (with a `win-x64` graph for the MSI publish):
after a package change run `dotnet restore` and commit the changed lock files,
or CI fails (a locked restore, then a check that no lock file is new or
changed, because `--locked-mode` quietly writes a missing one). `build-msi.ps1`
publishes in locked mode too.
CI also fails on a known-vulnerable package (`build/audit-packages.ps1`).
Adopt only versions published at least 3 days ago (Dependabot waits that long).

## Common commands

All commands run from the repository root unless noted.

```bash
# Build the whole solution
dotnet build

# Run all tests (Core currently has the only populated test project)
dotnet test

# Run a single test class / single test
dotnet test tests/OtakKvm.Core.Tests/OtakKvm.Core.Tests.csproj --filter "FullyQualifiedName~MachineMatrixTests"
dotnet test tests/OtakKvm.Core.Tests/OtakKvm.Core.Tests.csproj --filter "FullyQualifiedName=OtakKvm.Core.Tests.PacketRouterTests.DispatchRemote_DoesNotEchoBack"

# Run the WPF tray app (sideload, user session)
dotnet run --project src/OtakKvm.App

# Run the Windows Service host in foreground console mode (for dev)
dotnet run --project src/OtakKvm.Service
```

Installer (per-machine MSI with the Service registered as LocalSystem;
needs WiX v5 + Firewall/NetFx/Util 5.0.2 extensions, output under
`build/installer/output/`, bump `-Version` for each reinstall):

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File build/installer/build-msi.ps1 -Version 0.1.2
```

`-CertificateThumbprint` + `-TimestampUrl` sign the payload and the MSI
(optional, both or neither). MSI properties: `AUTOSTART=0` (no Run entry
for the tray; not remembered, so pass it again with every update) and
`KEEPDATA=1` (uninstall keeps `%ProgramData%\otak-kvm`); details in
`docs/DESIGN.md` §12. Without the .NET 10 Desktop Runtime (x64) the
MSI stops with a download link before it copies a file, and never stops an
uninstall (#79); when the target framework moves, move `Version` and the
message in `Product.wxs` too (`InstallerContractTests` fails otherwise).

The service installs as a real Windows Service via
`Microsoft.Extensions.Hosting.WindowsServices`; during development just run it
from the console. Logs go to `%ProgramData%\otak-kvm\logs\service-*.log`.

## CI and the Actions budget (#69)

The account is on GitHub Free: 2,000 Actions minutes a month, shared by all
of its private repositories. Once they are used up GitHub starts no job
until the next month (a run fails in seconds with a billing annotation),
and the owner does not pay for more. So CI runs once per pull request:

- Open the PR as a draft (`gh pr create --draft`); drafts skip the CI and
  Release jobs. Push everything the PR will hold, memory notes included,
  then `gh pr ready` once the local verification passed: that starts the
  one run. `paths-ignore` looks at the whole PR, so a later memory-only
  push still runs CI again.
- A push to master runs no CI. A PR run tests the PR merged into master as
  of that run, so when another PR merged since, `gh pr update-branch <pr>`
  before merging. `gh workflow run ci.yml --ref <branch>` starts a run by
  hand.
- A PR that changes only `.claude/**`, root `*.md`, the docs no test reads,
  `specs/**`, `LICENSE` or `.github/dependabot.yml` runs no CI (the list is
  in `ci.yml`; tests read `docs/LOGGING.md` and the installer files).
  Dependabot proposes monthly, one PR per ecosystem.
- When Actions starts no job, run the `ci.yml` steps locally on the PR head
  and release from a local build (`.claude/memory/rules.md` [release]).

## Architecture (big picture)

Three facts make this codebase unusual and should inform every change:

**1. Two transports, one event type.**  otak-kvm speaks both its own QUIC-based
protocol (`OtakKvm.Transport.Native`) and the MWB 2008-vintage TCP protocol
(`OtakKvm.Transport.Legacy`) at the same time. Everything upstream of the
transports works with a single canonical type hierarchy defined in
`src/OtakKvm.Core/InputEvent.cs`. Each transport is responsible for
serializing to/from `InputEvent` on its own wire format. **Never** leak
protocol-specific types (MWB `DATA`, QUIC envelopes) past the transport
boundary — the Bridge layer would break.

**2. The host is a bridge.**  An otak-kvm instance can simultaneously route
events between a Native peer and a Legacy peer (e.g. Win11 talks QUIC to
another Win11 box while speaking MWB TCP to a Windows XP machine running
MWB 1.x). Routing lives in `OtakKvm.Core/PacketRouter.cs`, which uses an
origin-id + timestamp + sequence TTL cache (`OriginCache`, default 2s) and
drops remote events whose origin is this host, to prevent A→B→A echo when a
host is bridging. Timestamps only have millisecond resolution, so the
router numbers local events (`InputEvent.Sequence`) and the Legacy transport
copies MWB's `DATA.Id`; local events are never checked against the cache.
Clipboard content loses origin, timestamp and sequence on every MWB hop, so
`OtakKvm.Core/ClipboardLoopGuard.cs` recognises a loop by content hash
instead, and only while more than one peer is connected. When you add a new event type, make
sure both transports can round-trip it and that the router dispatches it
correctly in all three cases: local-originated broadcast, local-originated
targeted, and remote-originated forwarding.

**3. MachineId is intentionally MWB-compatible.**  `MachineId` is a 32-bit
integer derived via `SHA256(mac || hostname)[0..4]`. This collides with
MWB's identifier scheme on purpose — otak-kvm peers must be indistinguishable
from MWB peers inside an MWB machine pool. Do not widen it to 64-bit
without an explicit design decision. The service derives its own id once
(first adapter that is up + host name) and keeps it in
`%ProgramData%\otak-kvm\machine-id.json` (`SelfIdStore`, 9009, #23); it is
derived again only for a different host name or an unreadable file, so a
VPN or Hyper-V adapter added later does not change it.

### Process topology

- **`OtakKvm.Service`** is one exe with three roles (`Program.cs`):
  - installed Windows Service (`LocalSystem`, session 0): only
    `SessionAgent/SessionAgentLauncher`. Session 0 hooks see no user input
    and `SendInput` reaches no user desktop, so it starts a copy of itself
    as SYSTEM in the console session (`WtsSessionAgentHost`: a copy of
    its token that keeps only SeChangeNotify / SeTcb / SeImpersonate
    (`AgentToken`, #35; the agent logs what it holds as 9008) +
    `TokenSessionId` + `CreateProcessAsUser` on `winsta0\default`,
    MWB's design), restarts it with backoff (also after 3 missed
    `getAgentHealth` liveness checks, one every 10 s), moves it on a
    console session change, and writes its phase to
    `%ProgramData%\otak-kvm\logs\launcher-status.json`, which the tray
    reads together with the SCM state while the pipe is down (#15);
  - session agent (`--agent-stop-event=` / `--agent-parent=` args): owns
    `PacketRouter`, input hooks, transports and the named-pipe IPC; stops
    when the launcher signals or exits (`AgentLifetimeWatcher`); one at a
    time via `Global\otak-kvm-agent`;
  - plain console (`dotnet run`): the whole KVM directly, as before.
  Secure desktop (UAC / Winlogon) input is not followed yet. Both KVM roles
  raise the process to AboveNormal at start and run the hook thread at
  Highest (`KvmProcessPriority`, 9010, #64), so a program that keeps every
  CPU busy does not starve the hooks and the transports.
- **`OtakKvm.App`** is the WPF tray/UI process that runs in the user session
  and talks to the service via `OtakKvm.Ipc`. It does not touch transports
  or input hooks directly.

IPC between them is a named pipe `\\.\pipe\otak-kvm.service` (JSON-RPC 2.0)
with **bidirectional push** — the server runs `NotifyAsync(method, params)`
to send unsolicited notifications (e.g. `hotkeyFired`) and the client's
background read loop dispatches them to `NdjsonRpcClient.NotificationReceived`
/ `OtakKvmServiceClient.HotkeyFired`. TrayHost keeps a persistent push
client alive with a 10 s ping heartbeat. The App only observes and issues
control commands; input events never cross the pipe.

### Port map

| Port | Role | Dev override |
|---|---|---|
| 15100/tcp | MWB clipboard + file-transfer subconnection | `LegacyClipboardPort=15198` in `appsettings.Development.json` |
| 15101/tcp | MWB main control channel | `LegacyListenPort=15199` |
| 15201/udp | Native QUIC | — |

15100 is privileged-looking on some Windows hosts (`WSAEACCES 10013`
bind error); dev builds move clipboard to 15198 to avoid the collision.

The MSI's firewall exception (Service exe only) and `install-service.ps1`
cover the domain and private profiles, never public (#33): a machine on a
network Windows calls public gets no inbound connections. Both MWB
listeners admit connections through `Server/InboundThrottle.cs` before
any key derivation.

`appsettings.Development.json` is local-only (git-ignored, excluded from the
MSI) because it may hold a security code; copy
`docs/appsettings.Development.example.json` to start one. Settings set by
environment variables or the command line win over the active profile and
show up as "locked" in the App (`ServiceConfiguration`).

### Project layout (non-obvious bits)

| Project | Notes |
|---|---|
| `OtakKvm.Core` | Pure `net10.0`, no Windows types. Keep it that way so tests run fast and the door to future cross-platform work stays open. |
| `OtakKvm.Transport.Native` | QUIC via `System.Net.Quic`, mDNS via `Makaretu.Dns.Multicast`. |
| `OtakKvm.Transport.Legacy` | MWB binary protocol. `DATA` struct uses `[StructLayout(LayoutKind.Explicit, Size=…)]` because the byte layout must match 2008-era MWB — do not refactor into "cleaner" records without confirming byte-compatibility. |
| `OtakKvm.Bridge` | Pumps `InputEvent`s between `IPeer`s. Only place allowed to see both `Transport.Native` and `Transport.Legacy`. |
| `OtakKvm.Input`, `OtakKvm.Ipc`, `OtakKvm.Service`, `OtakKvm.App` | All target `net10.0-windows10.0.19041.0`. The `-windows10.0.19041.0` suffix is required; a bare `net10.0-windows` TFM combined with `SupportedOSPlatformVersion=10.0.19041.0` fails the SDK check. |

### UI

The WPF App uses **WPF-UI (Wpf.Ui)** for Fluent-styled controls and
**H.NotifyIcon.Wpf** for the tray icon. `TrayHost` owns a single persistent
`TaskbarIcon` for the app lifetime (MWB's `frmScreen` pattern). Closing
`MainWindow` destroys it (the app stays in the tray; the window is rebuilt on
next open so its memory is released) — exit is driven by the tray
context menu. When the user wants a specific page, call
`MainWindow.NavigateTo(nameof(Views.PagesXxxView))`.

## Reference: Mouse Without Borders source

MWB (MIT licensed) is the primary reference for the Legacy transport and
for input hook / tray UX behaviour. Expect to consult it often.

- Shallow clone lives at `%USERPROFILE%\tmp\mwb-src` (outside this repo).
- Key files: `App/Core/DATA.cs` (packet struct), `App/Core/PackageType.cs`
  (57 packet types), `App/Core/Encryption.cs` (AES-CBC + magic number),
  `App/Class/SocketStuff.cs` (connect/reconnect loop), `App/Class/InputHook.cs`
  (WH_MOUSE_LL / WH_KEYBOARD_LL), `App/Form/frmScreen.cs` (NotifyIcon usage).
- The packet format has been stable since 2008, so MWB 1.x (XP SP3) is
  still a supported interop target — see `docs/DESIGN.md` §6.2. PowerToys
  0.103 (tag v0.103.3551) replaced the encryption and the handshake.
- When porting MWB code, preserve the MIT attribution in `LICENSE`
  (already present).

## Working on features

Milestones M0–M8 are complete, and the MWB 2.2.1 Settings-form parity
work (cursor handoff, hotkeys, Easy Mouse, ALL PC, clipboard image,
same-subnet gate, log viewer, IP mappings, file-transfer D&D, tray
state icons, hotkeys reference) landed on top of M8. Before writing a
"new" feature, grep for the subsystem first — there's a good chance
something already exists:

- Cursor handoff / edge cross: `OtakKvm.Input/State/EdgeDetector.cs`,
  `State/MonitorLayout.cs` (per-monitor edges and the park point, #37),
  `Switching/MachineSwitcher.cs` (also refuses an edge push during a
  drag), `State/CursorOwnership.cs`; `OtakKvm.Service/app.manifest`
  makes the agent PerMonitorV2 DPI aware, and 3055 logs what it got;
  `Switching/CursorCloak.cs` hides the local cursor while another machine
  has the input (a window under the cursor; `ShowCursor` cannot, #21)
- Hotkeys: `OtakKvm.Input/Hotkeys/HotkeyProcessor.cs` (11 hardcoded
  combos; `HotkeysView` is currently read-only reference)
- Mouse hook only while a peer is connected or has the input (#81, 3058):
  `InputEngine.AttachPeerPresence` + `UpdateMouseCapture`, asked every second
  by `Hooks/HookWatchdog.cs`; the keyboard hook always stays
- Easy Mouse mode (#48): `OtakKvm.Service/EasyMouseSetting.cs` owns it
  (env/cmdline lock > `%ProgramData%\otak-kvm\easy-mouse.json` >
  appsettings/profile; set from the App's General page through
  `setEasyMouseMode`; Ctrl+Alt+E swaps only Enable and Disable, as MWB);
  `OtakKvm.Input/State/EasyMouseState.cs` reads it on every edge hit
- MWB clipboard / file transfer: `OtakKvm.Transport.Legacy/Clipboard/`
  (header + handshake + channel client/server). Text and images up to 1 MiB
  go inline on the 15101 control connection (`LegacyClipboardFraming`); a
  larger image is pushed to the peer's 15100 instead, never announced
  (`LegacyImageChannel.Push`), and an image a peer announces is pulled from
  its 15100 (`LegacyClipboardPulls`, one pull per machine, newest
  announcement wins). The 15100 server's limits (100 MB, setup / idle /
  whole-transfer deadlines, 4 at once) are `LegacyClipboardLimits`;
  `OtakKvm.Service/ReceivedTransferHandler.cs` saves `file:*` labels
  through `ReceivedFileStore` (safe name, never overwrites) into the
  signed-in user's `Downloads\otak-kvm\`; the installed agent (SYSTEM)
  writes it as that user through `ReceivedFilesLocation.cs`
  (`WTSQueryUserToken` + impersonation). `FileUploadHandler` pushes files
  (handshake 79, label `file:\name`, #78) to otak-kvm and MWB alike, over the
  route of the live session (`LegacyPeer.ClipboardRoute`) or else the
  configured one. A send succeeds only once the peer has read everything and
  closed; a reset or 30 s of silence is `LegacyTransferNotReceivedException`,
  and our listener resets when a transfer was not kept. Upload errors reach the
  App as `FileUploadFailure` messages. Text and files over the pull path,
  sending our own announcement, and answering `ClipboardAsk` are not
  implemented.
- MWB encryption schemes (#76): the four `MwbCompat` values (versions in
  `docs/PROTOCOL-LEGACY.md` §16.1). `Crypto/MwbSecureStreams.cs` is the only
  place that picks one: the listeners accept all four and never change scheme
  within a connection, `OtakKvm.Service/LegacyCompatPlanner.cs` orders the
  dials. PowerToys 0.103+ (`Crypto/MwbAuthenticatedStream.cs`, §7.5) also has
  its own control handshake (§10.5) and an end-of-writing rule on 15100 (§12).
- Clipboard image write-back (App): `OtakKvm.App/ClipboardSharing/UserClipboard.cs`
  sets `CF_DIB` (`DataFormats.Dib`) and the registered `PNG` format itself
  rather than `Clipboard.SetImage`, because WPF puts empty bitmap entries on
  the clipboard without error when the `BitmapSource` was decoded off the
  UI thread.
- Profiles / matrix persistence: `OtakKvm.Service/{ProfileStore,MatrixStore}.cs`
- Subnet gate: `OtakKvm.Transport.Native/Validation/SubnetValidator.cs`
  (wired into the QUIC, Legacy control and 15100 clipboard accept paths):
  each Up interface address's `PrefixLength` (IPv4 and IPv6), mapped
  IPv4 compared as IPv4, link-local only on the interface whose scope id
  it arrived with; the NIC list (`LocalAddressSnapshot`) is cached until
  `NetworkChange` reports a change
- .NET runtime removed by Microsoft Update (#67):
  `OtakKvm.Core/Runtime/SharedFrameworkWatch.cs` (a framework's deps.json
  from `APP_CONTEXT_DEPS_FILES` that is gone = uninstalled; waits while
  `WindowsInstallerActivity` sees `Global\_MSIExecute`), then the tray
  relaunches (`OtakKvm.App/RuntimeRemovalRelaunch.cs`, the #50 path) and the
  installed Service stops with 1157 for SCM recovery
  (`OtakKvm.Service/SharedFrameworkMonitor.cs`, 9011)
- Update button (#86): `OtakKvm.App/Updates/`. `AppUpdater` (one for the
  tray and `AboutView`) checks from the 5 s tray poll when `UpdateSchedule`
  says so and installs only on the button; `LatestRelease` decides which
  release counts, `GitHubReleases` returns the checked MSI as an open handle
  that must stay open until `MsiInstaller` ended. release.yml's tag and MSI
  names are part of that contract. Never install unattended (no signature)
- Tray after an MSI upgrade (#50): `OtakKvm.App/InstalledVersionWatch.cs`
  (each new Service connection in `TrayHost` arms one check; it waits for
  `Global\_MSIExecute`, then compares the informational version read from
  the App's dll file itself with the one at start; `FileVersionInfo` would
  answer from the loaded module and never see the new build) and
  `AppLaunch.TryStartReplacement`
  (`--replaces-running`, 15 s mutex hand-off). Restart Manager does not
  restart the tray for an elevated `msiexec /qb` (event 10010)

Style knobs: `Directory.Build.props` sets `TreatWarningsAsErrors=true` but
relaxes style analyzers (`EnforceCodeStyleInBuild=false`). If you tighten
analyzers, update `.editorconfig` rather than per-project csprojs.

## Known parallel-test flakes

One test flakes under heavy-CPU parallel `dotnet test` runs but passes
every time when run in isolation. Do not "fix" it by disabling
parallelism or rewriting the transport — rerun the single test and
move on:

- `OtakKvm.Transport.Legacy.Tests.LegacyReconnectorTests.Reconnector_ReconnectsAfterServerDrop`

The Reconnector case has already been hardened once (`LegacyReconnector`
uses `Socket.Poll` liveness + fire-and-forget dispose on hung read
pumps). The remaining flakiness is test-harness scheduling under
load, not a production bug.

`PairingFlowTests` used to be listed here too. Its flakes were a real
race, not scheduling: the inviter closed the QUIC connection right after
answering, which aborts the joiner's read. `NativeQuicServer` now waits
for the joiner to close first, and
`PairingResponse_StaysReadable_WhenTheJoinerReadsLate` pins that down. A
new failure in any other test is worth investigating before rerunning.

`Reconnector_FindsTheInviterAgain_AfterItRestarts` was a real bug too: a
disposed server left the sessions nobody had read from `AcceptedPeers`
open, so the joiner stayed connected to a server that was gone. Both
servers now close them (`DisposeAsync_ClosesAnAcceptedPeerNobodyRead`).
CI runs on two cores; to reproduce a CI-only failure, run the tests from
cmd under `start "" /affinity 3 /wait /b dotnet test --no-build …` (with
`MSBUILDDISABLENODEREUSE=1`) and loop the failing test, rather than
rerunning on all cores.

## Tray icon gotcha

Set `TaskbarIcon.Icon`, never `IconSource`. The `IconSource` setter reads
the backing URI again on every change: a `BitmapImage` built from
`StreamSource` NREs inside the library, and one backed by a file in
`%TEMP%` throws into the dispatcher once that file is gone. `TrayHost.ShowState`
therefore hands over an icon drawn in memory (`TrayIconRenderer`), a new one
each time because the library disposes the icon it replaces.

H.NotifyIcon raises the tray events (`TrayLeftMouseUp` and the rest)
inside its message window's window procedure, which catches nothing: an
exception there ends the App with `0xc000041d` and no log entry (#52).
Tray icon clicks therefore go through `TrayIconClicks`, which only queues
each action on the dispatcher and opens the menu itself
(`MenuActivation = None`). Never subscribe a tray event that does real
work directly; add it there.

## Estimates are ~350x inflated vs. Agentic Coding

The per-milestone durations in `docs/DESIGN.md` §15 were sized for a
human engineer working solo in a normal workweek (M1 = 1w, M2 = 3w,
etc). When executed via Agentic Coding (Claude Code driving the edits,
commits, and tests directly) the observed ratio has been **roughly
350x**: M1 + M2 combined was estimated at 4 weeks (160 h) and completed
in **26 minutes** of wall-clock time across 7 commits (git log between
`f1e991c` and `9c90827`).

Use this when reading the schedule table:

- Treat the `期間` column as a **scope indicator**, not a time budget.
  "3 weeks" means "roughly as much design + implementation + test work
  as a human would do in 3 weeks."
- For Agentic sessions, project **M3-M8 remainder (13 weeks) ≈ 2-3 hours
  of wall-clock time** if the work stays within the same loop (mostly
  .NET code + tests + docs). M4 (Win32 input HAL) and M7 (UI polish)
  will pull the ratio down because they require hardware-in-the-loop
  validation that can't be automated from the conversation.
- Do not pad estimates to match the original table when the user asks
  "how long will this take" — quote the realistic wall-clock figure and
  note the scope.
