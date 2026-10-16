# Goal: the Legacy reconnector's wake-coalescing test and the outage test's held sleep are deterministic under a scheduler stall, while still proving that a burst of wakes buys exactly one extra round (#56)
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch fix/56-coalescing-test-clock, stacked on fix/54-legacy-reconnector-test-waits)

Build/test via TKW: `"$LOCALAPPDATA/Programs/TKW/tkw.exe" run --caller claude --mode auto --format text --timeout-ms 900000 -- "C:/Program Files/dotnet/dotnet.exe" test` from the Workdir.

## Criteria
- C1: `LegacyReconnectorTests.ManyWakes_WhileSleeping_BuyOneExtraRound` runs the reconnector on `new SteppingTimeProvider(autoFire: false)` with an explicit `WakeCoalescingWindow`. After the ten `NotifyNetworkResume` calls it waits for `clock.HasPending(window)` and then calls `clock.FirePending()`. Its assertions are unchanged. Verify: `git diff fix/54-legacy-reconnector-test-waits -- tests/OtakKvm.Transport.Legacy.Tests/LegacyReconnectorTests.cs` and read the test. Expect: the options set `TimeProvider = clock` and `WakeCoalescingWindow = window`; `HasPending(window)` is awaited before `FirePending()`; no `Should*` line or `Until` condition is removed or changed (only comments, the clock and window setup, and the new wait and fire are added).
- C2: The shared test clock can say whether a timer of a given due time is pending, and every held-clock `FirePending()` in the Legacy tests waits for it first. Verify: read `tests/OtakKvm.Transport.Legacy.Tests/SteppingTimeProvider.cs` and run `rg -n -B3 "FirePending\(\)" tests/OtakKvm.Transport.Legacy.Tests`. Expect: `HasPending(TimeSpan dueTime)` checks the pending list under the same lock that `FirePending` uses. Each `clock.FirePending();` call in a test is directly preceded by an awaited `Until(() => clock.HasPending(...)...)`.
- C3: Fail-before and mutants are recorded with the CI-shaped failure, and nothing injected is left. Verify: read the #56 entry in `.claude/memory/journal.md` and run `rg -n "STALL|GAP-INJECTION" src tests`. Expect the journal entry to record:
  - the current test with a 1.5 s stall at the start of `Until` failing with `TaskCanceledException` in `Until`;
  - the outage test failing with a 100 ms gap after the 1016 log;
  - the fixed tests passing with each injection;
  - a no-drain mutant failing on `log.WithId(1016...1017).Count`;
  - a no-window mutant failing with a timeout.
  `rg` prints nothing.
- C4: Production code is untouched. Verify: `git diff master --stat -- src` and `git diff fix/54-legacy-reconnector-test-waits --stat -- src`. Expect: both empty.
- C5: Stable on 2 cores. Verify: from cmd in the Workdir, `set MSBUILDDISABLENODEREUSE=1`, build once, then 5 times run `start "" /affinity 3 /wait /b "C:\Program Files\dotnet\dotnet.exe" test --no-build --nologo tests\OtakKvm.Transport.Legacy.Tests\OtakKvm.Transport.Legacy.Tests.csproj --filter "FullyQualifiedName~LegacyReconnectorTests|FullyQualifiedName~LegacyReconnectorOutageLoggingTests"`. A `.cmd` file outside the Workdir is easiest, because Git Bash quoting of `start` fails with access denied. Expect: 5 runs, each 14 passed and 0 failed.
- C6: The full solution builds with 0 warnings and every test passes. Verify: run `dotnet build`, then the TKW test command above. Expect: the build has 0 warnings and 0 errors; the tests exit 0 with 0 failed. A test listed under "Known parallel-test flakes" in CLAUDE.md may be rerun alone and must then pass.
- C7: The learning is recorded. Verify: `rg -n "#56" .claude/memory/journal.md .claude/memory/rules.md`. Expect: a journal entry with symptom, reproduction, fix, verification and learning, and a `[test]` rule in rules.md saying to wait for `clock.HasPending(dueTime)` before `FirePending()`, backed by #56.
- C8: No test runner is left behind. Verify: `tasklist | findstr /i "testhost"` after the runs. Expect: no `testhost.exe`.
