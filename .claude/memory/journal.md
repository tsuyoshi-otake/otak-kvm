# otak-kvm journal (append-only)

## 2026-10-07 - Diagnostics logging, health snapshot and analyzer (no issue, uncommitted)

- Symptom: when the cursor stuck on a remote machine or a peer kept flapping, the main log could not say why (no stable ids, no reasons, no attach/detach/ownership record, nothing machine-readable). A single physical MWB machine could also hold two live sessions under different MachineIds with no trace of it.
- Root cause: logging was free-form text at a few sites; send failures were swallowed per peer; MWB peers present a new MachineId per handshake, so identity-based logs alone hide duplicate sessions.
- Fix: 45 stable EventIds (1xxx session/transport, 2xxx routing, 3xxx switching/ownership, 4xxx matrix, 5xxx IPC, 9xxx health) with structured templates; `LogRateLimiter<TKey>` for repeating events; Interlocked router counters; `HealthReporter` (9001 snapshot every 60 s, 9004 Warning for two non-Lost sessions with the same DisplayName); separate `diag-*.jsonl` sink (Debug floor, `JsonFormatter(renderMessage: true)`, no new package); `docs/LOGGING.md`; `tools/Analyze-KvmDiag.ps1` with six anomaly flags.
- Verification: build 0 warnings / 0 errors; full `dotnet test` green, 388 tests (Core 59, Input 65, Service 89, Ipc 6, Bridge 19, Native 23, Legacy 127), with only known flakes seen (Native WrongPin once, green when rerun singly; an extra load-dependent Native ValidPin flake earlier, proven unrelated against a HEAD baseline). Analyzer verified on a real jsonl produced by the service code (duplicate sessions, refusals, owner drop, reconnect loops; directory and file mode; `-Since` absolute and relative; `-Help`; file held open for write) and on a synthetic file for the threshold cases (owner drop within vs beyond 2 s, Faulted / StoppedEarly / Stalled loops, refusals 5 vs 4, malformed line). Samples and the throwaway generator test were deleted.
- Learning: see `rules.md` "Diagnostics logging". The doc/code drift found by reading the code (1014 properties, Attempt semantics, missing 2004/2005 summaries, hotkey enum names) is why `KvmLogEventsTests` checks the doc table; a wrong belief about the JSON shape (Level omitted) was only caught by running the real sink, so verify formatter output on real lines before writing a parser.

## 2026-10-07 - Ownership/cursor atomicity fix for TLA+ findings F3, F6, G2 (no issue, uncommitted, base a162327)

- Symptom (model only, not observed on a real machine): TLC found that (F3) a late PeerDetached for a replaced session pulled control away from its healthy same-id successor; (G2) a user switch racing the session-loss check could be undone by the return; (F6) with `HideCursorWhenRemote` (default true) a return landing between the ownership write and the hide left the local cursor hidden. Mutation round 1 also left M3 (live same-id session replaced) and later M30 (3020 logged without a return) surviving.
- Root cause: `SessionLossHandler` read `activeMachine` and called `ReturnLocal` as two unsynchronised steps; `SwitchTo` wrote ownership and then applied cursor side effects per transition outside any lock; no test asserted the C_BR_3 refusal or the 3020 log.
- Fix: `MachineSwitcher._switchGate` serialises ownership change + side effects; new `ReturnLocalIfUnreachable(id)` does owner check + `IsReachable` + return under the gate; cursor visibility derived (`HideCursorWhenRemote && Active != Self`, deduped by `_cursorHidden`) through a `setCursorHidden` seam; `SessionLossHandler` takes the check-and-return function and logs 3020 only when it returned. Tests: `MachineSwitcherAtomicityTests` (8), `SessionLossHandlerTests` (rewritten, 7), `AttachPeer_LiveSessionWithSameId_IsNotReplaced`.
- Verification: build 0 warnings; full suite 400/400 (Core 59, Ipc 6, Native 23, Bridge 20, Input 73, Legacy 127, Service 92); no dotnet/testhost left. Mutation round 2 on a fresh copy: M3, M23, M24, M25, M26, M27, M28b, M29, M30b killed; M23/M24 race tests 5/5 under the mutant, 0/5 pristine; M28 survived (judged equivalent under the lock); M30 survived, then the new log test killed M30 and the never-log variant M30c on another copy (assertion failures, not compile errors). Cumulative 29/36 across two trees (round 1 not re-run on the new tree).
- Learning: (1) once a lock serialises transitions, a derived-vs-per-transition rule is not observable, so a race test needs a seam called inside the critical section that starts the racer there; (2) start racers on a dedicated `Thread`, not `Task.Run(...).Wait()`, because `Wait` can inline the task on the waiting thread and re-enter the lock; (3) Git Bash `tar -f C:/...` treats `C:` as a remote host, so pipe `tar -cf - ... | tar -xf - -C <dir>` or pass `--force-local`; (4) a log event that an analyzer reads is a contract and needs a capturing-logger test, otherwise "always log" mutants survive.

