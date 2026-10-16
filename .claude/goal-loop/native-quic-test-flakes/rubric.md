# Goal: the two Native QUIC tests that failed on the 2-core CI runner no longer depend on how fast the runner answers a hello or runs SPAKE2, and still prove what they were written for (#60)
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch fix/60-native-quic-test-flakes)

Build/test via TKW: `"$LOCALAPPDATA/Programs/TKW/tkw.exe" run --caller claude --mode auto --format text --timeout-ms 900000 -- "C:/Program Files/dotnet/dotnet.exe" build|test ...` from the Workdir.
Helpers in `%USERPROFILE%\tmp\rubric-60\` (outside the repo, never committed):
- `inject.py I1|I2|I3|I4` adds a temporary stall to `src/OtakKvm.Transport.Native/Quic`:
  - I1: the server's hello reply waits 2 s (the test's idle timeout is 1.5 s);
  - I2: a `QuicPeer` read pump completes 3.5 s late;
  - I3: the joiner's two SPAKE2 steps stall 5 s and 5.5 s;
  - I4: the inviter never answers a pairing request.
- `mutate.py Ma|Mb|Md` adds a mutant:
  - Ma: the client ignores its liveness;
  - Mb: the server ignores its liveness;
  - Md: the test's idle-close allowance also covers the PING cases.
- `runpin.sh <label> <count> <filter>` builds nothing. It runs the Native test project `<count>` times pinned to 2 cores (`start /affinity 3`) and leaves `pin_<label>.log` there. Build `tests/OtakKvm.Transport.Native.Tests` after every inject/mutate/restore.
- Restore with `git checkout -- src tests` (the fix is committed).
- The test file as it was before the fix: `git show origin/master:tests/OtakKvm.Transport.Native.Tests/<file>`.

## Criteria
- C1: The fix changes tests only, and the contract docs are not contradicted. Verify: `git diff origin/master...HEAD --stat`, then read the diff of both test files and `src/OtakKvm.Transport.Native/Quic/NativeQuicLiveness.cs` / the `PairAsync` doc comment in `NativeQuicClient.cs`. Expect:
  - no file under `src/` changed;
  - `IdleSession_StaysOpenOnlyWithKeepAlive` forgives a failed connect only when no side sends PINGs and the error is `QuicException` with `QuicError.ConnectionIdle`, and still asserts in the PING cases that both sides stay open after three idle timeouts;
  - in the no-PING case, both sides' `Incoming.Completion` are awaited with a bound, not read at one instant;
  - `UnpairedClient_DuringAnInvitation_GetsNoSession_AndCanStillPair` passes `PairAsync` a `handshakeTimeout` and no test token that cancels earlier.
- C2: Fail-before, the idle test. Verify: put the `origin/master` version of `NativeReconnectLoopbackTests.cs` in place, `inject.py I1`, build, `runpin.sh old_I1 2 "FullyQualifiedName~NativeReconnectLoopbackTests.IdleSession"`. Restore the committed test, keep I1, build, `runpin.sh new_I1 2 ...`. Expect:
  - old: `(serverPings: False, clientPings: False, staysOpen: False)` fails both times with `QuicException : The connection timed out from inactivity.` from `NativeQuicClient.ConnectAsync`, which is the CI message of runs 38855595917 and 38832927534;
  - old: the two PING cases pass;
  - new: all 3 cases pass both times.
- C3: Fail-before, the late session end. Verify: as C2 with `inject.py I2` only (labels old_I2 / new_I2). Expect:
  - old: the no-PING case fails at `client.Incoming.Completion.IsCompleted`;
  - new: all 3 cases pass.
- C4: Fail-before, the pairing test, and its deadline. Verify:
  - as C2 with `NativeQuicPairingAuthorizationTests.cs` and `inject.py I3`, filter `FullyQualifiedName~UnpairedClient_DuringAnInvitation` (labels old_I3 / new_I3);
  - then with the committed test and `inject.py I4` only, run once (label hung_I4).
  Expect:
  - old_I3: fails with `OperationCanceledException : The operation was canceled.` from `NativeQuicClient.SendAsync` inside `PairAsync`, which is the CI message of run 38832927534;
  - new_I3: passes;
  - hung_I4: fails after about 60 s with `TimeoutException : The peer did not answer within 60000 ms.`
- C5: The fixed idle test still catches liveness bugs, and its allowance is needed. Verify: with no injection, on the committed tests:
  - run `mutate.py Ma`, then `Mb`, then `Ma Mb` (restoring and rebuilding between them), each with `runpin.sh <label> 1 "FullyQualifiedName~NativeReconnectLoopbackTests.IdleSession"`;
  - then run `mutate.py Ma` + `inject.py I1`, once without and once with `mutate.py Md`.
  Expect:
  - Ma fails `(False, True, True)`; Mb fails `(True, False, True)`; Ma+Mb fails `(False, False, False)`;
  - Ma+I1 fails `(False, True, True)` with `ConnectionIdle`;
  - Ma+I1+Md passes all 3 cases. This shows that without the `closesWhenSilent` guard, Ma would survive a stalled hello.
- C6: Full solution builds with 0 warnings and every test passes; the two fixed classes pass 10 runs pinned to 2 cores. Verify:
  - `git checkout -- src tests` and `git status --porcelain -- src tests` (empty);
  - TKW `dotnet build`, then TKW `dotnet test`;
  - `runpin.sh ten 10 "FullyQualifiedName~NativeReconnectLoopbackTests|FullyQualifiedName~NativeQuicPairingAuthorizationTests"`.
  Expect: 0 warnings, 0 errors; every assembly 0 failed; `pin_ten.log` has 10 `テストの実行に成功しました。` summaries, each with `テストの合計数: 15` and `成功: 15`, and no `失敗` line.
- C7: The finding is recorded. Verify: `rg -n "#60" .claude/memory/journal.md .claude/memory/rules.md`. Expect:
  - a journal entry with symptom, root cause, fix, verification (injections I1–I4, mutants) and learning;
  - a rules.md rule saying that a test's own time bound must not be tighter than the operation's documented deadline, and that a short QUIC idle timeout without PINGs also covers the hello exchange.
- C8: Nothing left behind. Verify:
  - `git status --porcelain -- src tests` after the runs;
  - `tasklist | findstr /i "testhost"`.
  Expect: no modified `src`/`tests` file and no `testhost.exe`.
