# Goal: the KVM process keeps handling input while another program keeps every CPU busy at Normal priority: the process runs at AboveNormal (never lowered) and the hook pump thread at Highest (#64)
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch fix/64-input-path-priority, from origin/master 510326b)

Build/test via TKW from the Workdir: `"$LOCALAPPDATA/Programs/TKW/tkw.exe" run --caller claude --mode auto --format text --timeout-ms 900000 -- "C:/Program Files/dotnet/dotnet.exe" build` (or `test ...`). vstest prints Japanese: 成功 = passed, 失敗 = failed.

## Criteria
- C1: The production change is small and does what the goal says. Verify: `git diff 510326b --stat -- src` and read the diff of `src/`. Expect:
  - only `src/OtakKvm.Input/Hooks/HookMessageThread.cs`, `src/OtakKvm.Service/KvmProcessPriority.cs`, `src/OtakKvm.Service/Program.cs` and `src/OtakKvm.Core/Diagnostics/KvmLogEvents.cs` change;
  - the `HookMessageThread` constructor creates its thread with `Priority = ThreadPriority.Highest`;
  - `KvmProcessPriority.Target` returns `AboveNormal` only for Idle, BelowNormal and Normal, and `null` otherwise, so no class is ever lowered;
  - `KvmProcessPriority.Raise` catches `Win32Exception` / `InvalidOperationException` from reading and from setting the class, logs a Warning with event 9010, and returns `Failed` instead of throwing;
  - `Program.RunKvmAsync` calls `KvmProcessPriority.Raise` on the current process once, after `builder.Build()` and before the host runs; `KvmLogEvents` has `ProcessPriority` = 9010 and no other id reuses 9010.
- C2: The build is clean and the new tests pass. Verify: run the TKW `build`, then `test --no-build tests/OtakKvm.Input.Tests/OtakKvm.Input.Tests.csproj --filter "FullyQualifiedName~HookMessageThreadTests"` and `test --no-build tests/OtakKvm.Service.Tests/OtakKvm.Service.Tests.csproj --filter "FullyQualifiedName~KvmProcessPriorityTests"`, each once. Expect: 0 warnings and 0 errors; Input 12 passed, 0 failed; Service 10 passed, 0 failed.
- C3: The docs name the behaviour and the new log event. Verify: `rg -n "9010|#64" docs/LOGGING.md docs/DESIGN.md CLAUDE.md`. Expect: LOGGING.md has a 9010 ProcessPriority row and a triage row for a stall under CPU load; DESIGN.md §10.1 explains AboveNormal + Highest and why not High/RealTime; CLAUDE.md mentions `KvmProcessPriority` and 9010.
- C4: The learning is recorded. Verify: `rg -n "#64" .claude/memory/journal.md .claude/memory/rules.md`. Expect: a journal entry with symptom, root cause, fix, verification (including the load probe numbers and the fail-before) and learning; a rule in rules.md about running the KVM process above Normal, backed by #64.
- C5: Nothing is left behind. Verify: `git status --short -- src tests`, `ls ~/tmp/prio-probe`, and `tasklist | findstr /i "testhost prio-probe"` after the C2 runs. Expect: git prints nothing; `ls` reports no such directory; tasklist finds no `testhost.exe` and no `prio-probe.exe`.

## Author-run evidence (not re-run by the verifier)
- Fail-before:
  - with `Priority = ThreadPriority.Highest` removed, `ThePumpThread_RunsAtHighestPriority` fails (Normal, native 0);
  - with `Target` returning `null` always, 4 `KvmProcessPriorityTests` fail (the three Normal-or-lower cases and `Raise_SetsAboveNormal_OnANormalProcess_AndLogsIt`).
  Both mutations were restored before the build in C2.
- Load probe (a throwaway console app under `~/tmp/prio-probe`, deleted afterwards): the probe and a burner process both pinned to CPUs 0-1; the burner runs 4 spinning Normal-priority threads (2 per CPU, as 32 threads on 16 CPUs in the incident) and ends itself after 14 s. A probe thread sleeps 10 ms in a loop for 5 s and records how late it wakes.

  | case | process / thread | p50 | p99 | max |
  |---|---|---|---|---|
  | idle | Normal / Normal | 5.4 ms | 7.5 ms | 8.3 ms |
  | before | Normal / Normal | 5.5 ms | 116.0 ms | 179.2 ms |
  | after | AboveNormal / Highest | 5.5 ms | 6.5 ms | 11.4 ms |
- Full suite: `dotnet build` 0 warnings; `dotnet test --no-build` result recorded in the #64 journal entry.