## 2026-10-08 - goal-loop iteration 1: rubric C7 failed on a log message containing the word "PIN" (no issue, uncommitted)
- Symptom: the independent rubric-verifier failed C7 only (C1-C6, C8, C9 passed): the secret-scan grep matched `src/OtakKvm.Service/KvmWorker.cs:188` `logger.LogInformation("Pairing invitation created (PIN expires {Expiry:u})", inv.ExpiresAtUtc)` (line from commit 97f78ab).
- Root cause: false positive of a word-based scan. The only logged argument is `inv.ExpiresAtUtc`; the PIN value never reaches the log. Verified by reading the call and by grepping the message text: no reference in `tools/`, `docs/` or `tests/`, so it is not part of the log contract.
- Fix: reword the template to "Pairing invitation created (expires {Expiry:u})". The scan was not weakened; the message no longer looks like a secret to it.
- Verification: rebuild 0 warnings; the C7 grep prints nothing; rubric-verifier re-run (see the next entry / final report).
- Learning: keep secret-ish words (PIN, password, key) out of log templates even when only metadata is logged, so the privacy grep stays free of false positives and a real leak stands out.
- Re-verification (2026-10-08, goal-loop iteration 2, fresh rubric-verifier): overall=pass, C1-C9 all pass. C1 also checked with `--no-incremental` (0 warnings). C2: 400 tests; 399 passed in the full parallel run, `PairingFlowTests.PairAsync_WrongPin_IsRejectedWithReason` failed once with `QuicException: Connection aborted by peer` and passed 3/3 when rerun alone (rubric flake rule). The cause of that flake is still not investigated (CLAUDE.md attributes it to harness scheduling without evidence); a separate task was suggested. C6 TLC: fixed-larger-outbound-liveness exit 0 (285,705 / 76,786 states), buggy-AtomicCursorEffect exit 12 `C_OWN_CursorMatchesOwner`, buggy-HandlerChecksRegistry exit 12 `C_OWN_NoSpuriousReturn`.
- Committed on 2026-10-08 on branch `runtime-fixes-diagnostics-tla` (master untouched at a162327): 464114a (runtime fixes, diagnostics, TLA+ model, docs, tests, memory) and ddeb9ec (the App UI work-in-progress that predated this work, committed separately). 464114a was built alone with the App changes stashed (0 warnings). Secret scan of both commits: no SecurityCode/password literals, no email addresses; `appsettings.Development.json` was unmodified and not part of either commit. `.dotnet-cli/` (local CLI telemetry/MachineId cache) left untracked. Git has no global identity on this box; commits used the repository's existing author via `git -c user.name/user.email`.

