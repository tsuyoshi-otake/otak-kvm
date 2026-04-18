# otak-kvm — リリースノート

リリースは `vX.Y.Z` タグ push で `.github/workflows/release.yml` が起動し、
Velopack の `vpk` で `publish/releases/` に Setup.exe + nupkg が生成されて
GitHub Releases に自動アップロードされる。

## v0.1.0 (未リリース)

最初のリリース候補。M1〜M7 完了、M8 配布パイプライン構築。

### 追加機能

- **Legacy (MWB) 互換 TCP トランスポート** (15101 制御、15100 クリップボード
  サブコネクションは未実装) — Mouse Without Borders 1.x (Win XP SP3) / 2.x
  (Win 11) と相互運用可能。
- **Native QUIC トランスポート** (ALPN `otak-kvm/1`, デフォルト UDP 15201)
  + mDNS ブロードキャスト (`_otak-kvm._udp.local.`)。
- **ペアリングフロー** — 6 桁 PIN を出し合う招待/参加モデル + SPKI pinning
  で MITM 防御。ペア済みピアは `%ProgramData%\otak-kvm\peers.json` に永続化。
- **Input HAL** (`WH_MOUSE_LL` / `WH_KEYBOARD_LL` + `SendInput`
  `ABSOLUTE | VIRTUALDESK`) — `OtakKvm:CaptureInput=true` で有効化。
- **Bridge** — Native ピア ⇄ Legacy ピア間の `InputEvent` ポンプ。
  `PacketRouter` の TTL origin cache でループ防止。
- **LegacyReconnector** — MWB より強い再接続: 指数バックオフ
  (1s/2s/4s/8s/16s/30s cap) + `Microsoft.Win32.SystemEvents.PowerModeChanged`
  フックで resume 時即時再試行。
- **WPF + WPF-UI トレイアプリ** — 全般 / ピア / Matrix / バージョン情報。
  CommunityToolkit.Mvvm ベースの ViewModel、IPC (`\\.\pipe\otak-kvm.service`
  JSON-RPC 2.0) で Service と通信。

### 既知の制限

- **暗号**: Native は自己署名 cert + SPKI pinning のみ (X.509 chain 検証なし)。
  ECDH は P-256 — 仕様上は X25519 だが .NET 10 managed API 未対応なので
  後方互換保持のまま後で差し替え予定。
- **クリップボード**: 小データ (<1MB) のインバンド path のみ。15100
  サブコネクションは未実装。
- **Windows Service インストーラ**: Setup.exe は user session 起動のみ。
  `sc create otak-kvm` で LocalSystem 登録する手順は今リリースでは手動。

### ビルド要件

- Windows 11 (x64)
- .NET 10 RC1 (`global.json` に pin)
- `dotnet build` → `dotnet test`

### 参照

- `docs/DESIGN.md` — アーキテクチャ全体
- `docs/PROTOCOL-LEGACY.md` — MWB 互換プロトコル仕様
