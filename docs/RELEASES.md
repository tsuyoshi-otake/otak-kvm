# otak-kvm — リリースノート

リリースは `vX.Y.Z` タグ push で `.github/workflows/release.yml` が起動し、
`build/installer/build-msi.ps1` (WiX 5.0.2) で MSI を作って、このファイルの
`## vX.Y.Z` 節をノートにした GitHub Release に MSI と SHA-256 を添付する
(v0.1.4 から。それより前の節には Velopack 前提の記述が残る)。インストーラーや
ワークフローを変える PR と手動実行では、MSI のビルドだけを行う。

## v0.1.4

v0.1.3 のあとの監査 (#24) で見つかった問題のうち 24 件を直した版。
再接続の弱さ、入力の取りこぼし・押しっぱなし、Matrix の幽霊スロット、
IPC とデータフォルダーの権限、診断ログを中心に変えた。

### 再接続・セッション

- 復帰時の再接続をまとめ、バックオフにゆらぎを入れ、正常なセッションのあとだけ
  リセットする (#4)
- 相手の名前解決を 1 ラウンド 1 回にし、最後に成功したアドレスへ戻る (#1)
- 15100 を制御ポートとして呼ばない。成功した接続先を再起動後も覚える (#3)
- ネットワークの変化が落ち着いたら再接続を起こす。電源とネットワークの
  イベントを記録する (#5)
- 切れたセッションを早く検出し、送信キューに上限を設け、終了理由を記録する (#2)
- ブリッジが拒否したセッションを閉じる。Matrix の保存に失敗したセッションは
  残す (#7)
- 受信ハンドシェイクに期限を設け、IPv4/IPv6 の両方で待ち受け、受信の結果を
  すべて記録する (#8)
- ルーターは相手を待たない。Native の送信も Legacy と同じくキューに積む (#20)
- 応答しないエージェントを起動役が再起動し、パイプが切れた理由をトレイに出す (#15)

### 入力

- 同じミリ秒のイベントをエコー防止が捨てないよう、イベントに番号を付ける (#10)
- 入力は操作対象のマシンにだけ送る。切り替え時と相手を失ったときに、押したままの
  キーを離す (#25, #9)
- 拒否された SendInput で例外を投げない。相手の Ctrl+Alt+Del は SendSAS で送る。
  デスクトップとセッションの切り替えでキーの状態をリセットする (#38)
- IPC の `switchActiveMachine` が実際に入力を移す (#13)
- フックのコールバックの例外を閉じ込め、止まったフックを入れ直し、フックの開始に
  期限を設ける (#36)

### Matrix

- `matrix.json` を原子的に書き、読めないファイルは残し、古い App の保存を
  マージし、重複を拒否する (#12)
- 幽霊スロットが増えないようにし、端の移動はオフラインのマシンを飛ばす (#11)

### セキュリティ

- IPC: リクエスト行に上限、他のセッションからの接続を拒否、止まったクライアントを
  切る (#22)
- MWB のコードを IPC に出さない。`uploadFile` の対象を限定する。環境変数と
  コマンドライン引数をプロファイルの上に重ねる (#17, #34)
- `%ProgramData%\otak-kvm` を SYSTEM と Administrators だけに限定する (#26)
- `appsettings.Development.json` を追跡しない (#19)

### 診断

- 各リンクの段階と最後の失敗を IPC・トレイ・ヘルスログに出す (#14)
- 繰り返す再接続ラウンドのログを抑え、ログを 2 週間保持する (#16)

### 配布

- `release.yml` を Velopack から MSI のビルドに変えた。WiX 5.0.2 と拡張 5.0.2 を
  固定し、アクションはコミット SHA で固定する (#39 の一部)

### 既知の制限

- 実機での確認はまだ。確認したのは自動テストだけ。
- 監査の残り 15 件 (#6, #18, #21, #23, #27〜#33, #35, #37, #39 の残り, #40) は
  未対応。
- MWB からドラッグ&ドロップで送られたファイルは保存されない (MWB はラベルに
  フルパスを入れるため。#32 で扱う)。
- アプリ内の自動更新 (Velopack) は MSI 版では動かない。更新は新しい MSI を
  入れる (#23)。
- UAC / ログオン画面 (secure desktop) にはまだ入力が届かない。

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