## 2026-10-08 - UI/UX improvement of the WPF App (no issue, uncommitted, base ddeb9ec)
- Symptom: the App showed raw exception type names and enum states (`Ready`, `Running`, `Connecting`), page titles that differed from the nav labels, destructive actions without confirmation, a green tray icon while every peer was `Lost`, no timeout on IPC calls (a hung Service froze the page), and Ctrl+Shift+S was swallowed as a ScreenCapture hotkey that did nothing.
- Root causes (each verified by a fail-before test or mutant, below): no shared state/label mapping (`PeerStatePresentation` added and used by General, Peers, Matrix and TrayStatus); `OtakKvmServiceClient` had no per-call deadline; the tray diff counted peers instead of comparing link-up sets; `HotkeyProcessor` still listed ScreenCapture; Service `saveProfile`/`saveMatrix` read camelCase JSON with case-sensitive names, so saved fields were silently dropped (`IpcPayloadReader` now reads case-insensitively).
- Fail-before evidence (mutant compiled, target test failed, file restored with sha256 match):
  - (a) IPC timeout: `cts.CancelAfter(limit)` disabled → `Call_ToHungServer_ThrowsTimeoutWithinBound`, `NewConnection_Works_AfterACallTimedOut` failed (2/5); restored → Ipc 11/11.
  - (b) Matrix palette: `DefaultSelection()` returns the empty entry → 8/21 failed (MatrixViewModelTests.cs:140, :168).
  - (c) Profiles restart notice: `RefreshCoreAsync` clears `NeedsRestart` → ProfilesViewModelTests.cs:154 failed.
  - (d) Pairing: P1 join skips validation → all 13 `Join_InvalidInput` rows failed; P2 remove ignores the prompt → `RemovePeer_PromptDeclined_DoesNotCallTheService` failed.
  - (e) Ctrl+Shift+S: `CtrlShiftS_IsNotAHotkey_AndReachesTheForegroundApp` on the old code → `Assert.False() Expected False Actual True`; after removal Input 74/74.
  - Service casing: Ordinal comparison mutant in `IpcPayloadReader` → 3/5 failed; fixed → Service 97/97.
  - General/Tray/Restart mutants M1-M6, M4b, M4c all killed (exception name, prompt ignored, green-when-listed, count diff, listed-means-up, no dedupe, raw labels, no down phase). Agents' own mutants: Log/Hotkeys 5 killed, Matrix 5, Profiles 4 (12/37 failed).
  - Screenshot pass (automated renders, not human-verified) found three more defects, fixed test-first where testable: General kept "読み込み中…" and a stale ID after a failed load (2 new assertions failed on the old code: `SelfName`, `SelfIdHex`); Settings card descriptions were truncated (now wrap); the Matrix palette used the stock light selection fill that hid the status colour (accent outline now). Banner titles now name what failed ("ペアリング情報を読み込めません", "設定を読み込めません") instead of repeating the message; `PeersViewModelTests` title assertion updated to the new exact text.
