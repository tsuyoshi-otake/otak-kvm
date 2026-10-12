using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace OtakKvm.Transport.Legacy.Tests;

/// <summary>
/// Byte-forwarding loopback proxy whose client-facing sockets can be
/// closed abortively (linger 0 → RST) or gracefully (FIN only) on demand,
/// or stop being read so the client's writes back up like toward a peer
/// that stopped reading.
/// </summary>
internal sealed class ResettingTcpProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly int _upstreamPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentBag<(Socket Client, Socket Upstream)> _pairs = [];
    private readonly Task _acceptLoop;
    private volatile bool _stalled;

    /// <param name="upstreamPort">Loopback port every accepted client is forwarded to.</param>
    /// <param name="clientReceiveBufferSize">
    /// Receive buffer (and so TCP window) of the client-facing sockets; a
    /// small one makes <see cref="StopReadingClients"/> block the client fast.
    /// </param>
    public ResettingTcpProxy(int upstreamPort, int? clientReceiveBufferSize = null)
    {
        _upstreamPort = upstreamPort;
        if (clientReceiveBufferSize is { } size)
        {
            // Accepted sockets inherit it from the listener.
            _listener.Server.ReceiveBufferSize = size;
        }

        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void ResetAllClients()
    {
        while (_pairs.TryTake(out var pair))
        {
            pair.Client.LingerState = new LingerOption(true, 0);
            pair.Client.Close();
            pair.Upstream.Close();
        }
    }

    /// <summary>
    /// Sends a FIN to every client and keeps reading what they send, so the
    /// close is clean however much the client still has in flight. A
    /// socket closed with unread data in its receive buffer sends an RST
    /// instead, which is why closing the far LegacyPeer is not a clean close.
    /// </summary>
    public void EndClientsGracefully()
    {
        foreach (var pair in _pairs)
        {
            pair.Client.Shutdown(SocketShutdown.Send);
        }
    }

    /// <summary>
    /// Stops reading from the clients (at most one more chunk already being
    /// received is forwarded); the connections stay open.
    /// </summary>
    public void StopReadingClients() => _stalled = true;

    /// <summary>
    /// Sends <paramref name="bytes"/> to every client as if the upstream had
    /// sent them. Only use it while the upstream sends nothing, or the bytes
    /// land inside one of its frames.
    /// </summary>
    public void InjectToClients(byte[] bytes)
    {
        foreach (var pair in _pairs)
        {
            pair.Client.Send(bytes);
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptSocketAsync(_cts.Token);
                var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await upstream.ConnectAsync(IPAddress.Loopback, _upstreamPort, _cts.Token);
                _pairs.Add((client, upstream));
                _ = PumpAsync(client, upstream, fromClient: true);
                _ = PumpAsync(upstream, client, fromClient: false);
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested)
        {
            // shutdown
        }
    }

    private async Task PumpAsync(Socket from, Socket to, bool fromClient)
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                if (fromClient && _stalled)
                {
                    await Task.Delay(Timeout.Infinite, _cts.Token);
                }

                var n = await from.ReceiveAsync(buffer, SocketFlags.None, _cts.Token);
                if (n == 0)
                {
                    return;
                }

                await to.SendAsync(buffer.AsMemory(0, n), SocketFlags.None, _cts.Token);
            }
        }
        catch (Exception)
        {
            // Either side closed — the test drives the lifecycle.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        ResetAllClients();
        try
        {
            await _acceptLoop;
        }
        catch
        {
            // shutdown
        }

        _cts.Dispose();
    }
}
