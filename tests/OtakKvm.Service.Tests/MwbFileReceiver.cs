using System.Net;
using System.Net.Sockets;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Crypto;
using OtakKvm.Transport.Legacy.Protocol;

namespace OtakKvm.Service.Tests;

/// <summary>
/// A clipboard port that treats a caller as MWB does (PowerToys v0.102 and
/// v0.103.3551, <c>SocketStuff.SendOrReceiveClipboardData</c> and
/// <c>Clipboard.ReceiveAndProcessClipboardDataCore</c>): it answers every
/// handshake, takes content only after a <c>ClipboardPush</c>, reads until the
/// caller stops sending, and closes the connection in every case.
/// </summary>
internal sealed class MwbFileReceiver : IAsyncDisposable
{
    /// <summary>What the receiver does with a push.</summary>
    public enum Behaviour
    {
        Take,

        /// <summary>Close after the handshake: no session with the caller.</summary>
        Refuse,

        /// <summary>Close with most of the payload unread.</summary>
        CutOff,

        /// <summary>Neither read nor close: another transfer holds the receive gate.</summary>
        Hang,
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _code;
    private readonly Behaviour _behaviour;
    private readonly Task _run;

    public MwbFileReceiver(string code, Behaviour behaviour = Behaviour.Take)
    {
        _code = code;
        _behaviour = behaviour;
        _listener.Start();
        _run = Task.Run(RunAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>File name and content of each file saved.</summary>
    public List<(string Name, byte[] Content)> Saved { get; } = [];

    /// <summary>The folder kind the caller asked for: 1 is the desktop folder.</summary>
    public uint LastPostAction { get; private set; }

    public MwbCompat? LastCompat { get; private set; }

    private async Task RunAsync()
    {
        while (true)
        {
            using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
            try
            {
                await ServeAsync(tcp, _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Security.Cryptography.CryptographicException)
            {
                // The caller has another code or hung up.
            }
        }
    }

    private async Task ServeAsync(TcpClient tcp, CancellationToken ct)
    {
        var streams = await MwbSecureStreams.AcceptAsync(
            tcp.GetStream(), _code, MwbCompat.Garage, LegacyClipboardHandshake.Channel, ct: ct);
        LastCompat = streams.Compat;
        var asked = await LegacyClipboardHandshake.ExchangeAsync(
            streams.EncryptStream, streams.DecryptStream, LegacyClipboardHandshake.Build(new MachineId(0xBBBB2222u), "MWB"), ct);
        LastPostAction = asked.PostAction;
        if (_behaviour == Behaviour.Refuse)
        {
            await Task.Delay(100, ct); // our side has written a small file by then
            return;
        }

        if (asked.Type != LegacyPackageType.ClipboardPush)
        {
            // MWB sends its own clipboard now, whatever the caller writes.
            await streams.EncryptStream.WriteAsync(new LegacyClipboardHeader(3, "text").ToBytes(), ct);
            return;
        }

        if (_behaviour == Behaviour.Hang)
        {
            await Task.Delay(Timeout.Infinite, ct);
        }

        await streams.CompleteWritingAsync(ct);
        var raw = new byte[LegacyClipboardHeader.WireSize];
        await streams.DecryptStream.ReadExactlyAsync(raw, ct);
        if (_behaviour == Behaviour.CutOff)
        {
            return;
        }

        var header = LegacyClipboardHeader.TryParse(raw).ShouldNotBeNull();
        var fileName = header.Label;
        using var content = new MemoryStream();
        await streams.DecryptStream.CopyToAsync(content, ct); // to the end of the stream, not of the file
        var received = content.ToArray();
        if (received.Length < header.DataSize
            || fileName.StartsWith("image", StringComparison.CurrentCultureIgnoreCase)
            || fileName.StartsWith("text", StringComparison.CurrentCultureIgnoreCase))
        {
            return; // incomplete, or clipboard content rather than a file
        }

        Saved.Add((Path.GetFileName(fileName), received[..(int)header.DataSize]));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _listener.Dispose();
        _stop.Dispose();
    }
}
