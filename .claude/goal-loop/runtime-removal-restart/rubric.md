# Goal: otak-kvm keeps working after Microsoft Update uninstalls the .NET runtime it started on (#67): the tray starts a new tray on the installed runtime, and the installed Service stops with a non-zero exit code so SCM recovery starts it again on the installed runtime
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch fix/67-runtime-removal-restart, from origin/master d78acc6)

Build/test via TKW from the Workdir, with `MSBUILDDISABLENODEREUSE=1`: `tkw run --caller claude --mode auto --format text --timeout-ms 900000 -- dotnet build otak-kvm.sln` (or `dotnet test ...`). vstest prints Japanese: 成功 = passed, 失敗 = failed. Stop any dev tray (`otak-kvm.exe` whose path starts with `C:\Codes\`) before a build, or MSB3027 locks its exe.

## Criteria
- C1: The detection contract is right. Verify: read `src/OtakKvm.Core/Runtime/SharedFrameworkWatch.cs` and `WindowsInstallerActivity.cs`. Expect:
  - only the shared-framework deps.json files of `APP_CONTEXT_DEPS_FILES` that exist at construction are watched (`shared\<Name>\<Version>\<Name>.deps.json`, fully qualified, parseable version);
  - `Check()` answers Installed while every watched deps.json exists, RemovalInProgress while one is gone and `Global\_MSIExecute` exists (access denied counts as existing), Replaced when every gone framework has another release (no `-` prerelease) of the same major whose deps.json exists, otherwise RemovedWithoutReplacement naming that framework;
  - `OtakKvm.Core` gains no Windows-only API (Core is plain `net10.0`).
- C2: The tray relaunches once, through the #50 path, and never shows a message box on a removed runtime. Verify: read `src/OtakKvm.App/RuntimeRemovalRelaunch.cs`, the `TrayHost.cs` and `App.xaml.cs` diffs (`git diff -- src/OtakKvm.App`). Expect:
  - the 5 s tray poll checks the #50 version watch first and the runtime only when no update relaunch happened;
  - `RuntimeRemovalRelaunch` relaunches at most once per process, only on Replaced, and queues it on the dispatcher instead of running it inline;
  - `App.OnUnhandledException` asks the tray first and, when the runtime is not Installed, logs "on a removed .NET runtime; not shown" and handles the exception without `MessageBox.Show`;
  - `RelaunchOnInstalledRuntime` ends the old process with `TerminateProcess` only after `OnExit` released the icon, the show signal and the instance mutex, and only on this path (`RelaunchForUpdate` and the normal exit are unchanged).
- C3: The installed Service restarts through SCM recovery. Verify: read `src/OtakKvm.Service/SharedFrameworkMonitor.cs` and the `Program.cs` diff. Expect:
  - the monitor is registered only in `RunLauncherAsync` (the installed Service role), not in the agent or console role;
  - on Replaced it logs 9011 Warning Restarting, sets exit code 1157 through `WindowsServiceLifetime.ExitCode`, calls `StopApplication` once and stops checking;
  - it logs 9011 only on a state change (Watching at start, then Waiting / NoReplacement / Restored / Restarting) and keeps running without a replacement;
  - `SharedFrameworkMonitorTests.ARealHost_ReportsTheRuntimeExitCode_NotTheLauncherFault` shows #39's `LauncherFaultExitCode` does not replace 1157.
- C4: The build is clean and every test passes. Verify: TKW `dotnet build otak-kvm.sln`, then `dotnet test otak-kvm.sln --no-build`; afterwards list processes named testhost / vstest / dotnet whose command line mentions otak-kvm. Expect: 0 warnings, 0 errors; 1,866 passed, 0 failed (the known flake `LegacyReconnectorTests.Reconnector_ReconnectsAfterServerDrop` may be rerun alone once); no runner process left.
- C5: The tests catch the behaviour, not just run it. Verify: pick at least 3 mutants of your own choice across `SharedFrameworkWatch.cs`, `RuntimeRemovalRelaunch.cs` and `SharedFrameworkMonitor.cs` (e.g. drop the installer check, the once-flag, `StopApplication`), apply each alone, run only that class's tests (`--filter "FullyQualifiedName~<Class>Tests"`), then restore the file byte for byte (compare `sha256sum` before and after). Expect: every mutant fails at least one test; every file is restored.
- C6: It works on a real runtime uninstall. Verify: run `powershell -NoProfile -ExecutionPolicy Bypass -File "<scratchpad>\e2e-67.ps1" poll` and then `... exception` (path below; it stops every `otak-kvm.exe`, builds a private .NET root under `~/tmp/otak-kvm-67-e2e`, starts the dev tray on a WindowsDesktop.App "10.0.13" and uninstalls it while the tray runs). Build the App first if C4 did not. Expect, for both scenarios:
  - the relaunch starts within 6 s of the trigger, with `--replaces-running` (plus `--autostart` in poll; without it in exception, where the window was open) and `fw=10.0.14`;
  - the old pid exited with exit code 0;
  - 0 otak-kvm crash/hang events;
  - the exception scenario's app log has exactly one "on a removed .NET runtime; not shown" line and its old pid stays alive until 10.0.14 is installed.
  Script: `e2e-67.ps1` in the session scratchpad, deleted after grading; the recipe is the "Runtime-uninstall E2E" rule in `.claude/memory/rules.md`.
- C7: Dead code is gone and the docs name the behaviour. Verify: `rg -n "NamedMutexExists|InstallerMutexName|OpenMutex" src tests`; `rg -n "9011|#67" docs/LOGGING.md docs/DESIGN.md CLAUDE.md`. Expect: no hit for the old installer-mutex code outside `WindowsInstallerActivity` and its tests; LOGGING.md has a 9011 SharedFramework row and a triage row; DESIGN.md §12 explains the detection, the waits, both restarts, the `TerminateProcess` exit and why not self-contained; CLAUDE.md points at the three files.
- C8: The learning is recorded. Verify: `rg -n "#67" .claude/memory/journal.md .claude/memory/rules.md`. Expect: a journal entry for the fix with symptom / root cause / fix / verification / learning; rules.md has the verified learnings (the deps.json marker and the WPF exit crash on a removed runtime).

- C9 (added after the first pass failed C4 on a race in `WithoutAReplacement_ItKeepsRunning_UntilOneIsInstalled`): no monitor test asserts anything that the monitor's 10 ms real-time interval can change under it. Verify: read `tests/OtakKvm.Service.Tests/SharedFrameworkMonitorTests.cs` and, for each assert made while a monitor still runs, decide whether a later check could change it. Then save the file's sha256, insert `await Task.Delay(100);` right after `await monitor.StartAsync(CancellationToken.None);` in `WithoutAReplacement_ItKeepsRunning_UntilOneIsInstalled`, run only that test, and write the original bytes back (new mtime). Expect: every assert made while a monitor still runs is one that later checks cannot change (they answer only Installed), and the rest run after `ExecuteTask` ended; the delayed test passes; the sha256 matches afterwards.

## Out of scope (reported, not graded)
- The Service path on a real machine (needs an MSI from this branch installed elevated).
- The 20:11:54-20:12:19 "応答なし" stall from the investigation.
