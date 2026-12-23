# Mouse Without Borders (Legacy) Protocol

> Status: v0.1 (2026-04-18) — derived from Microsoft Mouse Without Borders
> source (`%USERPROFILE%\tmp\mwb-src\src\modules\MouseWithoutBorders\App\`,
> MIT, © Microsoft Corporation). This document is the **canonical reference**
> for implementing `OtakKvm.Transport.Legacy`. Cite it, don't re-derive.

---

## 1. Scope and intent

otak-kvm speaks the Mouse Without Borders (MWB) TCP protocol byte-for-byte so
that otak-kvm hosts can appear in an MWB machine pool as native peers. The
wire format has been stable since 2008 (`DATA.cs` and `Encryption.cs` both
carry the comment `2008 created by Truong Do`), which is why this spec is
viable as a long-term compatibility target. PowerToys 0.103 kept the packets
but replaced the encryption and the handshake (§7.5, §10.5, §12); §16.1 lists
which version speaks what.

This document covers:

- On-the-wire packet layout (small 32-byte and big 64-byte frames)
- Encryption (AES-256-CBC, AES-256-GCM from PowerToys 0.103) and
  magic-number derivation
- Handshake, keep-alive, reconnection
- Two-socket topology (control + clipboard)
- Minimum viable packet set for a first interop test

Source line numbers refer to the shallow clone at
`%USERPROFILE%\tmp\mwb-src\src\modules\MouseWithoutBorders\App\`.

---

## 2. Endianness and layout conventions

- **All integers are little-endian** (native Windows x86/x64 convention; MWB
  uses `LayoutKind.Explicit` + `Marshal.StructureToPtr` without byte swapping).
- **No padding inside packets** other than what `[StructLayout]` produces.
- **Strings** (machine names) are ASCII, space-padded to a fixed slot, and
  encoded as four 8-byte `long`s at offsets 32/40/48/56 of the big packet.

> MWB targets 32-bit processes under WOW64 on 64-bit hosts (`DATA.cs`
> contains the comment `In X64, we are WOW`). Because the layout uses
> `LayoutKind.Explicit` with explicit `FieldOffset`, layout does not depend
> on bitness — identical on x86, x64, and ARM64.

---

## 3. Packet sizes

MWB `Core/Package.cs:17-18`:

```csharp
internal const byte PACKAGE_SIZE    = 32;   // small packet on the wire
internal const byte PACKAGE_SIZE_EX = 64;   // big packet on the wire (includes 32B MachineName)
```

- **Small packet**: 32 bytes. Used for input (mouse / keyboard / wheel), small
  notifications, and matrix updates.
- **Big packet**: 64 bytes. Everything that needs to carry a MachineName
  string (32 bytes of ASCII, space-padded) — handshake, hello, heartbeat,
  clipboard signaling.

There are **no length-prefix bytes**. The receiver always reads exactly 32
bytes, inspects the `PackageType`, and reads 32 more bytes if that type is
defined as "big" (see §6).

---

## 4. Header

The first four bytes of every packet (small or big) form the wire header.
All other bytes are plaintext from the `DATA` struct (§5) and get checksummed.

| Offset | Size | Name        | Derivation |
|--------|------|-------------|------------|
| 0      | 1    | `Type`      | `PackageType` enum value (first byte of the enum, which is stored as `int` but only the low byte is meaningful on the wire). |
| 1      | 1    | `Checksum`  | `byte` sum of `bytes[2..PACKAGE_SIZE]` (i.e. 30 bytes covering magic[2], magic[3], and the first 28 bytes of payload). |
| 2      | 1    | `Magic_LO`  | `(MagicNumber >> 16) & 0xFF` |
| 3      | 1    | `Magic_HI`  | `(MagicNumber >> 24) & 0xFF` |

After validation, MWB zeroes `bytes[1..=3]` before interpreting the rest of
the packet as a `DATA` struct (`SocketStuff.cs:555`):

```csharp
buf[3] = buf[2] = buf[1] = 0;  // Clear header before struct deserialization
```

**Important**: The `Type` byte at offset 0 is NOT cleared, because the `DATA`
struct's first field (`Type`) occupies offsets 0-3. The struct definition
therefore sees the `PackageType` value in bytes 0-3, but bytes 1-3 were
header bytes overwritten to zero. The low byte of `PackageType` survives.

### Big packet bytes 32-63

Only bytes 2-31 participate in the checksum. Bytes 32-63 (the extended
portion of a big packet) carry the MachineName payload; they are **not**
validated by checksum, only by AES integrity (implicit via CBC decryption
success and magic-number check on the first block).

---

## 5. `DATA` struct

Source: `Core/DATA.cs:23-133`. Reproduced here with concrete byte offsets
(all unions share the same starting offset).

```csharp
[StructLayout(LayoutKind.Explicit, Size = 64)]   // 64 bytes for big packets; small packets use the first 32
internal struct DATA
{
    [FieldOffset(0)]  public PackageType Type;   // 4 bytes — but only byte[0] matters on the wire (see §4)
    [FieldOffset(4)]  public int Id;             // 4 bytes — packet sequence / monotonic counter
    [FieldOffset(8)]  public uint Src;           // 4 bytes — source machine id
    [FieldOffset(12)] public uint Des;           // 4 bytes — destination machine id (0 = NONE, 255 = ALL)

    // ---------- offsets 16-23: union of 8-byte DateTime or start of payload ----------
    [FieldOffset(16)] public long DateTime;           // Mouse/Keyboard/Hello timestamp
    [FieldOffset(16)] public MOUSEDATA Md;            // X, Y, WheelDelta, dwFlags (4×int = 16 bytes, spans 16-31)
    [FieldOffset(16)] public uint Machine1;           // Handshake — random nonce slot 1
    [FieldOffset(20)] public uint Machine2;           //   slot 2
    [FieldOffset(24)] public uint Machine3;           //   slot 3
    [FieldOffset(28)] public uint Machine4;           //   slot 4
    [FieldOffset(16)] public ClipboardPostAction PostAction;   // uint: Other=0, Desktop=1, Mspaint=2

    // ---------- offset 24-31 ----------
    [FieldOffset(24)] public KEYBDDATA Kd;            // wVk (int), dwFlags (int) — 8 bytes total
    //   Note: For keyboard packets, bytes 16-23 are unused/garbage. Kd lives at 24-31.

    // ---------- big packet only (32-63): MachineName, 32 bytes ASCII space-padded ----------
    [FieldOffset(32)] public long machineNameP1;      // chars 0-7
    [FieldOffset(40)] public long machineNameP2;      // chars 8-15
    [FieldOffset(48)] public long machineNameP3;      // chars 16-23
    [FieldOffset(56)] public long machineNameP4;      // chars 24-31
}
```

### Sub-structs

```csharp
[StructLayout(LayoutKind.Sequential)]
internal struct MOUSEDATA       // 16 bytes
{
    internal int X;              // virtualized coordinate 0..65535 OR relative delta
    internal int Y;
    internal int WheelDelta;
    internal int dwFlags;        // Win32 WM_* bits (LBUTTON_DOWN, MOUSEEVENTF_MOVE, etc.)
}

[StructLayout(LayoutKind.Sequential)]
internal struct KEYBDDATA       // 8 bytes
{
    internal int wVk;            // Win32 virtual key code
    internal int dwFlags;        // Win32 LLKHF_* (UP=0x80, EXTENDED=0x01)
}
```

### ID convention (`Core/ID.cs`)

```csharp
internal enum ID : uint
{
    NONE = 0,
    ALL  = 255,
}
```

Any other value is a machine id. otak-kvm generates MWB-compatible ids via
`MachineId.FromMachine(hostName, mac)` (SHA-256 of MAC + hostname, first 4
bytes as `uint`). Collision with real MWB machines is statistically
negligible; we do not need to emulate MWB's exact id derivation to join a
pool.

---

## 6. `PackageType` enum and big/small classification

Source: `Core/PackageType.cs:15-57`. All explicitly numbered:

| Value | Name                    | Kind   | Direction | Purpose |
|-------|-------------------------|--------|-----------|---------|
| 0xFF  | `Invalid`               | —      | —         | Mark corrupted packets (magic/checksum fail). |
| 0xFE  | `Error`                 | —      | —         | Short read / socket error. |
| 2     | `Hi`                    | small  | both      | Lightweight hello. Also reused as `MatrixSwapFlag` when ORed with `Matrix (128)`. |
| 3     | `Hello`                 | **big**| both      | Post-handshake identity broadcast with MachineName. |
| 4     | `ByeBye`                | small  | both      | Graceful disconnect. Also reused as `MatrixTwoRowFlag` bit. |
| 20    | `Heartbeat`             | **big**| both      | Keep-alive (no generated key). |
| 21    | `Awake`                 | **big**| both      | Wake-from-sleep signal. |
| 50    | `HideMouse`             | small  | both      | Request peer to hide its cursor. |
| 51    | `Heartbeat_ex`          | **big**| both      | Keep-alive with generated key info. |
| 52    | `Heartbeat_ex_l2`       | **big**| both      | Keep-alive level 2. |
| 53    | `Heartbeat_ex_l3`       | **big**| both      | Keep-alive level 3. |
| 69    | `Clipboard`             | **big**| both      | Clipboard available-signal (metadata only). |
| 70    | `ClipboardDragDrop`     | small  | both      | Drag-drop start. |
| 71    | `ClipboardDragDropEnd`  | small  | both      | Drag-drop end. |
| 72    | `ExplorerDragDrop`      | small  | both      | Explorer-specific drag-drop. |
| 73    | `ClipboardCapture`      | small  | both      | Capture-clipboard command. |
| 74    | `CaptureScreenCommand`  | small  | both      | Capture-screen command. |
| 75    | `ClipboardDragDropOperation` | small | both  | Drag-drop operation type. |
| 76    | `ClipboardDataEnd`      | **big**| both      | Terminator for multi-block clipboard transfer. |
| 77    | `MachineSwitched`       | small  | both      | Notify machine switch completed. |
| 78    | `ClipboardAsk`          | **big**| both      | Request clipboard data from peer (triggers subconnection). |
| 79    | `ClipboardPush`         | **big**| both      | Push clipboard data to peer (triggers subconnection). |
| 121   | `NextMachine`           | small  | both      | Cycle to next machine in matrix. |
| 122   | `Keyboard`              | small  | both      | Keyboard event (wVk + dwFlags in Kd). |
| 123   | `Mouse`                 | small  | both      | Mouse event (X/Y/WheelDelta/dwFlags in Md). |
| 124   | `ClipboardText`         | **big**| both      | Text clipboard block. |
| 125   | `ClipboardImage`        | **big**| both      | Image clipboard block. |
| 126   | `Handshake`             | **big**| client→server | Initial TCP handshake (with Machine1-4 random nonces). |
| 127   | `HandshakeAck`          | **big**| server→client | Handshake response (Machine1-4 bit-inverted). |
| 128   | `Matrix` (flag)         | **big**| both      | Machine matrix update. Combined with `MatrixSwapFlag=2` / `MatrixTwoRowFlag=4` to encode layout. |

### "Big packet" classification

`DATA.IsBigPackage` (`Core/DATA.cs:124-133`) — an outgoing packet uses
`PACKAGE_SIZE_EX = 64` bytes if its `Type` is in the following set, or if
the bit `Matrix (128)` is set:

```
Hello, Awake,
Heartbeat, Heartbeat_ex, Heartbeat_ex_l2, Heartbeat_ex_l3,
Handshake, HandshakeAck,
ClipboardPush, Clipboard, ClipboardAsk, ClipboardImage, ClipboardText,
ClipboardDataEnd,
(Type & Matrix) == Matrix
```

All other known types use `PACKAGE_SIZE = 32`.

---

## 7. Encryption

§7.1-7.3 describe PowerToys up to 0.100. Garage and PowerToys 0.101-0.102
vary the key derivation and the IV (§16.1); PowerToys 0.103 replaced all
three sections with §7.5. The magic number (§7.4) and the packet checksum
(§8) apply to every version.

### 7.1 Key derivation — PBKDF2

Source: `Core/Encryption.cs:117-138`.

```csharp
Rfc2898DeriveBytes key = new(
    passphrase: UserSecurityCode,                           // string, min 16 chars
    salt:       Encoding.Unicode.GetBytes("18446744073709551615"), // 40 bytes; "ulong.MaxValue"
    iterations: 50_000,
    hashAlgorithm: HashAlgorithmName.SHA512);
byte[] aesKey = key.GetBytes(32);   // 256-bit AES key
```

- **Salt constant**: `ulong.MaxValue.ToString(CultureInfo.InvariantCulture)` →
  the string `18446744073709551615` in UTF-16LE (40 bytes). Never changes.
- **Iterations**: 50,000.
- **HMAC**: SHA-512.
- **Output**: 32 bytes → AES-256 key.

> Known test vector (TODO M2-b): capture the AES key produced by MWB 2.2.1
> for a fixed security code and include it in
> `tests/OtakKvm.Transport.Legacy.Tests/KeyDerivationVectors.cs`.

### 7.2 AES configuration

`Core/Encryption.cs:93-113`:

```csharp
symAl = new AesCryptoServiceProvider
{
    KeySize   = 256,
    BlockSize = 128,                    // 16 bytes
    Padding   = PaddingMode.Zeros,
    Mode      = CipherMode.CBC,
};
symAl.GenerateIV();   // IV discarded; overridden below
```

Actual IV (`GenLegalIV`, lines 140-154):

```csharp
string st = "18446744073709551615";      // 20 ASCII bytes
st = st.Substring(0, 16);                // truncate to 16 (AES block size)
byte[] iv = Encoding.ASCII.GetBytes(st); // 16 bytes: 0x31 0x38 0x34 0x34 0x36 0x37 0x34 0x34 0x30 0x37 0x33 0x37 0x30 0x39 0x35 0x35
```

So the initial IV is the ASCII bytes of `"1844674407370955"` (the first 16
characters of the 20-char salt).

### 7.3 Stream framing

`Core/Encryption.cs:156-168`:

```csharp
internal static Stream GetEncryptedStream(Stream raw) =>
    new CryptoStream(raw, symAl.CreateEncryptor(aesKey, iv), CryptoStreamMode.Write);

internal static Stream GetDecryptedStream(Stream raw) =>
    new CryptoStream(raw, symAl.CreateDecryptor(aesKey, iv), CryptoStreamMode.Read);
```

- **One CBC stream per TCP connection.** The IV is the same fixed value on
  both sides, but CBC chains ciphertext blocks, so identical plaintext
  blocks produce different ciphertext after the first block.
- **Both directions share the encryptor/decryptor instance** via the
  `CryptoStream` wrapping the NetworkStream.
- **PaddingMode.Zeros** means partial final blocks are padded with zero
  bytes. In steady state every packet is a multiple of 16 (32 or 64), so
  padding never actually triggers except on abrupt close.

> Because a single CBC state spans the whole connection, losing sync
> (dropped bytes, crash mid-frame) makes all subsequent packets
> undecryptable. MWB detects this via magic-number validation (§8) and
> reconnects.

### 7.4 Magic number

`Core/Encryption.cs:170-197`, `Get24BitHash`:

```csharp
byte[] padded = new byte[32];                       // Package.PACKAGE_SIZE = 32
Array.Copy(Encoding.ASCII.GetBytes(UserSecurityCode), padded,
           Math.Min(UserSecurityCode.Length, 32));  // zero-padded to 32 bytes

byte[] h = SHA512.Create().ComputeHash(padded);
for (int i = 0; i < 50_000; i++)
    h = SHA512.Create().ComputeHash(h);             // Hash 50,000 additional times

uint magic = ((uint)h[0]   << 23) +                 // Note: <<23, not <<24 — MWB bug or deliberate?
             ((uint)h[1]   << 16) +
             ((uint)h[^1]  <<  8) +
             ((uint)h[2]);
```

- **Input**: security code ASCII, zero-padded to exactly 32 bytes. If the
  code is longer than 32 bytes, it is truncated. If shorter, zero-padded.
- **SHA-512 initial hash + 50,000 iterations**. Result is a 64-byte digest.
- **Packing**: `(h[0] << 23) + (h[1] << 16) + (h[63] << 8) + h[2]`. Note
  the `<< 23` (not `<< 24`): `h[0]` and `h[1]` overlap in bit 23, so the
  sum carries where an OR would not. **This is a quirk of the reference
  implementation and must be replicated exactly** for interop.
- Only the **upper 16 bits** (`MagicNumber & 0xFFFF0000`) end up on the
  wire (as bytes 2 and 3 of each packet), so `h[2]` and `h[63]` do not
  affect interop directly, but they do affect internal consistency if we
  ever log `MagicNumber`.

### 7.5 PowerToys 0.103 and later: authenticated records (#76)

Source: `Core/AuthenticatedStream.cs` at tag v0.103.3551 (PowerToys #52944).
otak-kvm: `Crypto/MwbAuthenticatedStream.cs`,
`MwbCompat.PowerToysAuthenticated`. Both TCP connections (15101 and 15100)
are set up the same way. "Client" is the side that dialled.

1. **Hello.** Each side at once sends 38 bytes in the clear, then reads the
   other's:

   | Offset | Size | Value |
   |--------|------|-------|
   | 0 | 4 | `"MWB"`, then `0x01` |
   | 4 | 1 | purpose: 0 control (15101), 1 clipboard (15100) |
   | 5 | 1 | role of the sender: 1 client, 0 server |
   | 6 | 32 | random |

   The purpose must be the same on both sides and the role the opposite one.
2. **Keys.** 64 bytes = PBKDF2-SHA512(password = security code in UTF-8,
   salt = client hello ‖ server hello, 100,000 iterations). The first 32 are
   the AES-256 key for client → server, the last 32 for server → client.
3. **Records.** Everything after the hellos travels as

   ```
   length (uint16, big-endian) ‖ AES-256-GCM ciphertext (length bytes) ‖ tag (16)
   ```

   with at most 16,384 bytes of plaintext and the two length bytes as
   associated data. The nonce is 8 zero bytes, then the record's number in
   its direction as uint32 big-endian, counting from 0. It is not sent, so a
   changed, missing, repeated or reordered record fails to authenticate.
   Record boundaries mean nothing to the packets inside.
4. **Record 0 of each direction is empty** and confirms the key. A tag that
   does not verify here means that the security codes differ.
5. **Any later empty record is the end of writing**: its sender writes
   nothing more. A connection that closes without one was cut.

A failed record ends the connection. So does running out of record numbers
(2^32 - 1), because a nonce must never repeat under one key. Hellos and
record 0 must be exchanged within 10 seconds.

0.103 speaks nothing else. It closes a connection whose first 4 bytes differ,
and it tells the user ("Update Mouse Without Borders on both computers to the
same version") only when it was the one that dialled, once.

otak-kvm keeps the older schemes beside this one:

- **Accepting** (`MwbSecureStreams.AcceptAsync`): the first 4 bytes decide.
  `"MWB\x01"` is this scheme; anything else goes on to the trial decryption
  of the older ones, whose first bytes are random (a 2^-32 chance of being
  taken for this scheme). A peer that opened with this scheme is never
  answered in an older one.
- **Dialling**: one scheme per connection. A peer without a fixed scheme is
  dialled again with the next one (`LegacyCompatPlanner`).

An attacker who can disturb the connections can therefore still push such a
peer to an older scheme, which needs the security code too but does not detect
changed data. Fixing the peer's scheme to PowerToys 0.103 prevents that.

> Checked against the published `AuthenticatedStream.cs` over loopback. Not
> yet tried with an installed PowerToys 0.103; the parts of §10.5 and §12 on
> 0.103 come from reading its source.

---

## 8. Checksum

`Class/SocketStuff.cs:497-514` (send) and `:531-556` (receive).

### Send path

```csharp
bytes[3] = (byte)((MagicNumber >> 24) & 0xFF);
bytes[2] = (byte)((MagicNumber >> 16) & 0xFF);
bytes[1] = 0;
for (int i = 2; i < Package.PACKAGE_SIZE; i++)   // sum 30 bytes: magic[2..3] + payload[4..31]
    bytes[1] = (byte)(bytes[1] + bytes[i]);
// bytes[0] is the PackageType (set before this), excluded from checksum
encryptedStream.Write(bytes, 0, bytes.Length);   // 32 or 64 bytes
```

### Receive path

```csharp
int magic = (buf[3] << 24) | (buf[2] << 16);
if (magic != (Encryption.MagicNumber & 0xFFFF0000))
    buf[0] = (byte)PackageType.Invalid;           // magic mismatch

byte checksum = 0;
for (int i = 2; i < Package.PACKAGE_SIZE; i++)
    checksum = (byte)(checksum + buf[i]);
if (buf[1] != checksum)
    buf[0] = (byte)PackageType.Invalid;           // checksum mismatch

buf[3] = buf[2] = buf[1] = 0;                     // erase header fields
```

Notes:

- Checksum covers bytes 2-31 of the first 32-byte block only. It does NOT
  cover the MachineName portion of big packets (offsets 32-63).
- Magic validation is an integrity check, not an authentication check. Its
  only purpose is to quickly reject obviously-corrupt packets or encryption
  key mismatches.

---

## 9. TCP topology and ports

### 9.1 Ports

MWB `Class/SocketStuff.cs:478-481`:

```csharp
skMessageServer   = new TcpServer(TcpPort + 1, ...);   // control + input + clipboard signaling
skClipboardServer = new TcpServer(TcpPort,     ...);   // clipboard data bulk transfer (ad-hoc)
```

Default `TcpPort = 15100`, so:

| Port  | Role            | Connection lifetime |
|-------|-----------------|---------------------|
| 15101 | Control & input | **Persistent** per peer pair. All encrypted steady-state packets (`Mouse`, `Keyboard`, `Heartbeat`, `Hello`, `Handshake`, `Clipboard` signaling) flow here. |
| 15100 | Clipboard bulk  | **Ad hoc**. Opened per transfer, then closed. The side that wants the content connects and pulls (handshake type `Clipboard`, 69), or the side that has it connects and pushes (`ClipboardPush`, 79). See §12. |

> MWB lets the user change `TcpPort` via settings (PowerToys default 15100,
> `MouseWithoutBordersProperties.TCPPort`). otak-kvm configures the two
> listeners separately (`LegacyListenPort` 15101, `LegacyClipboardPort`
> 15100). An outbound peer's port is its control port; a declared 15100
> (MWB's base port as its settings page shows it) is dialled as 15101, and
> 15100 is never tried as a control port (`LegacyCompatPlanner`, #3).

### 9.2 Socket configuration

`Class/SocketStuff.cs:1283-1286`:

```csharp
socket.SendBufferSize    = PACKAGE_SIZE * 10_000;   // 320 KB
socket.ReceiveBufferSize = PACKAGE_SIZE * 10_000;   // 320 KB
socket.NoDelay           = true;                    // disable Nagle — latency-critical
socket.SendTimeout       = 500;                     // ms
```

---

## 10. Handshake

§10.1-10.4 hold up to PowerToys 0.102; for 0.103 and later see §10.5.

Purpose: mutual proof that both sides possess the same AES key. Uses four
random 32-bit nonces (`Machine1..4` slots) that the server bit-inverts and
returns; client verifies the inversion.

MWB runs the same routine (`MainTCPRoutine`) on both ends: each side sends
its 10 Handshakes, answers every Handshake it reads with a HandshakeAck,
and trusts the connection on the first Ack that carries its own nonces
inverted. 10.1 and 10.2 describe the two halves.

### 10.1 Client side (initiator)

`Class/SocketStuff.cs:1089-1300`:

1. Resolve the peer hostname / IP.
2. `TcpClient.Connect(peerIp, TcpPort + 1)` → port 15101.
3. Attach `CryptoStream` (encrypt) and `CryptoStream` (decrypt) around the
   `NetworkStream`.
4. Fill a `DATA` packet with:
   - `Type = Handshake (126)`
   - every other field random: the packet starts as
     `RandomNumberGenerator.GetBytes(PACKAGE_SIZE_EX)`, so `Src`, `Des`,
     `Id` and `Machine1..4` (call these `N1..N4`) are random. `TcpSend`
     replaces `Src` only when it is `ID.NONE`, so **the Handshake's `Src` is
     not the sender's machine id** (#46)
   - `MachineName = this host's name`
5. **Send the Handshake packet 10 times in a row** (MWB's belt-and-braces
   redundancy). Each send goes through `TcpSendData` which inserts magic
   and checksum bytes, then flushes.
6. Locally flip the nonces: `N1..4 := ~N1..4` (bitwise NOT — one's
   complement). Store expected response.
7. Read one frame on `DecryptedStream`. Expect `Type = HandshakeAck (127)`.
8. Compare received `Machine1..4` against the expected flipped nonces
   (`~N1..~N4`). If all four match → trust established; set
   `SocketStatus = Connected`; call `SendHeartBeat(initial: true)`.
9. Any of the following → mark `InvalidKey`, close socket, increment
   failed-attempt counter:
   - More than 10 packets received before a valid `HandshakeAck`.
   - Magic-number mismatch.
   - Machine1..4 do not match.
10. After 10 consecutive failed attempts MWB force-quits. otak-kvm should
    surface this via `PeerState.Lost` instead of force-quit.

### 10.2 Server side (acceptor)

`Class/SocketStuff.cs:1261-1384`:

1. `AcceptSocket()` on port 15101. Wrap in CryptoStream (encrypt/decrypt).
2. Read frames until a `Type = Handshake (126)` arrives.
3. Construct response:
   - `Type = HandshakeAck (127)`
   - `Src = ID.NONE`, which `TcpSend` replaces with the sender's own
     `MachineID`: **the Ack's `Src` is the sender's machine id**
   - `Machine1..4 := ~received.Machine1..4`
   - `MachineName = this host's name`
4. Send via `TcpSend` (magic + checksum filled in).
5. Client verifies; subsequent packets start flowing.

### 10.3 Sequence diagram

```
CLIENT                                          SERVER
------                                          ------
TcpClient.Connect(peer, 15101)
(raw socket up)
CryptoStream wrap                               Accept → CryptoStream wrap

DATA{Type=Handshake(126), Src/Des/Id random,
     Machine1..4=N1..N4}
──── encrypted 64B ───────────▶ (×10 times)

                                                Read: DATA{Handshake, M1..4=N1..N4}
                                                Reply DATA{Type=HandshakeAck(127),
                                                           Src=server id,
                                                           Machine1..4 = ~N1..~N4,
                                                           MachineName=server_host}
◀───────────── encrypted 64B ───

Read: Machine1..4 == ~N1..N4 ?
  yes → SocketStatus.Connected
        SendHeartBeat(initial=true)
  no  → close, InvalidKey
```

---

### 10.4 Peer identity and packet Ids (#46)

MWB learns a peer's machine id from the connection, not from the Handshake:

- `MainTCPRoutine` sets `remoteID = package.Src` for every packet it reads;
  on the trusted Ack it stores `currentTcp.MachineId = remoteID`, so the
  peer's id is the `Src` of the HandshakeAck it accepted.
- `SkSend` writes a packet only to the connected sockets whose `MachineId`
  equals `Des` (or, for `ID.ALL`, the sockets of machines in its matrix).
  `Receiver` handles Mouse and Keyboard only when `Des` is its own
  `MachineID` or `ID.ALL`; Hello and Heartbeat add the sender to its
  machine pool by `Src` and `MachineName` without looking at `Des`.

So both ends must agree on the ids carried by the Acks. otak-kvm:

- sends its HandshakeAck with `Src = self id` (an Ack with `Src = 0` makes
  MWB store 0 as this host's id, and it never sends to it);
- takes the peer's id from the `Src` of the peer's HandshakeAck, and its
  name from the Ack's `MachineName`. Only an Ack with neither falls back to
  the Handshake's values. A peer id equal to the self id is `Reflected`.

Taking the id from the Handshake's random `Src` gave every connection a new
id: input addressed to it was dropped by MWB while both ends showed
Connected, and the matrix filled with ghost slots.

**Packet Ids.** `SkSend` numbers every packet with
`Interlocked.Increment(ref Package.PackageID)` and writes the same packet,
with the same Id, to every matching socket, so a machine that holds two
connections (the one it dialled and the one it accepted) sends each packet
on both. `Receiver.PreProcess` drops a packet whose Id is among the last 50
it processed from any connection (`RecentProcessedPackageIDs`, a ring that
starts as zeros), except ClipboardText, ClipboardImage, Handshake and
HandshakeAck. MWB saves `PackageID` when it closes its sockets and starts
from the saved value.

otak-kvm therefore numbers every packet it writes after the handshake
(Hello, Heartbeat, input, clipboard framing) from one process-wide counter
that starts at a random value and skips 0 (`LegacyPacketIds`). Id 0, or a
counter that starts again at 1 for each session, gets packets dropped as
repeats: the Hello that carries this host's name among them. On the
receiving side the bridge keeps a machine's second connection as the
standby of the first and drops the second copy of each event (DESIGN.md
§6.3).

### 10.5 PowerToys 0.103 and later: one Handshake each way (#76)

`Class/SocketStuff.cs:1318-1345` (v0.103.3551). The streams have already
proved the security code (§7.5), so the packets only say who is there. Both
sides do the same:

1. Send one `Handshake (126)` with `Src` = own machine id and `MachineName`
   = own name. There are no nonces, and here `Src` is real, unlike in §10.1.
2. Read the peer's. Anything but a Handshake, a `Src` of 0 (`ID.NONE`) or
   255 (`ID.ALL`), or a blank name closes the connection.

No `HandshakeAck (127)` follows. From then on 0.103 closes the connection on
any `Handshake`, `HandshakeAck` or packet with a wrong magic number or
checksum; the error counters of §11.1 are gone.

otak-kvm does the same in `LegacyHandshake.IdentifyAsync`
(`InvalidIdentification`), and refuses its own machine id as `Reflected`.
The packet Ids of §10.4 are unchanged.

## 11. Reconnection and error handling

### 11.1 Error counters (`Class/SocketStuff.cs:531-556`, `1331-1365`)

- Any single packet with **magic mismatch** or **checksum mismatch** is
  stamped `Invalid` and an internal counter increments.
- **5 consecutive invalid packets** → close socket, mark `SocketStatus.Error`,
  flag `PleaseReopenSocket`. Reconnect loop takes over.
- **10 pre-trust invalid packets** (before a valid `HandshakeAck`) → send
  10× `Invalid` packets back (courtesy), close socket, set `InvalidKey`.

### 11.2 Timing

- **Connect timeout**: 60,000 ms (`CONNECT_TIMEOUT`). Handshake must finish
  within half of this (30 s).
- **Socket retry backoff** (MWB's non-exponential approach):
  - `WSAEADDRINUSE (10048)` → sleep 10 s before retry.
  - `WSAEADDRNOTAVAIL (10049)` → sleep 1 s.
  - Any other `SocketException` → sleep 5 s.
  - Max 5 auto-restart attempts before giving up entirely.
- **Dead-peer detection**: no explicit ping/pong. A `Heartbeat` is sent
  roughly every second; if no frame is read for several seconds the socket
  hits `SendTimeout = 500 ms` on the next write and closes.

### 11.3 otak-kvm improvements (planned for M2)

- Replace 5 s fixed sleep with exponential backoff: 100 ms → 200 → 400 →
  … capped at 30 s.
- Listen for `SystemEvents.PowerModeChanged (Resume)` and trigger
  immediate reconnect + heartbeat.
- Listen for `NetworkChange.NetworkAddressChanged` and cancel/re-establish
  connections when the primary NIC changes.
- Expose a `PeerState` transition to the UI so the user sees
  `Connecting → Handshaking → Connected` and reconnects are visible, not
  silent hangs.

---

## 12. Clipboard subconnection

`Core/Clipboard.cs`, `Class/SocketStuff.cs:1633-1720`.

Up to 1 MiB, MWB sends clipboard content inline on the **15101 control
stream** (`ClipboardText`, `ClipboardImage`, `ClipboardDataEnd`). Above
that, and for files, it announces on 15101 (`Clipboard`) and the content
moves over a **separate ad-hoc TCP connection to port 15100**.

### Flow

1. Local clipboard changes on host A.
2. If the content fits inline (compressed text, or an image PNG, at most
   1 MiB), A streams it on the existing 15101 connection as a sequence of
   `ClipboardText (124)` or `ClipboardImage (125)` big packets (48 payload
   bytes each) terminated by `ClipboardDataEnd (76)`. No subconnection is
   used; the flow ends here.
3. Otherwise (bigger content, or any file), A sends `PackageType.Clipboard`
   (type 69, big packet) on 15101 to announce it, with a `PostAction` hint
   (Other / Desktop / Mspaint).
4. B opens a **new TCP connection to A on port 15100** and shakes hands
   with handshake type `Clipboard` (69) — a pull.
5. A's 15100 listener replies with its own handshake, then writes a
   1024-byte `{size}*{label}` header (label `image`, `text`, or a full file
   path) followed by the raw bytes. MWB writes the whole `MemoryStream`
   buffer it encoded the content into, so a PNG can be followed by zero
   bytes.
6. When B has no connection to A that B dialled itself, it does not expect
   to reach A: instead of step 4 it sends `ClipboardAsk` (78) on 15101, and
   A connects to B's 15100 with handshake type `ClipboardPush` (79) and
   sends the same header and bytes (`Receiver.cs` ~314). A listener takes
   content only on a handshake of type 79; on 69 it sends its own clipboard.
7. The 15100 connection closes once the payload is delivered. The 15101
   connection stays up throughout.

### PowerToys 0.103 and later: the end of writing (#76)

`Core/Clipboard.cs:1165-1330` (v0.103.3551). The flow, the two 64-byte
handshake packets and the 1024-byte header are the same, inside the records of
§7.5. New is who may write when:

- The accepting side always answers with type 69, also to a push. The dialling
  side refuses an answer of type 79.
- The handshake settles which side sends: the dialling side after a 79, the
  accepting side after a 69.
- The side that does **not** send ends its writing (an empty record) right
  after the handshake.
- The side that sends waits for that before its header and payload, and ends
  its own writing after the last byte.
- The receiver needs that end right after the announced number of bytes and
  drops the whole transfer when more data or a closed connection comes instead.
- 0.103 also refuses a handshake whose `Src` is not the id it knows for that
  machine name, or whose machine has no live control connection.

### otak-kvm decision

otak-kvm implements the inline path for both text and images (at most
`LegacyClipboardFraming.MaxInlineBytes`, 1 MiB) and, for images only, the
subconnection path above that size:

- Outbound: an image over 1 MiB is pushed straight to the peer's 15100
  (`LegacyImageChannel.Push`, handshake type 79). otak-kvm never sends a
  `Clipboard` (69) announcement for its own content.
- Inbound: an image a peer announces (`Clipboard`, 69) is pulled from its
  15100 (`LegacyClipboardPulls`, handshake type 69); our own 15100 listener
  also accepts a peer's unsolicited push.
- Not implemented: text or files over the pull path (an announced transfer
  that is not an image is read only as far as its header, then dropped as
  `Unsupported`), sending our own announcement, and answering
  `ClipboardAsk` (78) — the packet type is recognized but otak-kvm neither
  sends nor reacts to it.
- Files (#78): `FileUploadHandler` pushes them like images, handshake type
  79, to every peer. Two fields differ from an image:
  - `PostAction` (offset 16 of the handshake packet) is 1, Desktop: MWB saves
    into `Desktop\MouseWithoutBorders` and replaces a file of the same name.
    With 0 it keeps the file in a hidden folder and puts it on the clipboard.
  - The label is `file:\{name}`. MWB takes any label that does not start with
    `image` or `text` for a path and keeps its last part. A bare
    `image.png` would be clipboard content, and `file:image.png` a name with
    a colon in it. otak-kvm up to 0.1.14 looks for `file:` and keeps the last
    part too.
- otak-kvm up to 0.1.14 sends files with handshake type 69 and `file:{name}`.
  Our listener still takes that in the three older schemes.
- "Received": MWB sends no answer. It reads to the end of the stream and closes
  in good order; when it refuses (no live session with that machine name and
  id) it answers the handshake and closes with our bytes unread, which resets
  the connection. So `SendAsync` ends its writing, reads until the peer
  closes, and checks 200 ms later that no reset followed. A reset, or 30 s
  without progress, is `LegacyTransferNotReceivedException`. When MWB cannot
  save a file it has read, the sender cannot see it. otak-kvm resets the
  connection itself in that case.
- A PowerToys 0.103 peer that connects to our 15100 with type 69 wants our
  clipboard. otak-kvm does not serve it and closes the connection (6004
  `Unsupported`).

---

## 13. Minimum viable packet set (M2 MVP)

To get "otak-kvm CLI ↔ MWB 2.2.1 hit a remote key / move a cursor", these
PackageTypes are required on both send and receive:

- `Handshake (126)`, `HandshakeAck (127)` — connection establishment.
- `Hello (3)` — MachineName exchange so MWB's machine matrix has something
  to show; MWB will not register a peer in its pool without this.
- `Heartbeat (20)` — keep-alive; MWB times out the connection without it.
- `Mouse (123)` — move + buttons + wheel.
- `Keyboard (122)` — keys.
- `ByeBye (4)` — polite disconnect (helpful in tests).

Everything else (`Matrix`, `Clipboard*`, `DragDrop*`, `Awake`,
`HideMouse`, `NextMachine`, `MachineSwitched`, `Heartbeat_ex_*`) is
optional for MVP. They should be parsed-and-dropped rather than causing
errors.

---

## 14. PackageType → `InputEvent` mapping

Reference for `LegacyEventConverter.cs` in M2-e.

| `PackageType`            | `InputEvent`                        | Conversion notes |
|--------------------------|-------------------------------------|------------------|
| `Mouse (123)`            | `MouseMoveEvent` / `MouseButtonEvent` / `MouseWheelEvent` | Dispatch based on `Md.dwFlags`: `WM_MOUSEMOVE` → move with virtual coords `(Md.X, Md.Y)`, or a relative move when both are 100000 or more away from 0 (MWB "Move mouse relatively": each delta is moved 100000 away from 0, `Event.MOVE_MOUSE_RELATIVE`); button message → button event, where `WM_XBUTTONDOWN` / `WM_XBUTTONUP` carry the button number (1 or 2) in `Md.WheelDelta` (0, from otak-kvm up to 0.1.13, is read as 1); `WM_MOUSEWHEEL` → wheel with `Md.WheelDelta`. Sending: a relative move of (0, 0), the keep-awake nudge, goes out as `Awake`, because MWB takes any `Mouse` packet as being controlled. |
| `Keyboard (122)`         | `KeyEvent`                          | `VirtualKey = Kd.wVk`, `ScanCode = 0` (MWB sends none; `InputInjector` then injects by virtual key, as MWB does), `State = (Kd.dwFlags & LLKHF_UP) ? Up : Down`, `Extended = (Kd.dwFlags & LLKHF_EXTENDED) != 0`. |
| `Hello (3)`              | `PeerHelloEvent`                    | `DisplayName = DATA.MachineName` (trimmed), `Version = "mwb-legacy"`. |
| `Heartbeat (20)`, `Heartbeat_ex (51..53)` | `PeerHeartbeatEvent`    | All four heartbeat variants normalize to the same event. |
| `ByeBye (4)`             | `PeerGoodbyeEvent`                  | `Reason = null`. |
| `ClipboardText (124)` / `ClipboardImage (125)` / `ClipboardDataEnd (76)` | `ClipboardTextEvent` / `ClipboardImageEvent` | Reassembled by `LegacyClipboardReassembler`: chunks accumulate per connection and the terminator emits one event (`ClipboardImage` payload decoded as a PNG). |
| `Clipboard (69)`         | (none directly)                     | Read only to trigger a pull of the announced image (`PullAnnounced` → `LegacyImageChannel.PullAsync`); otherwise not converted. |
| `ClipboardAsk (78)` / `ClipboardPush (79)` | —                     | Recognized, not emitted as `InputEvent`. `ClipboardPush` only marks the handshake of the 15100 subconnection (see §12); otak-kvm never sends or answers `ClipboardAsk`. |
| `Matrix (128)` + flags   | `MatrixUpdateEvent`                 | v1: **drop** (otak-kvm carries its own matrix in UI). v2: parse `Machine1..4` as the matrix slots and emit. |
| `NextMachine (121)`, `MachineSwitched (77)`, `HideMouse (50)`, `Awake (21)` | —     | Received: dropped (`Awake` still counts as a sign of life). `Awake` is sent for a keep-awake nudge, see `Mouse`. |
| `Handshake (126)` / `HandshakeAck (127)` | —                          | Consumed by `LegacyHandshake`, never emitted as `InputEvent`. |
| `Hi (2)`                 | —                                   | Drop. MWB uses it rarely. |
| `Invalid (0xFF)` / `Error (0xFE)` | —                           | Signals to the framer; never emitted as `InputEvent`. |

---

## 15. Reference source excerpts

| Topic | MWB source file (`App/`) | Lines | Notes |
|-------|--------------------------|-------|-------|
| Packet sizes | `Core/Package.cs` | 17-18 | `PACKAGE_SIZE = 32`, `PACKAGE_SIZE_EX = 64`. |
| DATA layout | `Core/DATA.cs` | 24-133 | Full `[StructLayout(Explicit)]` union. |
| IsBigPackage | `Core/DATA.cs` | 124-133 | Enumerates which types use 64 bytes. |
| PackageType enum | `Core/PackageType.cs` | 15-57 | 25 named values + `Invalid`/`Error`. |
| MOUSEDATA / KEYBDDATA | `Core/MOUSEDATA.cs`, `Core/KEYBDDATA.cs` | full | `[Sequential]`, 16 and 8 bytes respectively. |
| Key derivation | `Core/Encryption.cs` | 117-138 | PBKDF2-SHA512, 50k iterations, 32 B out. |
| IV derivation | `Core/Encryption.cs` | 140-154 | `"1844674407370955"` ASCII, 16 bytes. |
| AES init | `Core/Encryption.cs` | 93-113 | 256-bit, CBC, Zeros padding. |
| Magic number | `Core/Encryption.cs` | 170-197 | SHA-512 × 50,000 iterations. |
| Send framing | `Class/SocketStuff.cs` | 497-529 | Magic + checksum injection. |
| Receive framing | `Class/SocketStuff.cs` | 531-610 | Validation + `IsBigPackage` second read. |
| Ports | `Class/SocketStuff.cs` | 478-481 | MessageServer = TcpPort+1, ClipboardServer = TcpPort. |
| Handshake (client) | `Class/SocketStuff.cs` | 1089-1300 | Connect, 10× Handshake, verify ACK. |
| Handshake (server) | `Class/SocketStuff.cs` | 1261-1384 | Accept, read Handshake, reply with `~`. |
| Clipboard subconnection | `Class/SocketStuff.cs` | 1633-1720 | Separate 15100 TCP + ShakeHand. |
| Clipboard semantics | `Core/Clipboard.cs` | full | Post actions, data end, drag-drop. |
| Socket options | `Class/SocketStuff.cs` | 1283-1286 | NoDelay, buffers, SendTimeout. |
| Reconnect backoff | `Class/SocketStuff.cs` | 157-159, 276 | 60 s timeout, fixed sleeps. |

All line numbers are against the PowerToys main branch at the point the
shallow clone was taken (2026-04 snapshot).

---

## 16. Compatibility notes

### 16.1 MWB versions

| `MwbCompat` | Versions | Key | Encryption and handshake |
|-------------|----------|-----|--------------------------|
| `Garage` | Standalone MWB up to 2.2.1.x | PBKDF2-SHA1, fixed salt, 50,000 | AES-256-CBC, fixed IV; Handshake / HandshakeAck |
| `PowerToys` | PowerToys 0.64 to 0.100 | PBKDF2-SHA512, fixed salt, 50,000 | as Garage |
| `PowerToysSalted` | PowerToys 0.101 and 0.102 | PBKDF2-SHA512, 100,000; each direction starts with 32 clear bytes, a random salt and a random IV | AES-256-CBC; Handshake / HandshakeAck |
| `PowerToysAuthenticated` | PowerToys 0.103 (0.103.3551) and later | §7.5 | AES-256-GCM records; one Handshake each way (§10.5) |

The magic number uses SHA-256 for Garage and SHA-512 for the rest (§7.4).
otak-kvm accepts all four whatever is configured. MWB itself connects only to
its own kind, so 0.103 and older versions cannot share a pool directly.

Tested or targeted:

- **MWB 2.2.1.327** (standalone Microsoft Garage MSI, 2021-03) — primary
  interop target. otak-kvm M2 exit criterion.
- **MWB in PowerToys v0.98.x** (2026) — same wire format, same ports,
  minor codebase refactors but protocol unchanged. Should interoperate
  without changes.
- **MWB in PowerToys v0.101.2362** — connected as `PowerToysSalted`
  (2026-10-08).
- **MWB in PowerToys v0.103.3551** (2026-12-22) — not yet tried with an
  installed copy; only its `AuthenticatedStream.cs` was run against
  otak-kvm's side of §7.5.
- **MWB 1.x (XP SP3 era)** — target for M3. The protocol was stable
  before 2.x; the main risk is any `Heartbeat_ex_*` variants that older
  builds may not send or handle. Mitigation: emit plain `Heartbeat (20)`
  always, parse `_ex*` leniently.

### 16.2 Non-MWB peers

otak-kvm native peers will NOT accept incoming TCP on 15100/15101 —
those ports are reserved for legacy interop. If an otak-kvm host wants
two otak-kvm peers to talk over Legacy (because firewall blocks QUIC),
the UI must explicitly enable Legacy per peer; it is not the default.

---

## 17. Open questions for M2 implementation

- **Q1**: Does `Hello` (3) really need to be sent by both sides before
  `Mouse`/`Keyboard` are accepted? Test: send directly after
  `HandshakeAck` without `Hello` and observe whether MWB drops packets.
- **Q2**: Is the `Id` field in `DATA` used by MWB for de-duplication, or
  is it advisory? If de-dup is required we need a monotonic counter that
  survives reconnect.
- **Q3**: Are `Matrix` packets required for MWB to route input at all,
  or only for display? If required, we must synthesize a minimal matrix.
- **Q4**: How does `ClipboardAsk` resolve which host:port to connect back
  on? Is the source IP taken from the control socket, or is there a
  field in the packet? Answered for otak-kvm's own push/pull path, which
  never uses `ClipboardAsk`: `LegacyPeer.TryFindClipboardPort` takes the
  peer's address from the already-connected 15101 socket and assumes its
  clipboard listener is one port below its control port (the pair MWB
  uses). MWB does the same for its pull and its `ClipboardAsk` answer
  (`ConnectToRemoteClipboardSocket`): the address of the control connection
  to that machine name, or the name itself when it has none, and its own
  `TcpPort`.

These are testable against a real MWB 2.2.1 instance during M2-g.
