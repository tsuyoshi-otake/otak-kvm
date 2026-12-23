# Rubric: clipboard images (screenshots) between peers

Goal: an image copied on one PC can be pasted on the others, over QUIC and over the MWB protocol,
both ways, without echo, unbounded memory or a lost session. Work is uncommitted on top of 99330ab,
together with the earlier fixes of `.claude/goal-loop/input-fidelity/rubric.md`.
Do not edit files in the repository. Run test projects with
`dotnet test tests/<project> --no-build --nologo` (several may run in parallel).

- C1 Verify: run all 8 test projects under tests/. Expect: 0 failed in each.
- C2 Verify: `dotnet build -v q --nologo`. Expect: 0 warnings, 0 errors.
- C3 Verify: read `ClipboardPng`, `NativeEventCodec.Encode`, the IPC JSON options, `BoundedLineReader` and
  their tests. Expect: an image of exactly the limit, whatever its bytes, fits one QUIC frame and one pipe
  line; a larger one is refused before it reaches either.
- C4 Verify: compare the Legacy send and receive paths with MWB's source (copies in the folder named in the
  task: Clipboard-v0.102.3290.cs, SocketStuff-v0.102.cs, Receiver.cs). Expect: up to 1 MiB as packets 125 then
  76, contiguous; above as handshake type 79 and header `{size}*image`; an announcement (69) is answered by a
  connection of type 69 to the peer's port 15100, one at a time per machine, and only an image is read.
- C5 Verify: read the 15100 receive path. Expect: an image is accepted only from a machine with a live control
  session, and reaches the user session and the bridged peers once.
- C6 Verify: read `ClipboardSync`, `ClipboardEchoGuard`, `UserClipboard` and their tests. Expect: an applied
  image is never published again; text wins when a copy has both; do-not-share marks are honoured; pixel
  count is bounded before decoding.
- C7 Verify: read `PeerSendQueue` and its tests. Expect: a waiting image is dropped for newer clipboard
  content; no other event is ever dropped or reordered.
- C8 Verify: search the diff for logging. Expect: no image bytes, text, labels or file names in any log line.
- C9 Verify: background work (push, pull) in the diff. Expect: bounded in time and count, cancelled with the
  session, every branch ends in a log line or a delivered image, no unobserved exceptions.
- C10 Verify: `git diff` for dead code, unreferenced members and statements in docs/LOGGING.md,
  docs/PROTOCOL-LEGACY.md, docs/DESIGN.md and CLAUDE.md that do not match the code. Expect: none.
