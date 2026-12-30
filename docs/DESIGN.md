# otak-kvm 設計書

> Status: Draft v0.1 (2026-04-18)
> Author: tsuyoshi-otake
> Target platform: Windows (x64 / ARM64)
> Runtime: .NET 10 (NativeAOT)

---

## 1. 背景と目的

Microsoft Mouse Without Borders (以下 MWB) は 2008 年に Truong Do によって設計された KVM-over-LAN ツールで、現在は PowerToys に統合されている。ワイヤプロトコルは 2008 年以降ほぼ変わっておらず、Windows XP SP3 時代の MWB 1.x と現行版 2.2.1.327 (PowerToys 同梱) は相互運用できる。例外は PowerToys 0.103 以降で、暗号とハンドシェイクを作り直しており、それより前の MWB とはつながらない (#76)。

一方で MWB には以下の構造的弱点がある:

- **再接続が脆弱**: 素の TCP + 独自ハートビート。スリープ復帰 / Wi-Fi ローミング / NIC 切替で張り直しに 30～60 秒かかる、あるいは UI から手動 Reconnect が必要になる。
- **発見が固定 IP ベース**: Machine Pool に IP をキャッシュするため、DHCP でアドレスが変わると壊れる。
- **暗号が古い**: AES-CBC + SHA1 派生鍵。AEAD でない。
- **自動更新なし**: 2021-03 の MSI のまま単体配布が停止している。
- **UI が WinForms**: 高 DPI / ダークテーマで破綻。

**otak-kvm** はこれらを解消する後継ツールとして以下を提供する:

1. **モダンなトランスポート** (QUIC + mDNS) により再接続/ローミングを構造的に解決
2. **MWB 互換レイヤ** を同梱し、XP SP3 を含む既存 MWB マシンとも透過的にメッシュ参加
3. **継続配布**: タグごとに GitHub Release へ MSI を出す (§12)
4. **WinUI 3** によるモダン UI

## 2. スコープ

### In scope
- Windows 10 21H2 以降 (x64 / ARM64) で動作する otak-kvm ネイティブ同士のマウス/キーボード/クリップボード共有
- MWB 1.x (XP SP3) から MWB 2.2.1.x (Win11) までの既存 MWB インスタンスとの相互運用
- 異種混成メッシュ (otak-kvm と MWB の混在)
- Windows Service による SYSTEM 権限での入力注入 (UAC プロンプト越しでも動作)

### Out of scope
- macOS / Linux サポート (将来的にやるとしても別フェーズ)
- ファイル転送の汎用プロトコル化 (MWB 互換のクリップボード経由ファイル共有のみ)
- モバイル (iOS/Android) 端末からの接続

### 非目標
- MWB のバグ/UX 癖を再現すること (互換は wire 形式のみ)
- MWB の画面プレビュー機能の完全再現 (v1 では省略可)

---

## 3. 全体アーキテクチャ

```
┌─────────────────────────────────────────────────────────────────┐
│ Windows 11 (otak-kvm ホスト A)                                   │
│                                                                  │
│  ┌────────────────────┐       ┌──────────────────────────┐     │
│  │ OtakKvm.App        │◀─IPC─▶│ OtakKvm.Service (SYSTEM) │     │
│  │ (WinUI 3 / user)   │ Pipe  │                          │     │
│  └────────────────────┘       │  ┌────────────────────┐  │     │
│                                │  │ Input HAL          │  │     │
│                                │  │  (Hook / Inject)   │  │     │
│                                │  └────────┬───────────┘  │     │
│                                │           │              │     │
│                                │  ┌────────▼───────────┐  │     │
│                                │  │ PacketRouter       │  │     │
│                                │  │  (InputEvent bus)  │  │     │
│                                │  └──┬──────────────┬──┘  │     │
│                                │     │              │     │     │
│                                │  ┌──▼──────┐  ┌────▼───┐ │     │
│                                │  │ Native  │  │ Legacy │ │     │
│                                │  │  QUIC + │  │  TCP   │ │     │
│                                │  │  mDNS   │  │ 15101  │ │     │
│                                │  │         │  │ (ctrl) │ │     │
│                                │  │         │  │ 15100  │ │     │
│                                │  │         │  │ (clip) │ │     │
│                                │  └──┬──────┘  └───┬────┘ │     │
│                                └─────┼─────────────┼──────┘     │
└──────────────────────────────────────┼─────────────┼────────────┘
                                       │             │
                 ┌─────────────────────┘             └────────────┐
                 │                                                 │
                 ▼                                                 ▼
  ┌──────────────────────────┐              ┌────────────────────────────┐
  │ Windows 11 (otak-kvm B)  │              │ Windows XP SP3             │
  │                          │              │  MWB 1.x (.NET 3.5)        │
  │  QUIC over UDP           │              │  TCP 15100                 │
  └──────────────────────────┘              └────────────────────────────┘
```

- **otak-kvm ↔ otak-kvm**: QUIC (0-RTT 再開, AES-GCM, mDNS 発見)
- **otak-kvm ↔ MWB**: TCP 15100/15101 + MWB 独自 `DATA` パケット + AES-CBC (PowerToys 0.103 以降は AES-GCM)
- **混成メッシュ**: otak-kvm ホストがブリッジとして振る舞い、両プロトコル間で `InputEvent` を双方向に変換

---

## 4. コンポーネント構成

| プロジェクト | 責務 | 主要依存 |
|---|---|---|
| `OtakKvm.Core` | `InputEvent`, `IPeer`, `MachineMatrix`, `PacketRouter` などプロトコル非依存の内部ドメイン | なし (純 netstandard) |
| `OtakKvm.Transport.Native` | QUIC トランスポート、mDNS 広告、X25519 ハンドシェイク | `System.Net.Quic`, `Makaretu.Dns` |
| `OtakKvm.Transport.Legacy` | MWB 互換の TCP トランスポート。`DATA` 構造体 / `PackageType` / AES-CBC 暗号の移植 | なし (MWB コードを MIT ライセンス下で参考) |
| `OtakKvm.Bridge` | Native ⇄ Legacy 間の `InputEvent` 変換、ルーティングループ防止 | Core, Transport.* |
| `OtakKvm.Input` | Win32 低レベルフック (WH_MOUSE_LL / WH_KEYBOARD_LL) + `SendInput` 注入 | Core |
| `OtakKvm.Service` | Windows Service ホスト (SYSTEM) | `Microsoft.Extensions.Hosting.WindowsServices`, 上記全部 |
| `OtakKvm.Ipc` | App ⇄ Service 間の named pipe プロトコル | Core |
| `OtakKvm.App` | WinUI 3 設定/状態 UI (user) | WinUI 3, Ipc |

---

## 5. ドメインモデル

### 5.1 `InputEvent` (中核)

otak-kvm の内部で流れる共通イベント型。Native / Legacy どちらのトランスポートから来たイベントもここに正規化される。

```csharp
public abstract record InputEvent(
    MachineId Origin,       // 発生元マシン (ループ防止)
    MachineId Target,       // 宛先マシン (FlowFrom ルールで導出)
    long TimestampUnixNs)   // 発信側の単調増加タイムスタンプ (ミリ秒精度)
{
    long Sequence { get; init; }  // 同じミリ秒のイベントを区別する番号 (0 = なし)
}

public sealed record MouseMoveEvent(
    MachineId Origin, MachineId Target, long TimestampUnixNs,
    int DeltaX, int DeltaY,
    bool Absolute, int VirtualX, int VirtualY) : InputEvent(...);

public sealed record MouseButtonEvent(
    MachineId Origin, MachineId Target, long TimestampUnixNs,
    MouseButton Button, ButtonState State) : InputEvent(...);

public sealed record MouseWheelEvent(
    MachineId Origin, MachineId Target, long TimestampUnixNs,
    int DeltaV, int DeltaH) : InputEvent(...);

public sealed record KeyEvent(
    MachineId Origin, MachineId Target, long TimestampUnixNs,
    ushort VirtualKey, ushort ScanCode, KeyState State) : InputEvent(...);

public sealed record ClipboardTextEvent(...) : InputEvent(...);
public sealed record ClipboardImageEvent(...) : InputEvent(...);
public sealed record ClipboardFilesEvent(...) : InputEvent(...);

public sealed record PeerHelloEvent(...) : InputEvent(...);
public sealed record PeerHeartbeatEvent(...) : InputEvent(...);
public sealed record PeerGoodbyeEvent(...) : InputEvent(...);
public sealed record MatrixUpdateEvent(...) : InputEvent(...);
```

### 5.2 `MachineId`

```csharp
public readonly record struct MachineId(uint Value)
{
    // MWB 互換の 32bit: SHA256(MAC || UTF-8 の PC 名) の先頭 4 バイト
    public static MachineId FromMachine(string hostName, PhysicalAddress mac) { ... }
}
```

MWB のマシン ID は 4 バイト整数で、MAC 下位 + ホスト名ハッシュから生成される。otak-kvm はこれと衝突しないように生成ポリシーを分けるか、マシン定義をユーザが直接管理できるようにする。

**自機 ID の保存 (#23)**: 自機 ID は、初回起動時に Up の最初の NIC の MAC と PC 名から `FromMachine` で導出し、`%ProgramData%\otak-kvm\machine-id.json` に保存する (`SelfIdStore`)。以後は保存した値を使うので、VPN や Hyper-V のアダプターが増えて最初の NIC が変わっても ID は変わらない (変わると `MatrixStore.EnsurePeer` が新しい ID を (0,0) に置いてしまう)。導出し直すのは、PC 名が変わったとき (イメージの複製など。ファイルには PC 名のハッシュだけを持つ) と、ファイルが読めない・壊れているときだけ。どの場合も起動時に 9009 SelfIdentity を 1 行出す。保存に失敗しても、その回は導出した ID で動く。

### 5.3 `IPeer`

```csharp
public enum PeerKind { Native, Legacy }
public enum PeerState { Discovered, Handshaking, Connected, Degraded, Lost }

public interface IPeer : IAsyncDisposable
{
    MachineId Id { get; }
    string DisplayName { get; }
    PeerKind Kind { get; }
    PeerState State { get; }

    // トランスポートが状態を変えたら発火
    event Action<IPeer, PeerState> StateChanged;
    // 受信イベントを PacketRouter に流す
    ChannelReader<InputEvent> Incoming { get; }

    Task SendAsync(InputEvent evt, CancellationToken ct);
    Task ReconnectAsync(CancellationToken ct);
}
```

### 5.4 `MachineMatrix`

ピアの 2D レイアウト (MWB 互換: 最大 4 スロットの 2x2)。otak-kvm native は最大 16 スロット (4x4) まで拡張する。Legacy ピアには行列を送らない (`MatrixUpdate` に当たる MWB パケットはなく、`LegacyEventConverter.FromInputEvent` は null を返す)。

```csharp
public sealed class MachineMatrix
{
    public Size Dimensions { get; }                      // 例: (4, 4) for native
    public ImmutableDictionary<(int X, int Y), MachineId> Slots { get; }

}
```

1 台は 1 マスだけに置く。同じ ID を 2 マスに置く行列はコンストラクターが拒否する (#12)。

**端の移動** (#11): `FindNeighbour` は押した方向へマスを順に進み、空きマスと「使えない」マシン (セッションのない相手) を飛ばして、最初に使えるマシンを返す。自機は常に使える。端で折り返さない。使えるマシンがなく、途中で飛ばしたマシンがあれば、一番近いものを `NoLiveNeighbour` (Debug) の Target に出す。何もなければ `NoNeighbour`。

**接続時の配置** (`MatrixStore.EnsurePeer`、#11):
- 最初に、接続した相手と、行列にいて接続中のマシンを「今見た」とする。名前がなく、接続しておらず、最後に見てから 7 日 (`GhostRetention`) 以上たったマシンのスロットは削除する (4005)。名前のあるマシン、接続中のマシン、自機は消さない
- そのあと、上から順に最初に当てはまる規則を使う
  1. 自機か `None` なら何もしない
  2. 自機にスロットがなければ (0,0) に置く
  3. その ID にスロットがあればそのまま (名前だけ更新)。ただし、同名のスロットが空くのを待っている相手で、同名の切断中マシンのスロットがあれば、そこへ移る (`MovedToSameName`)。移るのは 1 回だけ
  4. 同じ表示名 (大文字小文字は区別しない) のスロットがあれば、読み順 (y, x) で最初の「接続していないマシン」のスロットを新しい ID が引き継ぐ (`ReplacedSameName`)。接続中のスロットは奪わない
  5. 読み順で最初の空きマス、または接続していない名前なしの ID のマスに置く。同名のスロットがすべて接続中だった相手は「待ち」にする (規則 3)。待ちはメモリだけに持ち、App の保存でその相手を置いたら解除する
  6. どこにも置けなければ `NoRoom`
- 相手が別の ID で戻ってくることがある (PC 名の変更や、#46 より前の版: MWB の相手の ID をハンドシェイクのランダムな Src から取っていたので、接続のたびに変わった)。規則 3・4 で、同じ名前の再接続は古いスロットを引き継ぎ、スロットが増えない。名前でしか見分けないので、同名の別 PC はスロットを入れ替えることがある
- matrix.json はスロットごとに `LastSeen` (UTC) を持つ。同じマシンについては 1 日に 1 回までしか書き直さない。`LastSeen` のない古いファイルは、読み込んだ時刻を最後に見た時刻とし、次の接続でファイルに書く。再起動のたびに 7 日を数え直さないため

**保存** (`OtakKvm.Service`、#12):
- `MatrixFile` が matrix.json の形式と書き込みを持つ。書き込みは一時ファイル → ディスクへフラッシュ → 置き換えの順で、途中で失敗しても元のファイルはそのまま残る。読めないファイルや不正な配置 (同じ位置・同じ ID の重複、範囲外) は時刻付きの `.bak` に写してから空の配置で始め、上書きで失わない
- `MatrixStore` が配置の規則と改訂番号を持つ。改訂番号はインスタンスごとに乱数から始まり、変わるたびに 1 増える。直近 32 件の配置を覚えている
- App の `saveMatrix` は、編集を始めたときの改訂番号を一緒に送る。その後に接続で置かれたピアは保存後も残す (同名の置き換えなら編集で動かした先、空いていれば元のマス、なければ最初の空き、それもなければ外して件数を返す)。知らない改訂番号 (0、Service の再起動前、32 件より前) は Stale として何も変えず、App が読み込み直す
- 配置から外した PC の名前は `MatrixStore` から消える。App で置き直したときは、`saveMatrix` のスロットの表示名を使う (`MatrixStore` が名前を知らないマシンだけ。16 進の ID は名前とみなさない)。名前がないと、その PC の切断中にマスを別の PC に取られる
- 保存はファイルを書けたときだけメモリに反映する (WriteFailed なら何も変わらない)。結果は Saved / Merged / Stale / Invalid / WriteFailed のどれかで App に返し、4004 MatrixSaved に出す

---

## 6. プロトコル

### 6.1 Native プロトコル (otak-kvm ↔ otak-kvm)

**トランスポート**: QUIC (IETF RFC 9000, TLS 1.3 baked-in)。UDP ベースなので NIC 切替で connection migration が働く。

**発見**: mDNS (`_otak-kvm._udp.local`). 現状は自分を広告する (`MdnsAdvertiser`) だけで、ブラウズ (発見) 側は実装していない (未使用だった `MdnsBrowser` は #23 で削除)。発信先はペアリングで覚えた endpoint (`PairedPeer.DialEndpoint`、下の再接続戦略)。TXT レコードに以下を含める:
```
ver=1
id=<MachineId hex>
name=<hostname>
pubkey=<X25519 public key, base64>
```

**ハンドシェイク**:
1. クライアントが QUIC ハンドシェイク開始 (TLS 1.3)。証明書は自己署名 + pinned by `pubkey` in mDNS TXT
   - **実装 (#29)**: 証明書の鍵は CNG に保存した持ち出し不可の RSA-2048 (`NativeIdentity`)。再起動しても指紋は変わらず、ペアリング時にその指紋をピン留めする。接続する側は、ピン留めした指紋 (`expectedFingerprint`) 以外のサーバーには接続しない
2. 初期ストリーム (bidirectional, id=0) で `Hello { version, machine_id, display_name, capabilities }` を交換
3. `capabilities` に `clipboard`, `image`, `files`, `legacy-bridge` などを宣言
4. 以降は目的別ストリームを開く:
   - Stream 1: `InputEvent` (unidirectional, 各方向 1 本)
   - Stream 2+: Clipboard 大きめ転送 (bidirectional, 動的に開閉)

**パケットフォーマット** (Stream 1 の `InputEvent`):

長さ prefix + MessagePack / protobuf のどちらか。設計としては **protobuf** を採用 (schema evolution の容易さ):

```proto
message Envelope {
  uint32 origin = 1;
  uint32 target = 2;
  sfixed64 timestamp_ns = 3;
  oneof payload {
    MouseMove mouse_move = 10;
    MouseButton mouse_button = 11;
    MouseWheel mouse_wheel = 12;
    Key key = 13;
    ClipboardText clipboard_text = 20;
    Heartbeat heartbeat = 90;
    Goodbye goodbye = 91;
  }
}
```

**実装上の上限 (#30)**: 現行 MVP の封筒は `[uint32-LE 長さ][JSON]` (`NativeEventCodec`)。1 フレームは 16 MiB 以内。最初の Hello / ペアリング要求は 4 KiB 以内で、accept から 10 秒以内に届かなければ切断する。ハンドシェイク待ちは同時 16 本まで (`NativeQuicServerLimits`)。知らない type のイベントは読み飛ばし、セッションは続ける (1037)。

**再接続戦略**:
- QUIC の connection migration で NIC 変更 / ローミングは透過
- **実装 (#29)**: 参加側 (招待に応じた側) が、ペアリング時に接続した相手の endpoint (`PairedPeer.DialEndpoint`) へ発信する。招待側は待ち受けるだけ。ピンごとに `NativeReconnector` を 1 つ動かし (`NativeReconnectorSet` がピンの追加・削除・変更に追従)、セッションが終わるか接続に失敗すると 1 s から倍々で上限 30 s (±20 % ジッター) のバックオフ後に再接続する。60 s 続いたセッションの後と、`NotifyNetworkResume` (復帰・ネットワーク変化・再接続ホットキー) でバックオフは最初に戻り、200 ms 以内の通知は 1 回にまとめる
- 死活監視は QUIC の keepalive (5 s ごとの PING) と idle timeout (15 s、`NativeQuicLiveness`)。相手が黙ると 15 s でセッションが終わり、再接続ループに戻る
- 未実装: mDNS で再発見したときの即時再試行、同じ指紋の古いセッションの即時置き換え (idle timeout とバックオフに任せる)

### 6.2 Legacy プロトコル (otak-kvm ↔ MWB)

> 詳細は [`docs/PROTOCOL-LEGACY.md`](PROTOCOL-LEGACY.md) を参照。本節はサマリ。

**トランスポート**: 2 本の TCP コネクションを使う。既定ベースポートは `TcpPort = 15100`:
- **制御/入力用**: `TcpPort + 1 = 15101` (`MessageServer` / `MainTCPRoutine`)
- **クリップボード用**: `TcpPort = 15100` (`ClipboardServer`, 大きめデータ転送時のみ都度 connect)

**パケット**: MWB の `DATA` 構造体 (`[StructLayout(LayoutKind.Explicit)]`)。**固定サイズ 32B (small) / 64B (big)**。
MWB の `Core/Package.cs` で `PACKAGE_SIZE = 32`, `PACKAGE_SIZE_EX = 64`:

```csharp
[StructLayout(LayoutKind.Explicit, Size = 64)]   // 64B で固定、small は先頭 32B のみ使う
internal struct LegacyDATA
{
    [FieldOffset(0)]  public PackageType Type;   // 4B (byte[0] がヘッダ: Type/Checksum/Magic)
    [FieldOffset(4)]  public int Id;             // 4B
    [FieldOffset(8)]  public uint Src;           // MachineId
    [FieldOffset(12)] public uint Des;           // MachineId
    [FieldOffset(16)] public long DateTime;      // 8B (union の一員)
    [FieldOffset(16)] public MOUSEDATA Md;       // union: Mouse packet
    [FieldOffset(16)] public KEYBDDATA Kd;       // union: Keyboard packet
    [FieldOffset(16)] public uint Machine1;      // union: Handshake
    [FieldOffset(20)] public uint Machine2;
    [FieldOffset(24)] public uint Machine3;
    [FieldOffset(28)] public uint Machine4;
    // ここまで 32B = PACKAGE_SIZE (small packet)
    [FieldOffset(32)] public long MachineNameP1; // 以下 32B は big packet (Hello / Heartbeat / Handshake 等)
    [FieldOffset(40)] public long MachineNameP2;
    [FieldOffset(48)] public long MachineNameP3;
    [FieldOffset(56)] public long MachineNameP4;
}
```

**ヘッダ** (最初の 4 バイト):
- `bytes[0]` = `PackageType`
- `bytes[1]` = checksum (`bytes[2..32]` の単純バイト和)
- `bytes[2]` = magic の bit 16-23 (`(MagicNumber >> 16) & 0xFF`)
- `bytes[3]` = magic の bit 24-31 (`(MagicNumber >> 24) & 0xFF`)

`PackageType` enum は MWB の `PackageType.cs` をそのまま移植 (25 個の具体値 + Invalid/Error/Matrix フラグ)。

**暗号** (MWB `Core/Encryption.cs`): 方式は 4 つで、`MwbCompat` が Garage (2.2.1 まで)、PowerToys (0.64〜0.100)、PowerToysSalted (0.101〜0.102)、PowerToysAuthenticated (0.103 以降) を区別する。選ぶのは `MwbSecureStreams` だけ。着信は設定に関係なく 4 方式とも受け、最初の 4 バイトが `MWB\x01` なら 0.103 の方式、それ以外は試し復号で見分ける。同じ接続の中で旧方式には切り替えない (#76)。対応表は [`PROTOCOL-LEGACY.md`](PROTOCOL-LEGACY.md) §16.1。以下は PowerToys 0.100 までの値:
- **鍵導出**: `Rfc2898DeriveBytes(passphrase, salt, 50000, HashAlgorithmName.SHA512)` で **32B (=256bit)**
  - `passphrase` = ユーザ入力のセキュリティコード (最低 16 文字)
  - `salt` = `ulong.MaxValue.ToString()` = `"18446744073709551615"` (20B)
- **暗号スイート**: AES-**256**-CBC、`PaddingMode.Zeros`、`BlockSize = 16`
- **IV**: 初期 IV は `"18446744073709551615"` を 16B に切り詰め (`"1844674407370955"`)、以降は CBC で連鎖
- **Magic number**: SHA-512 を初回ハッシュ後 **50000 回反復** し、`(h[0]<<23) + (h[1]<<16) + (h[-1]<<8) + h[2]` (OR ではなく加算) で 32bit 抽出。上位 16bit のみパケット検証に使う

PowerToys 0.103 以降は、両側が平文の hello (38 バイト) を交換し、セキュリティコードと両方の hello から方向ごとの鍵を作る (PBKDF2-SHA512、10 万回)。以後は AES-256-GCM のレコード (最大 16 KiB) で、改ざん・欠落・順番の入れ替えを検出する。詳細は `PROTOCOL-LEGACY.md` §7.5、実装は `MwbAuthenticatedStream` (#76)

**ハンドシェイク** (MWB プロトコル、PowerToys 0.102 まで。0.103 以降は ID と名前を載せた `Handshake` を互いに 1 個送るだけで、ACK はない: `PROTOCOL-LEGACY.md` §10.5):
1. Client: TCP 15101 に connect し、`Handshake` パケットを **10 連射** (Machine1-4 はランダム値)
2. Server: 最初の `Handshake` を受け取ったら `HandshakeAck` を返す。`Machine1..4` は **ビット反転** (`~`) した値を詰める
3. Client: 返ってきた ACK の `Machine1..4` が `~(元の値)` と一致するかを検証
4. 検証成功で `SocketStatus = Connected`、以降 `Mouse` / `Keyboard` / `Heartbeat` を流す
5. ACK 検証失敗が 10 回を超えると `InvalidKey` で強制切断

**再接続戦略**:
- MWB 由来の弱点は残る (素の TCP、NIC 切替非対応)
- 連続 5 エラーでソケット閉鎖、60 秒接続タイムアウト
- WSAEADDRINUSE (10048) は 10 秒 sleep、その他は 5 秒 sleep
- 指数バックオフは otak-kvm 側で強化 (MWB は単純間隔)。`LegacyReconnector` の待ち時間は 1 → 2 → 4 → 8 → 16 → 30 秒で、±20% のジッターを付ける。試行が終わるたび (接続失敗でも、つながってすぐ切れたセッションでも) 1 段上がり、最初に戻るのは 60 秒以上続いたセッションのあとと、復帰通知 (スリープ復帰・再接続ホットキー) のときだけ。復帰通知は 200 ms の窓でまとめ、何回呼ばれても早めの試行は 1 回 (#4)
- 名前解決は 1 ラウンドに 1 回 (既定 5 秒で打ち切り) で、全候補がその結果の IP アドレスに接続する。前回のセッションで使ったアドレス (IPv6 のゾーン ID 込み) は、解決結果に含まれる間は先頭で試し、解決に失敗したときはそれだけに接続する。解決結果に含まれなくなったら (ゾーン ID が変わったときなど) 使わない。拒否・タイムアウトしたエンドポイントは同じラウンドで別の暗号方式でも再接続しない。失敗したラウンドは、どこまで進んだか (NameResolution / Unreachable / Timeout / Refused / Handshake) をログに出す (#1)
- 接続候補 (`LegacyCompatPlanner.BuildCandidates`): MWB のポート設定は `TcpPort` 1 つだけ (PowerToys の既定は 15100)。制御チャネルは `TcpPort + 1` で待ち受けて相手の `TcpPort + 1` に接続し、`TcpPort` 自体はクリップボード用サーバーなので制御のハンドシェイクには応答しない。そのため、ピアに設定したポートは制御ポートとして扱う (App の既定は 15101)。例外は 15100 で、MWB の設定画面に出るベースポートなので 15101 に読み替える。15100 を制御ポートとして試すことはない。それ以外のポートは設定どおりで、MWB でベースポートを変えている場合は「ベース + 1」を設定する。暗号方式を固定していなければ、共通の設定の方式を先頭に、残りを新しい順 (0.103 以降、0.101〜0.102、0.100 以前、Garage) に、4 方式ともこのポートで試す (#3、#76)
- 最後に成功した候補 (ポートと暗号方式) とアドレスは、ピアのホストごとに `%ProgramData%\otak-kvm\legacy-endpoints.json` に保存する (`LegacyEndpointHistory`、変わったときだけ書く)。再起動後の最初のラウンドはその候補から試し、名前解決に失敗したときは保存したアドレスに接続する。今の設定にない候補は無視するので、古い記録が設定にないポートや方式を足すことはない。読めない・書けないときは 1027 を出し、全候補を試す動作に戻る (#3)
- ネットワークの変化 (`NetworkChange.NetworkAddressChanged` / `NetworkAvailabilityChanged`、Wi-Fi の再接続、DHCP の更新、IPv6 のゾーン変更など) も復帰通知として扱う (`NetworkChangeMonitor`)。Windows は 1 回の再接続でアドレス変更を何度も通知するので、1.5 秒変化がなくなるまで (最初の変化から最長 5 秒) まとめ、1 回分として 1028 NetworkChanged を 1 行出して全 reconnector を起こす。使えるネットワークがないときは起こさない (失敗するだけのラウンドでバックオフを戻さないため)。スリープと復帰も 1029 PowerModeChanged に出し、復帰で全 reconnector を起こす。どちらも reconnector がなくても購読し、受信側の切断と突き合わせられるようにする。名前解決は毎ラウンドやり直すので、捨てるべきアドレスのキャッシュはない (前回のアドレスは解決結果に含まれる間の優先と、解決に失敗したときの代わりにしか使わない) (#5)
- セッションの死活 (`LegacyPeer`、`LegacyLiveness`): 両方向のソケットに TCP keep-alive (5 秒無通信で開始、1 秒間隔で 3 回) と `TCP_MAXRT` 8 秒を設定し、消えたホストを約 8〜13 秒で見つける (既定の再送打ち切りは約 20 秒)。受信の無通信タイムアウトを一律にかけないのは、MWB が Heartbeat を 1〜5 分に 1 回しか送らないため (`helperTimer` 100 ms × `count % 600`、`BlockScreenSaver` でなければ `count % 3000`)。代わりに、Heartbeat 系フレームが 7.5 秒 (IdleTimeout の半分) 以内の間隔で 30 秒 (2 倍) 続いた相手 (5 秒ごとに送る otak-kvm) にだけ、15 秒の無受信で切る。どの相手にも上限をかけたいときは `LegacyMaxSilenceSeconds` (既定 0 = 無効) を使う。1 回の書き込みが 5 秒を超えたら (相手が読まなくなった) 切る。送信キューは 256 件で頭打ちにし、あふれている間はマウス移動だけを最後の移動にまとめる (相対は足し、絶対は置き換える)。キーとボタンは捨てない。切れた理由は最初の 1 つだけを 1022 (Reset / TcpTimeout / WriteTimeout / IdleTimeout など) か 1021 StreamEnded に出し、reconnector は 1014 にどこで気づいたか (Session / SocketPoll) を出す (#2)
- 受信側 (`LegacyTcpServer`、`LegacyListener`): 制御 (15101) とクリップボード (15100) の待ち受けは IPv6 のワイルドカードにデュアルモードで bind し、IPv4 と IPv6 の両方の相手を受ける (相手の名前が IPv6 にしか解決されない環境でも届く。QUIC と同じ)。IPv4 の相手は `::ffff:a.b.c.d` で届くので、同一サブネットの判定の前に IPv4 に戻す (ログの Endpoint も IPv4 で出す)。暗号方式の判定 (既定 10 秒) を通ったあとのハンドシェイクにも 10 秒の期限を付け、黙ったクライアントがサービス停止までタスクとソケットを持ち続けないようにする。受け付けた接続は、サービスの停止中を除き、1034 InboundAccepted か 1033 InboundRejected (Reason 付き) のどちらか 1 行で終わる (#8)

### 6.3 ブリッジルール (Bridge)

otak-kvm ホスト A が Native ピア B と Legacy ピア XP の両方に接続している場合、A はブリッジとして振る舞う。

**変換ルール**:

| Native 方向 | Legacy 方向 |
|---|---|
| `MouseMoveEvent {VirtualX, VirtualY}` | `LegacyDATA {Type=Mouse, Md.X, Md.Y}` |
| `MouseMoveEvent {DeltaX, DeltaY}` (相対) | 同じ型で、`Md.X` / `Md.Y` をそれぞれ 0 から 100000 離した値。(0, 0) は `Awake` |
| `MouseButtonEvent` (X ボタン) | `Md.WheelDelta` にボタン番号 (1 か 2) |
| `KeyEvent {VirtualKey, ScanCode, State}` | `LegacyDATA {Type=Keyboard, Kd.wVk, Kd.dwFlags}` (スキャンコードは送れない) |
| `ClipboardTextEvent` | 制御コネクション (15101) に `ClipboardText` + `ClipboardDataEnd` としてインライン送信 (1 MiB 超は送らない) |
| `ClipboardImageEvent` | 1 MiB 以下は同じ制御コネクションにインライン。超えたら相手の 15100 に push で送信 |
| `MouseWheelEvent` | `LegacyDATA {Type=MouseWheel, Md.dwMouseData}` |

**ループ防止**:
- `InputEvent.Origin` フィールドでルーティングテーブルを管理
- ブリッジは `evt.Origin` がブリッジ自身のマシン ID でない限り、受信したイベントを他のピア全員に flood しない
- 具体的には `PacketRouter` が「このイベントは XP から来て既に B に送った」という履歴 (TTL 付き短命キャッシュ) を持つ
- キャッシュのキーは (`Origin`, `TimestampUnixNs`, `Sequence`)。タイムスタンプはミリ秒精度なので、同じミリ秒の押下と解放を区別するために `Sequence` を含める。ローカル発のイベントはルーターが連番を振り、Legacy から受けたイベントは MWB の `DATA.Id` を使う。期限は受信した時刻（ローカルの単調時計）で判定する
- 自分が発信元のイベント (`Origin == SelfId`) が戻ってきたら、キャッシュを見ずに捨てる。ローカル発のイベントはキャッシュで判定しない
- クリップボードは MWB の中継のたびに origin とタイムスタンプが差し替わるため、上のキャッシュでは一周を検知できない。`ClipboardLoopGuard` が中身のハッシュで別に見ていて、ピアが 2 台以上つながっている間だけ働く (1 台なら一周しようがなく、戻ってきたのはユーザがもう一度コピーしただけ)。窓はテキスト 10 秒、画像 2 分 (遅い回線で 1 ホップにかかる時間)

**送信の非同期化** (#20):
- `IPeer.SendAsync` はキューに積んですぐ返す契約。Legacy / Native とも `PeerSendQueue` (Core) に積み、書き込みは各トランスポートの write pump が行う。マウス移動だけを上限 256 件で間引き、それ以外は落とさない
- ルーターはピアの送信を待たない。完了していない送信があるピアは、完了するまで以降のイベントを送らずに飛ばす (2013 PeerSendStalled / 2014 PeerSendResumed、9001 の `StalledSkipped`)。同じピアへ並行に送らないので、そのピアへの順序は保たれ、ほかのピアへの入力は遅れない
- 書き込みが止まったままのセッションを終わらせるのはトランスポートの役目 (Legacy は 1022 WriteTimeout、Native は #30)

**1 台に 2 本のセッション** (#46):
- MWB は相手 1 台ごとに 2 本の接続を持つ (自分からつないだ 1 本と、受け入れた 1 本)。どちらも相手自身の MachineId (HandshakeAck の Src) を名乗り、MWB はすべてのパケットを同じ Id で 2 本の両方に書く
- ブリッジは ID ごとに primary と standby (待機) を 1 つずつ持つ。ルーターに載るのは primary だけ。2 本目の生きたセッションは standby になる (1008 PeerStandby)。生きた primary と生きた standby がそろっていれば、3 本目は拒否する
- standby が受けたイベントも primary から来たものとしてルーターへ渡す。2 本が重なった後は (`Origin`, `Sequence`) を 5 秒覚え、2 本目の写しを捨てる (`RecentEventKeys`)。1 本だけのセッションでは捨てない (MWB はパケットのカウンターを接続を閉じるときにしか保存しないので、異常終了の後は保存した値から数え直し、同じ Id が再び来る)。1 台のイベントは `DispatchGate` で 1 つずつ渡す
- primary が落ちると standby を primary にする (1009 PeerPromoted)。`PacketRouter.ReplacePeer` でインスタンスを 1 回で差し替えるので、その ID が未登録になる瞬間は無い。古い primary の `PeerDetached` は、昇格の前に始まった配送が終わってから出す。standby が落ちても primary はそのままで、`PeerDetached` は出ない (1003 StandbyLost)
- Lost のセッションは新しいセッションに置き換わる。Lost の primary に生きた standby があれば、standby を昇格し、新しいセッションが standby になる

**セッションの登録** (`PeerAttachment`):
- ブリッジが新しいセッションを拒否したとき (同じ ID の生きた primary と生きた standby がそろっている) は、どちらの向きでもセッションを閉じる。つながったままルーターに載らない状態は作らない。受信側のセッションはほかに持ち主がないのでその場で破棄する。発信側は reconnector に例外を返し、reconnector が破棄してバックオフのあとにつなぎ直す。どちらも 1007 PeerAttachFailed (Outcome = Disposed / Redial) を出す
- 行列への配置に失敗しても (行列ファイルが書けないなど) セッションは止めない。`MatrixStore` はファイルを書く前にメモリ上の配置を更新するので、そのセッションは配置どおりに動き、次にピアが接続したときに (配置が変わらなくても) ファイルも書き直される。ファイルが書けないことは例外にせず 4002 MatrixFailed (Operation = Write) に出す (#12)。それ以外の例外は 4003 MatrixPlacementFailed に出す (#7)

**座標投影**:
- otak-kvm Native メッシュは 4x4 グリッド上でマシン配置
- Legacy ピア XP には「XP から見える 2x2」に投影したビューだけ見せる
- XP のマウスカーソルが「右」に出たら、その先にあるのがブリッジ A か、A を経由した先の B か、どちらにするかは UI でユーザが設定

---

## 7. プロセス / IPC

### 7.1 プロセス構成

- **`OtakKvm.Service`**: Windows Service として SYSTEM 権限で常駐。入力フックと注入、ネットワーク通信を担当。UAC プロンプト表示中も動作する必要があるため SYSTEM 必須。
- インストール時の Service は session 0 のランチャーで、入力フック・注入・通信は、Service がコンソールセッションに起動するセッションエージェント (同じ exe、SYSTEM) が担う。エージェントのトークンからは使わない特権を削除する (§8.3、#35)
- 対象は物理コンソールのセッションだけ。セッションエージェントはコンソールセッションに追従し、リモート デスクトップ (RDP) のセッションの入力はキャプチャしない。セキュアデスクトップ (UAC / ロック画面) の入力にも追従しない (#38)
- **`OtakKvm.App`**: ユーザセッションで動く WinUI 3 設定 UI。Service の状態表示、ペアリング、Matrix 編集の UI。

### 7.2 IPC

- Named pipe: `\\.\pipe\otak-kvm.service`
- ACL: Service 起動時に `LocalSystem` と `Interactive Users` の RW を許可
- プロトコル: JSON-RPC 2.0 (単純、デバッグしやすい)
- メソッド例:
  - `service.getState() -> { peers: [...], matrix: {...}, version }`
  - `service.addPeer({ kind, address, securityCode? })`
  - `service.updateMatrix({...})`
  - `service.restart()`

状態変更は Service 側から pipe 越しに `event.peerStateChanged` として push。

### 7.3 接続状態 (#14)

- 設定済みの接続先 (Legacy の再接続先と、Native の再接続先 `(endpoint, "Native")`) と待ち受け (Native / Legacy / LegacyClipboard) の状態は `OtakKvm.Core.Diagnostics.ConnectionStatusRegistry` が一か所で持つ。書き込むのは `LegacyReconnector` / `NativeReconnector` (`ILinkStatusSink` 経由) と `KvmWorker` の待ち受け起動処理だけ。ペアリングを削除して止めた Native の再接続先は `Unregister` で消える (#29)。
- 接続先ごとに `Phase` (Resolving / Connecting / Handshaking / Up / Backoff)、最後の失敗 (`LinkErrorKind`: NameResolution / Unreachable / Timeout / Refused / Handshake / Dropped / Other と原文)、`Since` (今の状態が始まった時刻。失敗が続く間は最初の失敗のまま)、`LastSuccess`、`NextRetryAt`、`Attempts` を持つ。
- 外向き接続では、認証失敗やサブネット拒否と相手の切断を区別できない。どれも `Handshake` になる。
- `getState` は `links` / `listeners` / `agentStartedAt` / `agentProcessId` を返す。enum は文字列なので、古い App は知らない値を「接続できません」と表示する。状態が変わると Service は `linkChanged` (データなし) を push し、トレイはすぐ `getState` を読み直す。
- トレイは、Up でない接続先が 60 秒 (`TrayStatus.LinkGracePeriod`) 以上続くか、待ち受けが起動しなかったときに赤にし、ツールチップに「対象: 理由（継続時間）」を出す。60 秒未満は再接続中として黄色のまま。新しい問題は一度だけトースト (Error カテゴリ) で知らせる。
- 健康スナップショット 9001 は `LinksDown`、`Links[]`、`ProcessId`、`ProcessStartedAt` を記録する (docs/LOGGING.md)。

### 7.4 エージェントの監視とトレイの停止表示 (#15)

- ランチャー (`SessionAgentLauncher`) は、エージェントの終了とコンソールセッションの変更に加えて、10 秒ごとに pipe で `getAgentHealth` を呼ぶ。5 秒以内に答えない、別のプロセスが答えた、フックスレッドが 2 秒以内に空の処理を実行できなかった (`HooksResponsive: false`) のどれかが 3 回続くと、エージェントを止めて再起動する。1 回でも正しく答えれば数え直す。入力キャプチャが動いていない (`HooksResponsive: null`) のは失敗に数えない。
- ランチャーは自分の状態 (`LauncherPhase`: Starting / WaitingForSession / Running / RestartPending / Stopped、最後の終了理由 `AgentEndReason` と終了コード、次の再起動時刻、連続失敗回数) を、変わったときだけ `%ProgramData%\otak-kvm\logs\launcher-status.json` に書く (一時ファイルからの置き換え)。logs は Users が読めるので App が直接読む。中身は状態だけで、秘密は含まない。書けなくても監視は続ける。
- App は pipe につながらないとき、SCM のサービス状態 (`ServiceControlQuery`) とこのファイルから表示を決める (`ServiceOutageStatus`)。サービス停止・停止中は赤、起動中は黄色、コンソールのセッション待ちは灰色、エージェントの再起動待ちは黄色で残り秒数を出す。3 回以上続けて失敗しているか、予定より 30 秒以上遅れていれば赤。起動から 30 秒を過ぎても pipe がない Running は「応答しません」(赤)。ファイルがない・読めない・知らない状態は従来どおり「接続できません」(赤)。

---

## 8. セキュリティ

### 8.1 Native モード
- トランスポート: QUIC + TLS 1.3、自己署名証明書 (鍵は CNG に保存して再起動後も同じ、#29) + ペアリング時の証明書指紋ピンニング
- 鍵交換: QUIC (TLS 1.3) の ECDHE、セッション毎に新規
- 認証 (#28): 初回ペアリングでは、招待側が表示した **ペアリング PIN (6 桁数字)** を参加側が入力し、PIN をパスワードにした SPAKE2 (RFC 9382、RFC 3526 の 2048 ビット MODP 群) を 1 往復半で行う (要求: 参加側の share → チャレンジ: 招待側の share と確認値 → 確認: 参加側の確認値 → 応答)。PIN は送らない。確認値は両方の MachineId・表示名と、それぞれが見た TLS 証明書の指紋を含むトランスクリプトから作るので、TLS を終端する中継が間に入ると、メッセージをそのまま転送しても一致せず、どちらもピン留めしない。1 回の試行で攻撃者が試せる PIN は 1 つだけで、オフラインの総当たりもできない。招待は 1 つだけ開き (新しい PIN の発行で前の招待は無効)、ペアリング要求が届くたびに 5 回の試行枠を 1 つ使い、5 回目が失敗すると閉じる (有効期限 2 分)。試行枠の残りがない間は、未ペアリングの証明書を TLS で断る。結果は 1038 NativePairing に出す (PIN・鍵・指紋は出さない)。以降は pinned key を信頼
- セッションの認可 (#27): ペアリング済みピアのストアがあるとき、Hello はピン留めした証明書からだけ受け付け、その証明書をペアリングしたときの MachineId を名乗っていなければ拒否する (1036 IdentityMismatch)。招待中は未ペアリングの証明書も TLS を通るが、送れるのはペアリング要求だけで、Hello は拒否する (1036 NotPaired)。ペアリングを削除する・別の ID で再ペアリングする・読み込み直した peers.json から消えると、その証明書で始まったセッションは終わる (1021 PairingRemoved)。接続する側も、サーバーの Hello がピン留め時の ID と違えば `AuthenticationException` で接続しない。MachineId が変わった (別の NIC やホスト名) ピアは、再ペアリングが必要
- パケット暗号: AES-128-GCM (QUIC 標準) + アプリレイヤでは平文 (二重暗号不要)

### 8.2 Legacy モード (MWB 互換)
- MWB のセキュリティコード文字列を UI で入力させる
- PowerToys 0.102 までの方式は、それ以上の強化はできない (プロトコル上 AES-CBC + 独自鍵導出)。0.103 以降の方式は AES-256-GCM で改ざんを検出し、接続ごとに鍵が変わる (#76)
- 旧方式も残すので、方式を固定していない相手には、通信を妨害されると旧方式で発信する余地がある (旧方式でもセキュリティコードは要る)。避けるには、その接続先の方式を「PowerToys 0.103 以降」に固定する
- UI では「Legacy 接続は暗号強度が弱い」旨の警告を表示
- 待ち受け (15100 / 15101) は、鍵を証明する前の接続に使う手間を絞る (#33)。PowerToys 0.101 以降の方式 (0.103 以降も) は接続ごとに塩が変わり、PBKDF2-SHA512 10 万回を毎回走らせるため。準備中 (方式の判定とハンドシェイク) の接続は全体で 4、送信元ごとに 2 まで。30 秒以内に 3 回失敗した送信元は 30 秒断る。送信元は IPv4 アドレス、グローバル IPv6 の /64、リンクローカルはアドレス全体。拒否のログは送信元ごとに 60 秒に 1 行で、省いた数を添える。複数の送信元から全体の枠を埋められると正規の接続も断られる (ServerBusy) のは残る
- 自分の machine id か自分の nonce が載ったハンドシェイクは Reflected として断る。同じ鍵で両方向を暗号化するので、送ったバイトをそのまま返す相手でも復号できてしまうため

### 8.3 プロセスセキュリティ
- Service のバイナリは Authenticode 署名 (将来的に EV 証明書推奨)
- App → Service の IPC は pipe ACL で制御。接続後、クライアントの Windows セッションがサーバーと同じかを確かめ、別のセッション (RDP、ユーザー切り替え) のクライアントは何も受け取らずに切断する (#22)。セッションエージェントだけは、自分を起動したランチャー (session 0 の Service) のプロセス ID も受け付ける。生存確認に使うため。ランチャーが終わるとエージェントも止まるので、その ID を別のプロセスが使うことはない
- セッションエージェントは SYSTEM のまま (ACL と UIPI のため、ユーザー・グループ・整合性レベルは変えない) だが、ネットワークと IPC の入力を解析するので、ランチャーは自分のトークンを `CreateRestrictedToken` で複製し、SeChangeNotifyPrivilege・SeTcbPrivilege (受信ファイルの保存先を決める `WTSQueryUserToken`)・SeImpersonatePrivilege (そのファイルをユーザーとして書く) 以外の特権を削除してから起動する (#35、`AgentToken`)。削除した特権はエージェントの中から有効にできない。エージェントは起動時に自分の特権を 9008 に記録し、それ以外を持っていれば Warning にする。SeTcbPrivilege は残るので、ネットワーク解析を特権のないプロセスへ分ける案は未実施
- `%ProgramData%\otak-kvm` は SYSTEM と Administrators だけが使える (logs は Users も読める) (#26)。それより前に作られた項目は、所有者を見て扱いを決める。SYSTEM・Administrators・自分のアカウントならそのまま使う。ローカル Administrators グループの直接のメンバー (開発時のコンソール実行など) なら、Service が所有者になり、項目自身のアクセス規則を消してフォルダーの規則だけを継承させてから使う。それ以外の所有者の項目とリンクは `*.untrusted` に改名し、読み込まない
- ネットワーク listen 時は Windows Defender Firewall に自動登録 (インストーラで)。Service の exe だけを、ドメインとプライベートのネットワークに限って許可する。パブリックは含めない (#33)。ローカルサブネットには絞らない (IP マッピングと SameSubnetOnly=false がサブネット外の相手を認めるため)
- クリップボード履歴はディスクに落とさない (メモリのみ、受信後即 SetClipboardData)

---

## 9. 発見 (Discovery)

### 9.1 Native
- mDNS サービス名: `_otak-kvm._udp.local`
- TXT: `ver`, `id`, `name`, `pubkey`, `caps`
- ホスト名: `<sanitized-hostname>._otak-kvm._udp.local`

### 9.2 Legacy
- MWB のブロードキャストに相乗り: サブネットに UDP でマシン ID を散布 (MWB がやってるのと同じパケットを送る)
- あるいは UI で XP マシンの IP を手動登録

### 9.3 固定登録 (両モード)
- ユーザが IP / ホスト名 / セキュリティコード / ピアリング PIN を手動登録する経路は常にサポート (Wi-Fi がない環境や異サブネットでの使用)

---

## 10. 入力層 (Input HAL)

### 10.1 フック (キャプチャ側)
- `SetWindowsHookEx(WH_MOUSE_LL, ...)` と `WH_KEYBOARD_LL`
- メッセージループは Service の専用スレッド (STA)
- カーソルが画面端を越えたら「移動中」モードに入り、以降の入力を `InputEvent` に変換してピアに送信
- 送信する入力の宛先 (`Target`) は入力を持っているマシン (`CursorOwnership.ActiveMachine`)。全員宛て (`MachineId.None`) は ALL PC モードのときだけ。3 台以上でも、入力を持っていないピアには届かない (#25)
- キーとマウスボタンは `CapturedInputGate` を通す。押したキーの解放は、押したときの宛先に送る。入力の持ち主が変わったら、前の持ち主でまだ押されているキーとボタンを離す（自マシンなら解放を注入、ピアならそのピア宛てに解放を送る）。3040 HeldInputReleased (Reason=Switch) に件数を記録する (#9)
- フックの `ModifierState` は切り替えでリセットしない。物理キーはまだ押されており、Ctrl+Alt を押したまま F2 → F3 と続けるホットキーはこの状態を使う
- 入力デスクトップやセッションが変わったら（ロック画面、UAC、Ctrl+Alt+Del 画面、ロック解除、セッションの接続と切断）、`InputEngine.ResetInputState` が `ModifierState` を消し、押されたままと記録しているキーとボタンをすべて離す (#38)。その間フックには入力が届かず、ロック画面で離したキーの解放を見逃す。そのままだと、残った Ctrl+Alt と次の F1 がホットキーになる。デスクトップの切り替えは `DesktopSwitchWatcher`（`SetWinEventHook(EVENT_SYSTEM_DESKTOPSWITCH)`、フックと同じスレッド）、セッションの変化は `SystemEvents.SessionSwitch` で検知する。3041 InputStateReset に理由を記録し、離した分は 3040 に同じ理由で記録する
- フックの健全性 (#36): コールバックは例外を外へ出さない（`HookHealth` に記録してイベントは Windows に渡す）。100 ms 以上かかったコールバックも数える。コールバックの中ではログを書かない（ファイルシンクが同期書き込みのため）。`HookWatchdog` が 1 秒ごとに別スレッドから 3050 / 3051 を出し、`GetLastInputInfo` の最終入力がフックの最後のコールバックより 3 秒以上新しく、入力デスクトップがフックのスレッドのデスクトップと同じなら、フックを消えたとみなしてフックのスレッドで張り直す（3052、10 秒から 5 分まで倍々で間隔を空ける、再びフックに入力が届いたら 3053）。`LowLevelHooksTimeout` を超えるコールバックが続くと Windows は通知なしにフックを外すため。起動時のフック設置は 5 秒で打ち切り、失敗したら 3054 を出して例外で起動を止める（ランチャーがエージェントを起動し直す）
- マウスフックを置く期間 (#81): Windows はマウスイベントごとにフックのスレッドを起こす（1 回あたり約 90 µs、大半はカーネル側）。そこで `WH_MOUSE_LL` は、接続中のピアがいるか (`PacketRouter.HasPeers`)、入力の持ち主が自マシン以外のときだけ設置する。`InputEngine` が `HookWatchdog` の 1 秒ごとの確認と入力の切り替えのたびに今の状態を見て決めるので、通知の取りこぼしがない。キーボードフックは常に残す（ホットキーのため）。ピアが接続したときにボタンが押されていれば、離されるまで設置を待つ。外している間の押下は記録がなく、ドラッグ中の切り替え拒否 (#37) が効かないため。外している間は `GetLastInputInfo` がマウスで進むので 3052 の判定はせず、入力の差が続く間は 5 分に 1 回だけ黙って張り直し、消えたキーボードフックを戻す。変化は 3058 に記録する
- 優先度 (#64): フックのスレッド (`HookMessageThread`) は `ThreadPriority.Highest`、KVM のプロセス (エージェントと開発用のコンソール) は起動時に優先度クラスを AboveNormal に上げる (`KvmProcessPriority`、9010)。既定の Normal のままだと、全 CPU を使い切る Normal のプログラムと時間を取り合い、マウスのコールバックが 4 秒待たされて Windows にフックを飛ばされ、切り替え先に何も送れずピアに切られた。MWB は入力スレッドを Highest、プロセスを RealTime にするが、エージェントのトークンは SeIncreaseBasePriorityPrivilege を持たない (#35) ので RealTime は High になる。High のプロセスが暴走するとデスクトップごと止まるため、Normal より上になる最小の AboveNormal にとどめる。手で上げたクラスは下げない
- `GetAsyncKeyState` で修飾キーを確かめる方式は採らない。ピアが入力を持っている間は修飾キーを OS に渡さないので、OS の状態は「離されている」になり、Ctrl+Alt を押したままの連続ホットキーが壊れる
- MWB の `InputHook.cs` が完成度高いので初版はほぼそのまま移植 (MIT, 帰属表記必須)

### 10.2 注入 (受信側)
- `SendInput` を使う
- リモートからの `KeyEvent` を受けたら `INPUT.ki.wVk` に詰めて `SendInput`
- Secure Desktop (UAC / Ctrl-Alt-Del 画面) やロック中は SendInput が拒否される。`InputInjector.Inject` は例外を投げずに `false` を返し、`InjectionFailureReporter` が失敗の連続ごとにログを1行だけ出す（2010 で開始、次の成功で 2011 が失った件数を記録）。セキュアデスクトップへの追従は未実装
- 相手から届いた Ctrl+Alt+Del は、キー入力として注入しても Windows は SAS として扱わない。`RemoteInputDelivery` が相手の Ctrl / Alt の状態を記録し、両方が押された状態の Delete を `SoftwareSas`（`sas.dll` の `SendSAS(FALSE)`）に回す。注入済みの Ctrl / Alt は SendSAS の前に離す（セキュアデスクトップでは離す入力が届かず、戻ったときに押されたままになるため）
- 受信側の状態（修飾キー、押されているキーとボタン）は送ってきたセッションごとに持つ。あるピアの Ctrl と別のピアの Alt+Delete を組み合わせて SAS にはしない。セッションが切れたら (`BridgeService.PeerDetached`)、そのセッションが押したままのキーとボタンを離し、3040 (Reason=PeerLost) に件数を記録する。再接続で置き換えられた古いセッションを離しても、新しいセッションのキーには触れない (#9)
- `SendSAS` は `SoftwareSASGeneration` ポリシーが 1（サービス）か 3 のときだけ有効。インストーラーはこのポリシーを変更しない。未設定ならキーをそのまま注入し、2012 を Warning で記録する。SYSTEM のセッションエージェント（サービスそのものではない）から呼んだときに Winlogon が受け付けるかは実機で未確認

### 10.3 カーソル位置管理
- 「今はどのマシンにフォーカスがある」という状態を Service が保持
- 自マシンにフォーカスがある間は通常動作
- 他マシンにフォーカスが移ったら、自マシンのカーソルをプライマリモニターの中央に置いて隠し、マウスフックの出力を全部ピア送信に回す (MWB と同じ方式)。移動量はその点からの差分で測る。仮想デスクトップの中央は、モニターのない場所になることがあるので使わない (#37)
- 画面端は仮想デスクトップ（全モニターの外接矩形）の端のうち、モニターが接している部分だけ (#37)。L 字や段差の配置では外接矩形の一部にモニターがなく、カーソルはそこへ行かない。角の判定 (`BlockAtCorners`) には、その端に接しているモニターの角を使う。小さい方のモニターの外側の辺のように外接矩形の端にない辺は、端として扱わない（未対応）
- カーソルを隠すのは `CursorCloak` (#21)。`ShowCursor` の表示カウンタは呼び出したスレッドのもので、カーソルがそのスレッドのウィンドウの上にあるときだけ効く。切替はフック、ブリッジ、IPC のスレッドで起き、どれもウィンドウを持たないので、以前の `ShowCursor` では見た目のカーソルが消えず、別のスレッドからの表示要求とも対にならなかった。`CursorCloak` は専用のスレッドに 64 px 四方の最前面ウィンドウを 1 つ持つ（レイヤード、不透明度 1/255、アクティブにならない、クラスのカーソルなし。不透明度 0 だとマウスが下のウィンドウへ抜ける）。隠すときは置いたカーソルを中心にそのウィンドウを表示し、`WM_SETCURSOR` にカーソルなしで答える。表示するときはウィンドウを隠す。要求はどのスレッドから出してもよく、ウィンドウのスレッドが出された順に適用する。エージェントが落ちるとウィンドウも消えるので、カーソルが隠れたまま残らない。`SetSystemCursor` で全カーソルを空にする方式は、SYSTEM で動くエージェントが利用者のカーソル設定を書き換え、落ちたときに戻らないので採らない。後から開いた最前面ウィンドウがカーソルの上に来たときと、カーソルがウィンドウの外へ出たとき（タッチやペン）は見える。ウィンドウを作れなかったときは 3056 CursorHideUnavailable、要求の失敗は 3057 CursorHideFailed に記録する
- 相手から戻るときは、相手の端と同じ相対位置にある自マシンの反対側の端へ、その点に最も近いモニターの内側 10 px に置く (#37)
- ドラッグ中（入力を持つマシンでマウスボタンが押されたまま）の端への押し込みでは切り替えない (#37)。切り替えるとそのマシンでボタンを離すことになり、ドラッグしていたものが端で落ちる。3002 SwitchRefused（Reason=MouseButtonHeld、Debug）に記録する。ボタンの解放をフックが見逃したときは、一度クリックすれば解ける。MWB 本体の挙動は未確認
- 画面の端での切り替え (Easy Mouse、#48) は MWB と同じ 4 モード: Enable (常に)、Ctrl / Shift (そのキーを押している間だけ)、Disable (端では切り替えず、ホットキーだけ)。モードの持ち主は Service の `EasyMouseSetting` 1 つで、`EasyMouseState` は端に当たるたびにそこから読む (コピーを持たない)。起動時のモードは「環境変数 `OTAKKVM__EASYMOUSEMODE` かコマンドラインで固定 > `%ProgramData%\otak-kvm\easy-mouse.json` (`{"Mode":"Ctrl"}` の形) > appsettings とプロファイル (既定 Enable)」の順で決め、3060 に出所を記録する。固定のときは App もホットキーも変えられず (3062 Locked)、ファイルも書かない。App の一般ページの選択 (`setEasyMouseMode`) はすぐ効き、ファイルに書いてから応答する。今と同じモードを選んでも書くので、その後に appsettings を変えても選んだモードが残る。Ctrl+Alt+E は MWB (PowerToys `InputHook.cs`) と同じく Enable と Disable を入れ替えるだけで、Ctrl・Shift のときは何もしない (3062)。入れ替えた結果も保存する。ホットキーはフックのスレッドで処理するので、ファイルの書き込みはスレッドプールで行う。書き込みは 1 つずつで、書くのは常にその時点のモードなので、後から走った書き込みが新しい変更を古い値で上書きしない。読めない・不正なファイルは設定値で始め (3063 Read)、書けなかったときもモードはエージェントが止まるまで効く (3063 Write)。プロファイルには入れない: プロファイルの切り替えは再起動が要るが、このモードは選んだ時点で効かせたい
- 座標系: エージェントの exe は `app.manifest` で PerMonitorV2 を宣言する (#37)。低レベルフックの座標は常に物理ピクセルで、DPI 非対応のプロセスでは `GetSystemMetrics`、`SetCursorPos`、モニターの矩形がスケーリングされ、150% などで端とカーソルの位置がずれる。起動時に 3055 ScreenGeometry が実際の DPI 認識とモニター構成を記録する（PerMonitorV2 以外は Warning）

---

## 11. クリップボード

### 11.1 Native モード
- `InputEvent` として `ClipboardTextEvent` / `ClipboardImageEvent` / `ClipboardFilesEvent` を流す
- サイズによらず、長さプレフィックス付き JSON 封筒としてピアの 1 本の QUIC ストリームにインラインで乗る (`NativeEventCodec`, 上限 16 MiB)。別ストリームは開かない
- 大きな画像の転送中は同じストリームの後続イベント (マウス/キー含む) が詰まる (#43)

### 11.2 Legacy モード (MWB 互換)
- テキストは常に **15101 の制御コネクション** に `ClipboardText` + `ClipboardDataEnd` としてインラインで乗る。圧縮後 1 MiB (`LegacyClipboardFraming.MaxInlineBytes`) を超えるテキストは送らない (15100 へは回さない)
- 画像も 1 MiB 以下なら同じ制御コネクションに `ClipboardImage` として乗る。超えた画像だけ、相手の **15100 (制御ポートの 1 つ下)** に別 TCP コネクションを都度 open して push で送る (`LegacyImageChannel`, ハンドシェイク種別 79 `ClipboardPush`、announcement なし)
- 受信側は、相手が `Clipboard` (69) で知らせてきた画像だけ pull で取りに行く (ハンドシェイク種別 69、`LegacyClipboardPulls`)。テキスト・ファイルの pull、こちらからの announcement 送信、`ClipboardAsk` (78) への応答はまだ実装していない

---

## 12. 配布と更新

- 配布は per-machine の MSI 1 種類 (`build/installer/`、WiX v5)。`vX.Y.Z` タグで `release.yml` が MSI を作り、GitHub Release に添付する (docs/RELEASES.md)
- .NET 10 Desktop Runtime (x64) がなければ、ファイルのコピーと旧版の削除より前に、入手先を書いたメッセージで止まる (`/qn` では 1603 とログの行、#79)。確かめずに進むと、サービスの起動で「権限を確認してください」と出るだけで原因が分からない。判定は WiX の `DotNetCompatibilityCheck` (Microsoft の NetCoreCheck) で、実際の .NET ホストに聞く。レジストリの `InstalledVersions` には消えた版も残るので使わない。インストール済みのとき (アンインストール、修復) は確認も条件も働かない
- 更新は新しい版の MSI を上書きインストールする (MajorUpgrade)。Service と App は同じ MSI に入るので、版がずれない
- 更新はアプリの更新ボタンからできる (`OtakKvm.App/Updates/`、#86)。トレイが起動時と約 1 時間ごと (0〜5 分のずれを足す) に GitHub の `releases/latest` を調べ、新しい版ごとに 1 回通知し、トレイのメニューと「バージョン情報」にボタンを出す。失敗したら 5 分から倍々で 1 時間まで延ばし、GitHub が待ち時間を返したら手動の確認も含めて従う (最大 6 時間)。自動の確認はオフにできる (`%LOCALAPPDATA%\otak-kvm\updates\settings.json`)。開発ビルドは版が 1.0.0 なので更新は出ない
- ボタンを押すまで、ダウンロードもインストールもしない。受け付けるのは `vX.Y.Z` の正式版の `otak-kvm-X.Y.Z.msi` だけで、URL がそのタグのものであること、サイズと SHA-256 が GitHub の示す値と同じことを確かめる。確かめたハンドルは書き込みと削除を許さずに `msiexec` の終了まで開いておくので、確かめた後にすり替えられない。`msiexec /i … /qb /norestart` を管理者として起動し (UAC が 1 回出る)、Run キーがない PC では `AUTOSTART=0` を渡す。インストールの間、トレイは自分を入れ替えずに待つ
- 確認なしの自動インストールはしない。MSI に署名がなく、SHA-256 も同じ GitHub から来るので、GitHub のアカウントが乗っ取られると、SYSTEM の Service が偽の更新を全部の PC に無人で入れることになる。App だけの更新もしない: 以前の Velopack の Updater は、MSI でインストールした環境では動かず、動いても Service と版がずれるため削除した (#39)
- トレイ (App) は HKLM の Run キー (`"…\App\otak-kvm.exe" --autostart`) で、全利用者のサインイン時にトレイアイコンだけで起動する (`AppLaunch`)。スタートメニューからの起動は従来どおり設定画面を開き、2 つ目の自動起動は何もせずに終わる。`msiexec /i otak-kvm-X.Y.Z.msi AUTOSTART=0` で Run キーを作らない。MSI はこの値を覚えないので、更新のたびに渡す (#39)
- 更新にトレイの再起動もサインインし直しも要らない。トレイが新しい版に自分で入れ替わる (`InstalledVersionWatch`、#50): MSI はインストール中に Service を止めて起動し直す (`ServiceControl Stop="both"`) ので、トレイは Service に新しくつながるたびに 1 回確かめる。Windows Installer の実行中 (`Global\_MSIExecute` がある間) は待ち、終わったら自分のファイル (`otak-kvm.dll`) のメタデータにある InformationalVersion (コミット付き) を、起動時に読んだ値と比べる。値はファイルそのものから読む。`FileVersionInfo` は OS のローダーを通るため、このプロセスが読み込み済みの古いモジュールの値を返し、インストーラーが置いた新しい版が見えない (最初の実機確認で入れ替わらなかった原因)。違えば新しい `otak-kvm.exe` を `--replaces-running` (設定画面を開いていなければ `--autostart` も) で起動して終わる。新しい方は古い方が単一インスタンスの mutex を放すまで最大 15 秒待つ。同じ読み方の値どうしを比べるので起動したばかりの版は入れ替わらず、1 つのプロセスが入れ替えを試みるのは 1 回だけ。exe 以外 (`dotnet otak-kvm.dll` など) から動いているときは起動しない
- Restart Manager には頼らない。v0.1.8 → v0.1.9 を管理者の `msiexec /qb` で入れたとき、Restart Manager はトレイについてイベント 10010 (Application SID does not match Conductor SID) と 10005 (再起動が必要) を記録し、トレイを閉じも起動し直しもしなかった。古い版がファイルの置き換わった後も動き続け、手で起動し直すまで新しい画面が出なかった。起動時の `RegisterApplicationRestart("--autostart", RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT)` (#39) は、Restart Manager がトレイを閉じられる場合のために残す。自分で入れ替わる仕組みは v0.1.10 からなので、v0.1.9 以前のトレイは更新の後に一度だけ手で起動し直す。トレイアイコンはメモリ上で描いて渡し、一時ファイルは作らない (`TrayIconRenderer`、#89)
- Service は失敗すると 5 秒後に再起動する (util:ServiceConfig)。起動役 (`SessionAgentLauncher`) が例外で終わると .NET のホストは止まるが、終了コードは 0 で、SCM は正常な停止とみなして再起動しない。そこで起動役のタスクが停止の前に終わっていたら終了コードを ERROR_EXCEPTION_IN_SERVICE (1064) にし (`LauncherFaultExitCode`)、MSI は `sc.exe failureflag otak-kvm 1` でエラー終了も失敗として数えさせる。WiX の `ServiceConfig FailureActionsWhen` (MsiServiceConfig) は動かないと文書化されている (WIX1149) ので使わない (#39)
- .NET ランタイムの更新で止まらないようにする (#67)。Service と App はフレームワーク依存で発行するので、.NET のセキュリティ修正は Microsoft Update で届く。その代わり、新しいパッチを入れるときに古いパッチが消され、古い方で起動していたプロセスは読み込み済みのアセンブリしか使えなくなる (2026-10-27 に 10.0.13 が消え、翌日トレイの画面を初めて開いたときに `UIAutomationProvider` が読めずに App が終わった)。プロセスは起動時にホストが読んだフレームワークの deps.json (`APP_CONTEXT_DEPS_FILES` の `shared\<名前>\<版>\<名前>.deps.json`) を覚え、それが消えたらアンインストールされたとみなす (`SharedFrameworkWatch`)。deps.json は起動後に誰も開いたままにしないので、dll が使用中でも消える。Windows Installer の実行中 (`WindowsInstallerActivity`、`Global\_MSIExecute`) はロールバックがありうるので待つ。終わった後、同じメジャー版のリリース版 (既定のロールフォワード Minor が使うもの) が入っていれば起動し直す: トレイは 5 秒ごとの確認で #50 と同じ入れ替え (`RuntimeRemovalRelaunch`)、Service は 10 秒ごとの確認で終了コード 1157 (ERROR_DLL_NOT_FOUND) で止まり、SCM が 5 秒後に起動し直す (`SharedFrameworkMonitor`、9011)。入れ替えで終わる古いトレイは、アイコン・ウィンドウ・単一インスタンスのミューテックスを片付けた後、ランタイムの終了処理を通らずに `TerminateProcess` で終わる (終了処理では WPF の C++/CLI アセンブリのモジュール終了処理が消えた `vcruntime140_cor3.dll` を読もうとして 0xe0434352 で落ち、新しいトレイが起動した後にクラッシュレポートが残るため)。セッションエージェントは Service と一緒に止まり、新しい Service が起動し直す。同じメジャー版が残っていなければ、新しいプロセスは起動できないので動き続ける。トレイは、画面のスレッドに来た想定外の例外のときもランタイムを確かめ、消えていればメッセージボックスを出さない (出すと UI オートメーションが読めずにウィンドウプロシージャの中で同じ失敗が起き、0xc000041d で終わる)。self-contained で発行しない理由: SYSTEM で動きネットワークを待ち受ける Service に、.NET の修正が otak-kvm のリリースでしか届かなくなるため
- アンインストールは `%ProgramData%\otak-kvm` (設定、ペアの鍵、ログ) を消す。データフォルダーは SYSTEM と Administrators だけに限定している (#26) ので、コミット時に SYSTEM で `cmd /c rd /s /q` を実行する。メジャーアップグレードで旧版を消すときと、`msiexec /x … KEEPDATA=1` のときは消さない。パスの末尾に `\` を付けない: 付けると、フォルダー自体がジャンクションのとき `rd` がリンク先の中身を消す (フォルダーの内側のジャンクションはたどらない)。ロールバックをポリシーで無効にした環境ではコミット時のカスタムアクションが動かず、データは残る (#39)
- 依存関係は固定する (#40)。SDK は `global.json` で GA 版 10.0.303 (`rollForward: latestPatch`)、パッケージは `Directory.Packages.props` で GA 版 10.0.12。全プロジェクトが `packages.lock.json` をコミットし (MSI の `-r win-x64` 発行は参照先のプロジェクトにも RID が伝わるので、`RuntimeIdentifiers=win-x64` の復元グラフも持つ)、CI は `dotnet restore --locked-mode`、`build-msi.ps1` は `RestoreLockedMode=true` で発行する。locked mode は lock ファイルが古いと失敗するが、無いときは作って成功するので、CI は復元のあと `git status` で lock ファイルの追加・変更がないことを確かめる。CI は続けて `build/audit-packages.ps1` を実行し、直接・推移的な依存に既知の脆弱性があれば失敗する (`dotnet list package --vulnerable` は検出しても終了コード 0 なので JSON を読む。復元はしない)。テストは `--blame-hang-timeout 5m` で、ハングしたら 5 分でダンプを残して失敗する。Actions はコミット SHA で固定する。Dependabot (`.github/dependabot.yml`) が NuGet、Actions、SDK の更新を月 1 回、エコシステムごとに 1 つの PR にまとめて提案し (#69)、公開から 3 日たつまで提案しない (`cooldown`)。セキュリティ更新の PR はこの待ちがないので、3 日未満の版はマージ前に人が判断する。WiX 5.0.2 は `release.yml` で固定していて、Dependabot の対象外 (v5 の拡張と組み合わせるため上げない)
- CI は GitHub Free の Actions の無料枠に収める (#69)。枠はアカウントの非公開リポジトリ全体で月 2,000 分で、使い切ると翌月まで job が始まらない。追加の支払いはしない。`ci.yml` は PR と手動の実行 (`gh workflow run`) でだけ動き、master への push では動かない。PR の run は PR を master にマージした結果を試験するので、squash マージ後の master は試験済みになる (ほかの PR が先にマージされたら、マージの前に `gh pr update-branch` で試験し直す)。ドラフトの PR では job を飛ばし、ローカルの確認が済んで `gh pr ready` にしたときに 1 回動く。テストが読まないファイル (`.claude/**`、ルートの `*.md`、`docs/` の DESIGN・PROTOCOL-LEGACY・RELEASES・VERIFICATION、`specs/**`、`LICENSE`、`.github/dependabot.yml`) だけを変える PR では動かない (`paths-ignore` は PR 全体の変更で判定する)。同じ PR の新しい push は実行中の run を取り消し、job は 15 分で打ち切る。`release.yml` の PR ビルドも同じ扱いで、タグの run は取り消さない。枠を使い切った月は `ci.yml` の手順をローカルで実行し、リリースもローカルでビルドした MSI で出す (v0.1.12 はこの方法で出した)
- 署名は任意。`build-msi.ps1 -CertificateThumbprint <拇印> -TimestampUrl <URL>` で、ペイロードの otak-kvm の exe / dll と MSI を signtool で署名する (SHA-256、RFC 3161 タイムスタンプ)。証明書は CurrentUser\My、なければ LocalMachine\My から探す。2 つは対で指定し、どちらもなければ未署名のまま作る (#39)

MSIX は採用しない (Service 動作の制約が強いため)。

---

## 13. ロギング

- `Microsoft.Extensions.Logging` + Serilog
- Service: `%ProgramData%\otak-kvm\logs\service-{date}.log` (ローリング、14 日保持。診断用 `diag-*.jsonl` は docs/LOGGING.md)
- App: `%LocalAppData%\otak-kvm\logs\app-{date}.log`
- 高頻度のマウス移動は既定で DEBUG 以上、本番は INFO 以上
- ETW プロバイダ (`otak-kvm`) も提供し、Windows Performance Recorder で解析可能にする

---

## 14. ディレクトリ構成

```
otak-kvm/
├─ README.md
├─ LICENSE
├─ docs/
│  ├─ DESIGN.md                 ← 本書
│  ├─ PROTOCOL-NATIVE.md         (9.1/6.1 の詳細)
│  ├─ PROTOCOL-LEGACY.md         (MWB プロトコルの実測ドキュメント)
│  └─ SECURITY.md
├─ src/
│  ├─ OtakKvm.Core/
│  ├─ OtakKvm.Transport.Native/
│  ├─ OtakKvm.Transport.Legacy/
│  ├─ OtakKvm.Bridge/
│  ├─ OtakKvm.Input/
│  ├─ OtakKvm.Service/
│  ├─ OtakKvm.Ipc/
│  └─ OtakKvm.App/
├─ tests/
│  ├─ OtakKvm.Core.Tests/
│  ├─ OtakKvm.Transport.Native.Tests/
│  ├─ OtakKvm.Transport.Legacy.Tests/
│  └─ OtakKvm.Bridge.Tests/
├─ build/
│  ├─ installer/                 (WiX v5 の MSI)
│  └─ ci/                        (GitHub Actions)
├─ samples/
│  └─ LegacyInterop/             (MWB 実機との相互運用試験用の小ツール)
└─ otak-kvm.sln
```

---

## 15. マイルストーン

### M1: Protocol Reverse Engineering (2w)
- [ ] `Encryption.cs` / `Receiver.cs` / `SocketStuff.cs` / `DATA.cs` の精読
- [ ] `docs/PROTOCOL-LEGACY.md` に wire フォーマットを完全記述
- [ ] XP SP3 VM を用意し MWB 1.x を導入、MWB 2.2.1 と通信する際の Wireshark キャプチャを取得
- **成功基準**: MWB プロトコルの全パケット型が文書化されている

### M2: Core + Legacy Transport (3w)
- [x] `OtakKvm.Core` (`InputEvent`, `IPeer`, `MachineMatrix`, `PacketRouter`) ← M0 で済
- [ ] `OtakKvm.Transport.Legacy` (TCP 15101 の listen + connect、`LegacyDATA` の SerDes、AES-256-CBC 暗号)
- [ ] CLI の簡易ハーネスから MWB 2.2.1 に接続してマウス移動パケットを送信できる
- **成功基準**: Win11 otak-kvm CLI ↔ MWB 2.2.1 でマウス共有が動く

### M3: Legacy ↔ XP (1w)
- [ ] XP SP3 VM の MWB 1.x にも同じ CLI で接続できることを確認
- [ ] `PackageType.ClipboardAsk` と 15100 ポートのサブコネクションを実装
- **成功基準**: otak-kvm CLI ↔ XP MWB でマウス + クリップボード (テキスト) が動く

### M4: Service + Input HAL (3w)
- [ ] `OtakKvm.Service` を Windows Service として動かす
- [ ] `OtakKvm.Input` で WH_MOUSE_LL / WH_KEYBOARD_LL / SendInput 実装 (MWB からの移植)
- [ ] SYSTEM で動作確認、UAC プロンプト越しでも入力が通る
- **成功基準**: Service 版で Win11 ↔ Win11 (Legacy 経由) のフル機能が動く

### M5: Native Transport (3w)
- [ ] `OtakKvm.Transport.Native` (QUIC + mDNS + X25519 ハンドシェイク)
- [ ] ペアリング PIN フロー
- [ ] `SystemEvents.PowerModeChanged` 連携の再接続ロジック
- **成功基準**: otak-kvm ↔ otak-kvm でマウス/キー/クリップボードが動き、スリープ復帰で 5 秒以内に再接続する

### M6: Bridge (2w)
- [ ] `OtakKvm.Bridge` で Native ⇄ Legacy 変換
- [ ] ループ防止、座標投影
- **成功基準**: Win11-A (Native) + Win11-B (Native) + XP (Legacy) の 3 ノードが A を経由して 1 つのマウスで使える

### M7: UI (3w)
- [ ] `OtakKvm.App` WinUI 3
- [ ] Matrix 編集、ピア管理、PIN ペアリング、ログビューア
- **成功基準**: 非エンジニアでもセットアップ可能

### M8: 配布 + リリース (1w)
- [ ] MSI インストーラ (Velopack は使わず MSI に一本化、#39)
- [ ] GitHub Actions で CI/CD
- [ ] 0.1.0 リリース

累計: 約 18 週 (4.5 ヶ月)

---

## 16. 未解決の問題 / ToBe-decided

1. **Protobuf vs MessagePack**: Native プロトコルのシリアライゼーション。Protobuf は schema tooling が強いが依存が重い。MessagePack-CSharp は軽量だが schema evolution がゆるい。現状は Protobuf 寄りだがベンチ次第。
2. **MachineId 衝突**: MWB は 32bit。otak-kvm Native は 64bit にするか? → 互換性のため 32bit で揃える方針でいくが、Native-only 運用では 128bit UUID も持てるようにする余地は残す。
3. **ARM64 ビルド**: WinUI 3 は ARM64 対応するが、NativeAOT + WinUI 3 の組み合わせはまだ癖がある。M7 で検証。
4. **Legacy クリップボードのファイル送信**: MWB は 15100 の都度コネクションで 100MB 超のファイルも転送可能。受信 (相手からの push) は実装済みで、`Downloads\otak-kvm` に保存する (`ReceivedTransferHandler`)。こちらからの送信 (`FileUploadHandler`、100 MB まで) は、otak-kvm にも MWB にもハンドシェイク種別 79 (`ClipboardPush`) で送り、相手が読み終えて接続を閉じたのを確かめてから成功とする (#78、`docs/PROTOCOL-LEGACY.md` §12)。MWB からのドラッグ&ドロップは、announcement に応えて取りに行く経路がまだないので受け取れない。
5. **MWB との UX 互換**: MWB のホットキー (`Ctrl×4`) 等を既定でサポートするかどうか。Legacy ユーザの移行体験のためには推奨。

---

## 17. 参考資料

- MWB ソース (PowerToys): https://github.com/microsoft/PowerToys/tree/main/src/modules/MouseWithoutBorders
- QUIC in .NET 10: https://learn.microsoft.com/dotnet/fundamentals/networking/quic/quic-overview
- WinUI 3: https://learn.microsoft.com/windows/apps/winui/winui3/
- Makaretu.Dns (mDNS): https://github.com/richardschneider/net-mdns
