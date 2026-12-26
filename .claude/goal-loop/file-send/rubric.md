# Goal: a file sent from the App reaches an MWB peer, and only a file the peer took is reported as sent (#78)
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch fix/78-mwb-file-send, changes not committed)

Facts to check against:
- Issue #78 (`gh issue view 78`) holds the design. The repository is public.
- MWB's sources are at tag v0.103.3551 and v0.102.x of microsoft/PowerToys, `src/modules/MouseWithoutBorders/App/Core/Clipboard.cs` and `App/Class/SocketStuff.cs`.
- Tests on this PC: set `DOTNET_CLI_UI_LANGUAGE=en`. Do not stop the running `OtakKvm.Service.exe` or the tray, do not touch the clipboard, and do not send a file to a real machine. Do not edit files.

## Criteria
- C1: The fake receiver in the tests treats a push as MWB does.
  - Verify: compare `tests/OtakKvm.Service.Tests/MwbFileReceiver.cs` with MWB's `SendOrReceiveClipboardData`, `ShakeHand` and `ReceiveAndProcessClipboardDataCore`, both versions.
  - Expect: content is taken only after handshake type 79; the label's `image` / `text` prefix (any case) means clipboard content; the name is `Path.GetFileName(label)`; the older schemes read to the end of the stream; a refusal answers the handshake first.
- C2: A file arrives with its name and bytes in all four schemes, for 0, 1, 4096 and 300,001 bytes, also when it is called `image.png` or `Text notes.txt`.
  - Verify: `dotnet test tests/OtakKvm.Service.Tests --filter "FullyQualifiedName~FileUploadToMwbTests"`.
  - Expect: all pass; the test asserts name, content, scheme and post action 1.
- C3: A peer that refuses, cuts the transfer off or hangs is never reported as success, and a closed port is told apart from a refusal.
  - Verify: the same run, and `dotnet test tests/OtakKvm.Transport.Legacy.Tests --filter "FullyQualifiedName~ClipboardChannel|FullyQualifiedName~ClipboardImage|FullyQualifiedName~Authenticated"`; read `LegacyClipboardChannelClient.SendAsync`.
  - Expect: all pass; every path out of `SendAsync` after the connection is up is either "peer closed in good order after our end of writing" or an exception; no wait is unbounded.
- C4: otak-kvm tells the sender when it did not keep a file (handler false, handler throws, service stops), and still takes files from otak-kvm up to 0.1.14 (type 69, `file:name`).
  - Verify: tests in `LegacyClipboardChannelServerTests` and `ReceivedTransferHandlerTests`; read `ServeAsync` and `ReceivedTransferHandler`.
  - Expect: a reset in each such case; none for a saved file.
- C5: `uploadFile` keeps its safety rules: only known peers, checked before the file is opened; the file is opened with the caller's rights; at most 100 MB. No log line or RPC error holds the file name, the path or a security code.
  - Verify: read `FileUploadHandler.cs` against `git show HEAD:src/OtakKvm.Service/FileUploadHandler.cs`; run `FileUploadHandlerTests`; follow what `NdjsonRpcServer` logs for a method that throws.
  - Expect: all three rules hold, and no leak.
- C6: The code, scheme and port come from the live session, else from the outbound entry, else from the shared settings.
  - Verify: read `FindRoute`; the `ConnectedPeer_...`, `ConfiguredPeer_...` and `PeerWithItsOwnCode_...` tests.
  - Expect: tests for each, passing.
- C7: The App shows a Japanese reason for each `FileUploadFailure`, never the English text.
  - Verify: `dotnet test tests/OtakKvm.App.Tests --filter "FullyQualifiedName~Upload|FullyQualifiedName~FriendlyError"`.
  - Expect: all pass, one case per constant.
- C8: The whole solution builds without a warning and every test passes; no unused code is left (`ForUpload`, the `push` argument of `SendAsync`).
  - Verify: `dotnet build`; `dotnet test --no-build`; grep.
  - Expect: 0 warnings, 0 failed, no matches.
- C9: The docs match the code.
  - Verify: `docs/PROTOCOL-LEGACY.md` §12, `docs/DESIGN.md` §16 item 4, `docs/LOGGING.md` 6003 / 6006 / 6007, the clipboard paragraph of `CLAUDE.md`.
  - Expect: no statement the code contradicts.