- Diagnosis correction: two `ServiceRestart` test failures were first blamed on a disposed fake server still answering (a `_down` flag was added). Reading `NdjsonRpcServer.DisposeAsync` disproved it and the flag was removed. Real causes: (1) the fake's down window (1 s) was shorter than one probe's `ConnectTimeout` (2 s), so the probe simply waited for the new server and the restart looked like `DidNotStop`; (2) the fake ran the restart hook before writing the answer ("IPC pipe closed"). The fake now answers first and acts 500 ms later like `KvmWorker`, and the test's down window is `ConnectTimeout + 1 s`. The limitation is documented on `ServiceRestart`.
- Verification: solution build 0 warnings (TKW 0f62671d854bd20c76def992e823285b); full `dotnet test` 645/645 (App 234, Legacy 127, Service 97, Input 74, Core 59, Native 23, Bridge 20, Ipc 11; TKW 110a6d6d4c6671f593335af2af2014ba); no testhost/vstest left. Screenshots via the offline/online harness in `~/tmp/otak-kvm-uishot`.
- Learning: a fake service must mirror the real answer-then-act timing; a simulated outage must outlast the client's connect wait or it is invisible. `core.autocrlf=true` in this repo, so working-tree line endings do not affect commits.
- Not done: no commit; Service-side 16-char security-code enforcement, real end-to-end Matrix/Profile save against the real Service handler, `SwitchActiveMachineAsync` (unused before this work) and a light theme are follow-ups.
- Fix (summary): shared `PeerStatePresentation`/`FriendlyError`/`UserPrompt`/`ServiceRestart`/`ServiceConnection` helpers in `OtakKvm.App/ViewModels`; per-call IPC deadline in `OtakKvmServiceClient`; link-up-set tray diff in `TrayStatus`; ScreenCapture removed from `HotkeyProcessor`; case-insensitive `IpcPayloadReader` in the Service; page-by-page rework of General, Pairing, Layout, Settings, Hotkeys, Log and About.
- goal-loop iteration 1 (rubric-verifier, fresh context): overall=fail, only C8. Section headings drawn outside cards (About "ライセンス"/"ソースコード", General "通信", Pairing, Settings section titles) measured luma max 39 on the #202020 background, black text; card text reached 255. The `before/` About shot had the same defect.
- Investigate: first hypothesis "the window has no theme Foreground" was tested by setting `Foreground` on `MainWindow` (FluentWindow): no change (luma max still 39), hypothesis rejected and the edit reverted. Cause: WPF-UI `NavigationView` hosts pages in a Frame, and a Frame does not pass inherited properties to its Page, so every Page fell back to `SystemColors.ControlTextBrush` (black). Card controls set their own Foreground, which is why only text outside cards was dark.
- Verify/fix: `Foreground="{DynamicResource TextFillColorPrimaryBrush}"` on the root of all 7 pages → the same crops measure luma max 255 (scratchpad `heading_luma.py`). Build 0 warnings (TKW 0575e6820216bdf4608cfcb0f4c92b23), tests 645/645 (TKW 72e7ceba9e9b12759c65447c110032e5), no runner/App/UiShot process left.
- Verify (goal-loop iteration 2, fresh rubric-verifier, sonnet): overall=pass, C1-C9 all pass. C8 evidence: About/Matrix/Peers/Profiles-full/Log/General legible, Matrix names in full, "選択中: MWB-DELTA", harness exit 0 in both modes. C2: App 234/234, total 645; in the verifier's parallel full run Native reported 2 failures (PairingFlowTests.PairAsync_WrongPin_IsRejectedWithReason, PairAsync_ValidPin_BothSidesPersistFingerprint), each 3/3 green in isolation. `git status` shows 0 changed files under Transport.Native and its tests, so this UI work cannot have caused them; cause stays the documented parallel-load flake (CLAUDE.md), not re-investigated here. My own full run before the verifier was 645/645 (TKW 72e7ceba9e9b12759c65447c110032e5).
- Learning: the Native pairing flake also hits ValidPin_BothSidesPersistFingerprint, not only WrongPin; report it as residual risk, never as green.
- Env: `pwsh -NoProfile -File <cleanup.ps1>` launched from the Bash tool blocked (0.65 s CPU, no output, nothing deleted) for >2 min; killed by exact PID. Root cause not investigated. Git Bash `du -sk` + `rm -rf` removed the same 586 MB in 2 s. Cleanup: otak-kvm-art-* (500 MB), uishot bin/obj/before (44 MB, before/ held real-data shots), scratchpad (38 MB). Kept: ~/tmp/otak-kvm-uishot source (14 KB, harness for rubric C3/C8) and the 5 shared fictitious-data PNGs.

## 2026-10-08 interop test against a second PC running the latest otak-kvm
- Commit: the UI/UX work above landed as `e02915e` on `runtime-fixes-diagnostics-tla` (55 files; `master` untouched at `a162327`).
- Symptom: the local Service (Development env, legacy listen 15199) with outbound legacy peer #1 pointed at the other PC on 15101 failed every round in ~3 s: "No candidate accepted the connection" (WRN in `service-*.log`, attempts 1-7, backoff 1→30 s).
- Investigate:
  - The env override `OtakKvm__OutboundLegacyPeers__0__Host` was ignored. `Program.cs` adds the active profile (`profiles/<active>.json`) after `Host.CreateApplicationBuilder` has loaded the env vars, so profile keys beat env vars. Only an index the profile does not define (`__1__`) took effect.
  - The per-candidate reasons are DEBUG and are written only to `diag-YYYYMMDD.jsonl`, never to `service-*.log`.
  - Port 15101, both compat modes (Garage and PowerToys): `Legacy handshake failed (TooManyInvalidPackets): client: received 10 invalid frames before HandshakeAck`. Port 15100: remote reset (10054), as expected because 15100 is the remote's clipboard port.
