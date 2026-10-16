# Goal: InputEngineHookStartTests' 300 ms start-timeout test no longer depends on wall-clock time, while still proving that Start gives up on the deadline it was given and does not wait for the hung install (#58)
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch fix/58-hook-start-timeout-test, from master)

Build/test via TKW: `"$LOCALAPPDATA/Programs/TKW/tkw.exe" run --caller claude --mode auto --format text --timeout-ms 900000 -- "C:/Program Files/dotnet/dotnet.exe" test` from the Workdir.

## Criteria
- C1: `InputEngineHookStartTests.Start_TimesOut_AndLogs3054_WhenTheHooksDoNotInstallInTime` proves the deadline and the non-waiting with observables, not elapsed time. Verify: `git diff master -- tests/OtakKvm.Input.Tests/InputEngineHookStartTests.cs` and read the test. Expect:
  - the install callback waits on the test's release event with a finite cap (`release.Wait(TimeSpan.FromSeconds(60))`) and then sets `installReturned`;
  - the test asserts the caught `TimeoutException`'s message contains `within 300 ms`, and that `installReturned` is still false after `Start` threw;
  - this test has no `Stopwatch` or `Elapsed` assertion any more;
  - the 3054 assertions after the `try`/`finally` (single entry, `TimeoutMs` 300, `TimeoutException`) are unchanged, and the other test in the file is unchanged.
- C2: Production code is untouched and nothing injected is left. Verify: `git diff master --stat -- src` and `rg -n "STALL-INJECTION" src tests`. Expect: both print nothing.
- C3: Fail-before and mutants are recorded with the CI-shaped failure. Verify: read the #58 entry in `.claude/memory/journal.md`. Expect the entry to record:
  - the old test failing with `watch.Elapsed should be less than 00:00:04` when a 1.9 s stall is injected before the 3054 log in `InputEngine.Start`'s catch block, and the new test passing with the same stall;
  - mutants in `HookMessageThread` that fail the new test: Start ignoring the given deadline (the message names 5000 ms), Start waiting without a deadline, and Dispose joining the hook thread without a limit;
  - a Dispose `Join(10 s)` mutant that the new test does not catch, stated as a known gap.
- C4: Stable on 2 cores. Verify: from cmd in the Workdir, `set MSBUILDDISABLENODEREUSE=1`, build once, then 5 times run `start "" /affinity 3 /wait /b "C:\Program Files\dotnet\dotnet.exe" test --no-build --nologo tests\OtakKvm.Input.Tests\OtakKvm.Input.Tests.csproj --filter "FullyQualifiedName~InputEngineHookStartTests|FullyQualifiedName~HookMessageThreadTests"`. A `.cmd` file outside the Workdir is easiest, because Git Bash quoting of `start` fails with access denied. Expect: 5 runs, each 16 passed and 0 failed.
- C5: The full solution builds with 0 warnings and every test passes. Verify: run `dotnet build`, then the TKW test command above. Expect: the build has 0 warnings and 0 errors; the tests exit 0 with 0 failed. A test listed under "Known parallel-test flakes" in CLAUDE.md may be rerun alone and must then pass.
- C6: The learning is recorded. Verify: `rg -n "#58" .claude/memory/journal.md .claude/memory/rules.md`. Expect: a journal entry with symptom, root cause, reproduction, fix, verification and learning, and a `[test]` rule in rules.md saying not to bound a timeout path that contains a fixed bounded wait by wall-clock time but to assert the deadline from the exception and the hung callback's state, backed by #58.
- C7: No test runner is left behind. Verify: `tasklist | findstr /i "testhost"` after the runs. Expect: no `testhost.exe`.
