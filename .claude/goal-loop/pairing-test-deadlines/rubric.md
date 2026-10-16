# Goal: the pairing tests give each pairing its own deadline instead of a test token that is tighter than a pairing's budget, and still prove what they were written for (#62, follow-up to #60)
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch fix/62-pairing-test-deadlines)

Build/test via TKW: `"$LOCALAPPDATA/Programs/TKW/tkw.exe" run --caller claude --mode auto --format text --timeout-ms 900000 -- "C:/Program Files/dotnet/dotnet.exe" build|test ...` from the Workdir.

## Criteria (graded by the independent verifier)
- C1: The change touches tests only, and only their deadlines. Verify: `git diff origin/master...HEAD --stat` and the diff of `tests/`. Expect:
  - no file under `src/` changed;
  - every `NativeQuicClient.PairAsync` call in `PairingFlowTests` and in `NativeReconnectLoopbackTests.FullRestart_...` passes `handshakeTimeout: PairingDeadline` and no test token;
  - the raw-joiner tests (`PairingResponse_StaysReadable_...`, `InvalidShare_...`, `InvitationReplaced...`) use `new CancellationTokenSource(PairingDeadline)`;
  - `AttemptsInProgress_...` sets the server's `HandshakeTimeout` to the same `PairingDeadline` as its own token;
  - `LastAllowedWrongPin_...` drops its 30 s token; a comment says its single-Refused assertion needs the five refusals within the server's 60 s refusal-log window, and that assertion's message names how long the five attempts took;
  - no other assertion changed, and `QuicPeerSessionEndTests` (where timing is the claim) is untouched.
- C2: The solution builds and the changed classes pass. Verify: TKW `dotnet build`, then TKW `dotnet test tests/OtakKvm.Transport.Native.Tests --no-build --filter "FullyQualifiedName~PairingFlowTests|FullyQualifiedName~NativeReconnectLoopbackTests"` once. Expect: 0 warnings and 0 errors; 18 tests, 0 failed.
- C3: The finding is recorded. Verify: `rg -n "#62" .claude/memory/journal.md`. Expect a journal entry with symptom, root cause, fix, verification and learning.
- C4: Nothing left behind. Verify: `git status --porcelain -- src tests` and `tasklist | grep -i testhost`. Expect no modified `src` or `tests` file and no `testhost.exe`.

## Fail-before (run once by the author, not re-run by the verifier)
Temporary stalls were injected into `src/OtakKvm.Transport.Native/Quic` (joiner: before `Spake2.Start`, before `TryFinish`, after the exchange; inviter: before its `Spake2.Start`), each below the server's 10 s per-step `HandshakeTimeout`, and the Native test project was run pinned to 2 cores (`start /affinity 3`). The injection was reverted (`git checkout -- src`) and never committed.
- Joiner 8000 ms, inviter 8000 ms: master's ValidPin, WrongPin, RelayInTheMiddle, AttemptsInProgress and LastAllowedWrongPin fail with `OperationCanceledException` (the test token); ToAHostWithoutPairing passes (no inviter SPAKE2). The fixed tests pass, except LastAllowedWrongPin, which then fails at its Refused count: five ~17 s attempts exceed the server's real-time 60 s refusal-log window.
- Inviter 16000 ms: master's StaysReadable (x2), InvalidShare and InvitationReplaced fail with `OperationCanceledException`; the fixed tests pass.
- Joiner 9000/0/4000 ms, inviter 7000 ms: master's FullRestart fails (`TaskCanceledException` from PairAsync's store save); the fixed test passes.
- Inviter 600000 ms (hung): the fixed ValidPin fails after 1 m with `TimeoutException: The peer did not answer within 60000 ms.`, InvalidShare after 1 m with `OperationCanceledException`; neither hangs.
