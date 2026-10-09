# otak-kvm — リリースノート

リリースは `vX.Y.Z` タグ push で `.github/workflows/release.yml` が起動し、
Velopack の `vpk` で `publish/releases/` に Setup.exe + nupkg が生成されて
GitHub Releases に自動アップロードされる。

## v0.1.3 (ローカル MSI)

リモート未設定のため GitHub Releases ではなく、`build/installer/build-msi.ps1
-Version 0.1.3` が作る MSI をローカル配布物とする。タグ `v0.1.3`。

### 追加・変更

- **Windows Service + セッションエージェント** — インストール版の Service は
  セッション 0 で起動役に徹し、コンソールセッションに SYSTEM で自分自身を
  エージェントとして起動する (MWB と同じ構成)。入力のキャプチャ/送信と通信は
  エージェント側。ユーザー切替・ログオフ後は新セッションへ移動し、異常終了時は
  1〜30 秒のバックオフで再起動。
- **MSI インストーラ** (WiX v5) — Program Files 配置、LocalSystem 自動起動、
  プログラム単位のファイアウォール例外、スタートメニュー。
- **IPC パイプのアクセス制御** — Service (LocalSystem) と App (ユーザー) の
  アカウント差に対応する明示 DACL + 所有者検証。
- **クリップボード テキスト共有** — PowerToys MWB v0.101 と双方向。
- **トレイ** — ロゴ + 状態バッジのアイコン、メニュー先頭の状態行。
- **PC 名の自動取得**、App のメモリ削減 (SoftwareOnly 描画)。

### 既知の制限

- UAC / ログオン画面 (secure desktop) にはまだ入力が届かない。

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
- **Windows Service インストーラ**: Velopack の Setup.exe は user session 起動のみ。
  Service 込みのローカル配布は `build/installer/build-msi.ps1` が作る MSI
  (Program Files に配置、LocalSystem 自動起動、ファイアウォール例外、スタートメニュー)。
  Service 本体はセッション 0 で起動役に徹し、入力処理と通信はコンソール
  セッションに SYSTEM で起動したエージェントが担う (UAC / ログオン画面の
  secure desktop にはまだ追従しない)。
  framework-dependent なので .NET 10 Desktop Runtime が必要。

### ビルド要件

- Windows 11 (x64)
- .NET 10 RC1 (`global.json` に pin)
- `dotnet build` → `dotnet test`

### 参照

- `docs/DESIGN.md` — アーキテクチャ全体
- `docs/PROTOCOL-LEGACY.md` — MWB 互換プロトコル仕様