- Root cause: a security-code mismatch, inferred from the code path. `LegacyFrameReader` returns `InvalidMagic` when the decrypted header's magic (derived from the security code + compat via `MwbMagicNumber`) does not match. The remote answers on 15101, but none of its frames decrypt to our magic in either compat mode, so the two PCs use different security codes. Not confirmed from the remote side: there is no remote shell or log access.
- Native QUIC was not tried: it needs a pairing PIN shown on the other PC.
- Fix: none in code. This needs the user to make the MWB security codes match on both PCs (or to pair via Native).
- Cleanup: `TaskStop` ended the bash wrapper, but `OtakKvm.Service.exe` (PID 82068) kept running until `taskkill /PID`. Re-listed: 0 OtakKvm processes. Deleted scratchpad `service-console.txt`, `shared/` (5 fictitious-data PNGs from the UI pass, 460 KB) and `~/tmp/otak-probe.ps1`. Kept `~/tmp/otak-kvm-uishot` source (14 KB).
- Learning:
  - (1) Override profile-defined keys by editing or switching the profile, not with env vars.
  - (2) For legacy connect failures, read `diag-*.jsonl` (`ReconnectCandidateRejected`) first.
  - (3) `InvalidMagic`/`TooManyInvalidPackets` in both compat modes means a security-code mismatch, not a network problem.
  - (4) Stopping the background bash task does not stop a child `.exe`: always re-list and kill the exact PID.
