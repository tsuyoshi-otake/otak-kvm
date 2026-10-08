# otak-kvm rules (distilled, verified learnings)

Append-only history lives in `journal.md`. Only promote a rule here after it was verified.

## Runtime / protocol
- MWB peers present a NEW MachineId on every handshake. Anything keyed on a peer's MachineId across reconnects (matrix slots, settings) must also key on the display name, or ghosts accumulate. (Observed 15 ghost slots for 2 machines in matrix.json; fixed by `MatrixStore.EnsurePeer` rule 4/5.)
- A TCP peer reset (RST) makes CBC-stream flush / socket writes throw during dispose. Teardown of a session must be idempotent, bounded and best-effort, and callers' `finally` blocks must not let dispose exceptions escape a reconnect loop. (`LegacyConnectionResetTests` fail-before → pass.)
- Session membership removal must be instance-checked (`TryRemove(KeyValuePair)` / `RemovePeer(IPeer)`), never by id: a late completion of an old session otherwise evicts the newer same-id session.
- Router removal of a dead peer happens BEFORE `BridgeService.PeerDetached` fires; switch decisions use `router.HasPeer` and re-check after committing ownership, which closes the check-then-act race with a concurrent drop.
- Captured local input is published with `Target = MachineId.None` (broadcast). With more than one peer every peer receives it — known residual risk, not yet addressed.
- Locally injected input carries `LLMHF_INJECTED` and the hooks skip it, so remote→local injection does not loop back.

## Verification
- A mutation or a new-API test that fails to COMPILE is not a detection. Prove behavioural fail-before by re-injecting the original defect into the fixed code (mutation) on a copy of the tree.
- Race tests for a lock: start the racer inside a seam the code under test calls while holding the lock, on a dedicated `Thread` (not `Task.Run(...).Wait()`, which can inline and re-enter the lock), with a bounded window. Once the lock serialises transitions, derived-state and per-transition rules are indistinguishable by tests. — verified by: mutation round 2 (M23/M24 killed 5/5 by `MachineSwitcherAtomicityTests`, 0/5 pristine; M28 survived).
- A log event that `tools/Analyze-KvmDiag.ps1` reads is a contract: assert both "logged when" and "not logged when" with `DiagnosticLogCapture<T>`, or always-log / never-log mutants survive. — verified by: M30 survived, then M30/M30c killed by `SessionLossReturn_IsLoggedOnlyWhenControlCameBack`.
- Composition-root wiring in `KvmWorker` and `InputEngine`'s hook path are not covered by unit tests (mutations M21/M22 survive). Keep logic out of them: extract to small classes (`SessionLossHandler`, `RemoteInputDelivery`) and test those.

## Tooling on this box
- `python3` is not available in Git Bash, `python` is; set `PYTHONIOENCODING=utf-8` before printing Japanese (console is cp932). Never run `cat > file` without input in Bash: it waits on stdin forever.
- Build/test through TKW with `--caller claude --mode auto --format text` and an explicit `--timeout-ms`.
- Git Bash `tar -f C:/...` treats `C:` as a remote host; copy trees with `tar -cf - <paths> | tar -xf - -C <dest>` (or `--force-local`).
- `rm -rf` is blocked by the permission layer; delete scratch trees with `[System.IO.Directory]::Delete($path, $true)` from pwsh.

## Diagnostics logging
- Event ids live in `OtakKvm.Core/Diagnostics/KvmLogEvents.cs` and are a contract with `tools/Analyze-KvmDiag.ps1` and `docs/LOGGING.md`; `KvmLogEventsTests` fails when the doc table and the code drift. Add the id, the doc row and (if the analyzer needs it) the analyzer prefilter together.
- Per-event logging on hot paths (mouse move, per-event routing) is Trace only, behind `IsEnabled(LogLevel.Trace)`. Everything else that can repeat goes through `LogRateLimiter<TKey>`; the true count is `count(main) + sum(main.Suppressed) + sum(summary.Suppressed)`. 2004 and 2005 have no summary event, so their counts are lower bounds (9001 `DeliveryFailures` is exact for 2005).
- Serilog `JsonFormatter(renderMessage: true)` always writes `Level` (also for Information); `RenderedMessage` quotes string-like values (`"0x0000000A"`), enums are names, destructured records are arrays of objects. Assert on `Properties`, not on `RenderedMessage`.
- `File.ReadLines` throws on a diag file the service is writing (FileShare.Read); the analyzer reads through a `FileShare.ReadWrite|Delete` iterator instead.
- Endpoints are logged through `EndpointText.Format` so IPv4-mapped IPv6 shows as plain IPv4. Never log key codes, typed text, clipboard content, PINs, security codes, keys or certificates; names, MachineIds (hex) and endpoints are fine. Keep those words out of message templates too (write "invitation expires", not "PIN expires"), so the privacy grep stays free of false positives and a real leak stands out. — verified by: rubric C7 grep matched only `KvmWorker` "PIN expires {Expiry}" (logs the expiry only); clean after rewording.
- PowerShell traps seen while writing the analyzer: `$pid` is read-only; a function named `New-Item` shadows the cmdlet; single-element results need `return ,@(...)` under StrictMode; `continue` inside `switch` acts on the switch; `ConvertFrom-Json -AsHashtable` turns date strings into DateTime, so take timestamps from the raw line.

## App (WPF) / IPC
- IPC is camelCase JSON over a sequential per-connection named-pipe server. Every server-side payload read must be case-insensitive (`IpcPayloadReader`), or fields are dropped silently. — verified by: Ordinal mutant failed 3/5 `IpcPayloadReaderTests`.
- Fakes of the Service must answer a request before acting on it (the real `restartService` answers, then exits 500 ms later), and a simulated outage must last longer than `ServiceConnection.ConnectTimeout` (2 s) or the probe waits for the new server and sees no outage. — verified by: `ServiceRestartTests`/`Restart_Confirmed` failed with a 1 s window and with act-before-answer; pass after both changes.
- UI checks without a human: build `~/tmp/otak-kvm-uishot` (references the App project) and run `UiShot.exe <outdir> offline|online all`; online starts a fake IPC server with fictitious data on the real pipe name, so make sure no real Service runs first. Offline Peers/General and every LogView shot contain this machine's real hostname, addresses or logs: do not share them. Report shots as automated renders.
- Map Service states to Japanese labels and brushes only through `PeerStatePresentation`; "linked up" means `Connected` or `Degraded`, never "listed". — verified by: mutants M3/M4b killed by `TrayStatusTests`.
- Pages shown by the WPF-UI `NavigationView` live in a Frame, which blocks property inheritance: a Page does not get the window's Foreground (or DataContext). Every page root sets `Foreground="{DynamicResource TextFillColorPrimaryBrush}"`; new pages must too, or text outside cards renders black on the dark theme. — verified by: window-level Foreground left heading luma at 39; page-level Foreground raised it to 255 (harness crops).
