# Rubric: bug hunt on fix/mwb-input-fidelity

Goal: the defects listed in the 2026-12-23 journal entry are fixed, each with a test that
fails on the old behaviour, and nothing else changed. Work is uncommitted on top of 99330ab.
Do not edit files in the repository. Tests are already built; run test projects one by one
with `dotnet test tests/<project> --no-build --nologo` (several may run in parallel).

- C1 Verify: run all 8 test projects under tests/. Expect: 0 failed in each.
- C2 Verify: `dotnet build -v q --nologo`. Expect: 0 warnings, 0 errors.
- C3 Verify: read `InputInjector.BuildKeyInput` and `KeyInjectionTests`. Expect: scan code 0, 0x80 and up,
  Pause, NumLock and Right Shift go by virtual key without KEYEVENTF_SCANCODE; every other key with a scan
  code still goes by scan code; press and release take the same route.
- C4 Verify: compare `LegacyEventConverter` with MWB's source (copies in the folder named in the task):
  Receiver.cs 140-155, Event.cs 100-116, InputHook.cs (WheelDelta), InputSimulation.cs, Common.cs 543-550.
  Expect: X button numbers, the 100000 offset and Awake match, and extreme int values cannot throw.
- C5 Verify: read `HotkeyProcessor`. Expect: a held hotkey fires once and stays absorbed; no sequence of
  missed key-ups leaves an ordinary key swallowed when Ctrl+Alt is not held.
- C6 Verify: read the diffs of ClipboardRelay, OtakKvmServiceClient, BoundedLineReader and their tests.
  Expect: no text up to 1,000,000 chars can pass the line limit; a longer one never reaches the pipe from the
  App; no peer -> false and an Information line; clipboard text never logged.
- C7 Verify: read the diffs of MatrixStore, MatrixIpcHandler, IpcPayloadReader. Expect: stored names win over
  sent ones; hex ids and this PC's own name are not stored; malformed input still ends as Invalid.
- C8 Verify: read the diffs of ProfilesViewModel.SaveAsync and ServiceRestart. Expect: a new profile never
  replaces a stored one of the same name in any case; the same process answering is never "Restarted".
- C9 Verify: `git diff` for unrelated changes, dead code, unreferenced members and doc statements that do
  not match the code (docs/LOGGING.md, docs/PROTOCOL-LEGACY.md, docs/DESIGN.md). Expect: none.