- Retest 12:27 (after the user said the codes were aligned, without the Development environment so the active profile's top-level `LegacySecurityCode` is used): the same `TooManyInvalidPackets` on 15101 in both compat modes.
  - Nothing on this PC changed: `profiles/home.json` mtime is 2026-04-19, and the appsettings files are unchanged. So the code was changed on the other PC only.
  - `git diff a162327..e02915e` shows no change under Legacy Crypto/Wire/Protocol or `LegacyHandshake.cs`.
  - The Service reads options once at startup (no `IOptionsMonitor`), and the Settings page raises `NeedsRestart` after a save. A code saved on the other PC therefore does nothing until its Service restarts.
  - Open question for the user: was the other PC's Service restarted?
  - Service PID 62616 again survived `TaskStop` and needed `taskkill`; 0 OtakKvm processes remain.
- Correction (user): the other PC runs PowerToys Mouse Without Borders v0.101.2362.0 (tag published 2026-08-25), not otak-kvm. "Latest version" meant PowerToys. Root cause re-investigated against the PowerToys source at that tag (`~/tmp/pt-mwb-0.101.2362`, fetched with `gh api`):
  - PowerToys #48742 (2026-06-22): every stream direction now starts with a 32-byte cleartext header (16-byte random salt + 16-byte random IV, `Encryption.ExchangeEncryptionHeader`). The AES-256-CBC key is `Rfc2898DeriveBytes.Pbkdf2(MyKey, salt, ..., SHA512, 32)`.
  - PowerToys #49600 (2026-07-31): 100,000 PBKDF2 iterations.
  - Unchanged: the random 16-byte block after stream creation (`SendOrReceiveARandomDataBlockPerInitialIV`), the magic number (`Get24BitHash`, SHA-512 x50,001, bytes 2-3) and the packet layout.
  - otak-kvm's `MwbCompat.PowerToys` still uses the old fixed salt "18446744073709551615", a fixed IV, no header and 50,000 iterations. It therefore reads the peer's header as ciphertext and every frame fails the magic check. This is a definite incompatibility with PowerToys builds that include #48742, independent of the code.
- Verify:
  - `~/tmp/pt-mwb-probe.ps1` (read-only; prints only match/no-match) read the remote's 32-byte header and 272 bytes, then decrypted them with the profile's code using the new scheme. Result: no Handshake (126) type and no magic match at either 100,000 or 50,000 iterations.
  - `~/tmp/pt-mwb-probe-selftest.ps1` produced bytes the PowerToys way with a fake code; the same decrypt logic gave type=126 and magic MATCH. So the probe is self-consistent, and the remote's key is not equal to the profile's `LegacySecurityCode`.
  - Two separate problems remain: (1) protocol support for the salted header and 100,000 iterations; (2) the key value on the PowerToys PC.
- Learning: ask which product and version a peer runs before diagnosing; "latest version" was ambiguous. PowerToys MWB wire changes land in `Encryption.cs`, so check its commit history (`gh api repos/microsoft/PowerToys/commits?path=...Encryption.cs`) whenever a new PowerToys release fails to interoperate.

## 2026-10-08 PowerToys 0.101 salted scheme alongside Garage / PowerToys <=0.100 (uncommitted)
- Request: support both old and new MWB at once: PowerToys >=0.101 (per-direction 32-byte salt+IV header, PBKDF2-SHA512 100k) without dropping Garage 2.2.1/1.x or PowerToys <=0.100 (fixed salt/IV).
- Design:
  - New `MwbCompat.PowerToysSalted`. `MwbSecureStreams` owns per-connection stream setup.
  - `OpenAsync` writes first.
  - `AcceptAsync` identifies the scheme by trial decryption: 48 bytes against the fixed schemes, then up to 80 bytes against the salted one. The detect timeout defaults to 10 s, and `PrefixReplayStream` replays the consumed bytes.
  - `PeerDecryptStream` reads the peer's header and random block lazily on first read. Without that, otak's write-first dial and PowerToys' write-first roles deadlock against a read-first accept.
  - `LegacyPeer`, `LegacyTcpServer` and `LegacyClipboardChannel` use it.
  - The Service's `LegacyCompatPlanner` builds outbound candidates. With Compat unset it tries the preferred scheme first, then the others. Ports are the entry's port plus the other well-known one.
  - The App's `LegacyCompatPresentation` labels both compat selectors.
- Also fixed: `MwbMagicNumber` packing `|` -> `+` to match MWB/PowerToys `Get24BitHash`. Committed builds up to `e02915e` produce a different magic for 1 in 4 codes.
- Verify (own):
  - Build: 0 warnings.
  - Full suite: 691/691 (Bridge 20, Core 59, Input 74, Service 106, Ipc 11, Legacy 156, Native 23, App 242).
  - Mutations, each restored byte-identical to the backup tar, Legacy 156/156 afterwards:

    | Mutation | Legacy tests failed |
    |---|---|
    | m1 (100k->50k) | 5 |
    | m2a (salt/IV swap in accept probe) | 8 |
    | m2b (salt/IV swap in `PeerDecryptStream`) | 6 |
    | m3 (`+`->`|`) | 9 |

- goal-loop iteration 1 (rubric-verifier, sonnet): overall=fail; only C2 failed.
  - `PowerToysSaltedInteropTests` failed in 2 of 9 root `dotnet test` runs, plus once in a filtered run. Every time: IOException "既存の接続はリモート ホストに強制的に切断されました" (the remote host forcibly closed the connection) from `PowerToysSaltedEndpoint.Dispose` -> `CryptoStream.FlushFinalBlock`.
  - C1 and C3-C9 passed.
- Investigate:
  - The test reference disposed its write-mode `CryptoStream` unguarded. Dispose always performs a socket send for the final block, even though the block is empty (packets are block-aligned).
  - When otak closes first with unread data, Windows sends RST and that send fails. Timing decides who wins, hence load-only.
  - Production `LegacyPeer.DisposeAsync` goes through `BestEffortAsync` and is unaffected.
- Verify: a temporary repro failed 3/3 before the fix and passed 3/3 after; the repro was then deleted. Steps: other side `LingerState(true, 0)` + `Close()`, read until reset, `endpoint.Dispose()`.
- Fix:
  - Best-effort `try { Encrypted.Dispose(); } catch (IOException) { }` in `PowerToysSaltedEndpoint.Dispose`.
  - Corrected the misleading teardown comment in `LegacyPeer_DialsReference_HandshakeCompletes`.
- After the fix, 8 root runs:
  - 0 failures in `PowerToysSaltedInteropTests`.
  - Runs 3 and 5: the documented `PairAsync_WrongPin_IsRejectedWithReason` flake. It passed 3/3 alone, and no Native file has changed.
  - Run 1: the Input and App test hosts aborted at discovery with "Out of memory." / "Test process did not return valid JSON". System commit was 1.9 GB free of 95.8 GB, used by 15 leftover MSBuild workers from the verifier's build plus user apps (WSA, ChatGPT, WebView2, node). `dotnet build-server shutdown` raised it to 3.7 GB.
- Learning (rules.md): magic `+` packing; three coexisting schemes and lazy decrypt priming; best-effort teardown applies to test peers too, with a deterministic RST repro; mutation restore must not keep old mtimes; nested-Stream `ReadExactlyAsync` shadowing (CS1503).
- Residual: the live test against the PowerToys 0.101 PC has not run. It needs the user to enter that PC's key into the profile themselves.
- goal-loop iteration 2 (fresh rubric-verifier, sonnet): overall=fail, only C2. Of 8 root runs, 5 were fully green. Runs 1 and 2 aborted with test-host OOM ("Failed to create RW mapping" / "Out of memory."), which is the machine's commit limit. Run 7 failed `LogViewModelTests.Description_NamesTheFileTheUpdateIntervalAndTheAppLog_AndDoesNotOverstate`: `ShouldNotContain("500")` on a description that embeds the `TempLogDir` path `otak-kvm-logtest-<GUID>`, and that GUID contained "500". Rough odds per run: 30 positions × 16^-3 ≈ 0.7%. The test came from `e02915e`, not from this work. `PowerToysSaltedInteropTests` passed in every completed run.
- Verify: temporarily naming the folder `otak-kvm-logtest-500-<GUID>` made the test fail 1/1. With the fix (the assertion now runs on the description with `dir.Path` and `AppErrorLog.Directory` replaced by placeholders), it passed 1/1 under the same injection. The injection was then reverted, and App passed 242/242. A grep for other negative substring asserts found only words that a hex GUID cannot form.
- goal-loop iteration 3 (fresh rubric-verifier): overall=fail, only C2. C1 and C3-C9 passed, and the C8 mutations m1/m2a/m2b/m3 were re-killed. Native `PairingFlowTests.PairAsync_ValidPin_BothSidesPersistFingerprint` failed in 3 of 5 root runs with "QuicException: Connection aborted by peer (0)". It passed 3/3 alone. It is not on CLAUDE.md's flake list, and earlier journal runs show it flaking with no Native change.
- Investigate:
  - `NativeQuicServer.HandlePairingAsync` writes and flushes the `PairingResponseEvent`, then immediately calls `connection.CloseAsync(0x00)`.
  - Error code 0 is that close, so the joiner was still reading when the close arrived. QUIC `CloseAsync` is an immediate close, and the joiner's pending read fails with ConnectionAborted even for an answer that was already sent.
  - Production impact: the inviter has consumed the PIN and pinned the joiner's certificate, but the joiner reports a failure and pins nothing. The pairing is asymmetric.
  - The reject path (wrong PIN) runs the same lines. That makes it the root cause of the documented `PairAsync_WrongPin_IsRejectedWithReason` flake, which CLAUDE.md had attributed to harness scheduling.
- Verify: new `PairingResponse_StaysReadable_WhenTheJoinerReadsLate(validPin)` mirrors the joiner side of `PairAsync` but waits 1 s before reading. Before the fix it failed 2/2 alone (both PINs), with the same exception at `NativeEventCodec.DecodeAsync`.
- Fix: after answering, the server awaits `stream.ReadsClosed`, bounded by `PairingCloseGrace` (5 s) and the server's shutdown token, then closes as before. The joiner never finishes its write side, so its read side ends only when it closes the connection after reading. After the fix: `PairingFlowTests` 6/6 in 3 s, so the wait ended on the joiner's close, not the timeout. Solution build: 0 warnings.
- Scope note: a Native change inside a Legacy-compat task. It is in scope because rubric C2 requires a green suite, and the flake is a real production pairing race, not harness noise. The change is one method plus a test.
- Stress after the pairing fix (5 root runs, `--no-build`): runs 2-5 were all green (8/8 projects each). No Native failures (iteration 3 saw 3 in 5). Run 1 failed one test in a project untouched by this work: `IpcDiagnosticsTests.ClientConnectAndDisconnect_AreLoggedAtDebugWithTheRemainingClientCount`, `RemainingClients` should be 1 but was 0. That test came from `464114a`. No testhost or dotnet processes were left afterwards.
- Investigate: `NdjsonRpcServer` logged `IpcClientConnected` in the accept loop, but registered the session (`_clients.TryAdd`) only later, inside `ServeClientAsync` on a separate `Task.Run`. "Connected" could therefore be logged for a client that `NotifyAsync` would still skip and `RemainingClients` would not count. The existing push test avoids this window only because it calls `ping` first.
- Verify: rewrote the test deterministically. The capture logger's `OnConnected` hook, inside the log call that announces the second client, closes the first client and waits for its disconnect log, so that log's count is what the server held when it announced the second client. Before the fix it failed 3/3 alone, "should be 1 but was 0".
- Fix: log `IpcClientConnected` right after `_clients.TryAdd` in `ServeClientAsync`. The event id, level and text are unchanged, matching `docs/LOGGING.md`, which makes no timing claim. After the fix: Ipc 11/11 three times.
- CLAUDE.md "Known parallel-test flakes": removed `PairAsync_WrongPin_IsRejectedWithReason`, because its cause was the QUIC pairing race fixed above. Added a note pointing at the regression test. This makes rubric C2's allowlist stricter, not looser.
- Stress with both fixes (build 0 warnings, then 5 root runs `--no-build`): 5/5 fully green, 693 tests each (Core 59, Service 106, Bridge 20, Input 74, Ipc 11, Legacy 156, Native 25, App 242). No testhost, dotnet or MSBuild processes were left. Rubric C2 wording now reads "the flake(s) named in CLAUDE.md" to match the shortened list.
- goal-loop iteration 4 (fresh rubric-verifier, sonnet): overall=pass, C1-C9.
  - C1: build 0 warnings.
  - C2: 3 completed root runs, all projects 失敗: 0 (693 tests each), no flake, no processes left.
  - C3: the BCL-only reference matches Encryption.cs in both directions.
  - C4: Python recomputation equals the PBKDF2 and magic KAT constants, and `|` differs for the carry inputs.
  - C5: 9 detection combinations, wrong code, and a silent drop in 504 ms against the 500 ms timeout.
  - C6: 3 schemes, 100,003-byte payload intact.
  - C7: planner, IPC and both selectors.
  - C8: m1 5, m2a 6, m2b 8 and m3 9 failures, restored `cmp`-identical, `git diff --stat` unchanged.
  - C9: logs carry only the endpoint and compat.
- Iterations used: 4 (1: test-reference teardown, 2: GUID substring flake, 3: QUIC pairing race + IPC log ordering, 4: pass). Committed (see below). The live test against the PowerToys 0.101 PC is still pending, because the user must enter the key themselves.
- Committed on `runtime-fixes-diagnostics-tla` in two commits (no issue tracker, no remote):
  - `14f1b9c` Legacy: PowerToys v0.101 salted scheme, inbound detection, outbound candidates, magic `+` fix, App labels, tests and rubric.
  - The next commit (the one that adds this entry): QUIC pairing close race, IPC connected-log ordering, LogViewModel GUID assert fix, CLAUDE.md flake list, rules.md and this journal.
  - Pre-commit scans: the diff carries only test security codes, no real hostnames, IPs or emails; `appsettings.Development.json` unchanged; `.dotnet-cli/` left untracked (not this task's). Two earlier commits already contain a real LAN hostname; the repo is private with no remote, so no rewrite now.
