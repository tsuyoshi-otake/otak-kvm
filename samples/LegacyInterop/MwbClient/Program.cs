// Minimal interop CLI for validating OtakKvm.Transport.Legacy against a
// live Microsoft Mouse Without Borders (MWB) instance. Connects to the
// peer's control port (default 15101), runs the handshake, and either
// streams synthetic mouse-move packets or prints received InputEvents.
//
// Usage (on a Win11 or WinXP host running MWB):
//   mwb-client connect --host 192.168.1.10 --code 1234567890ABCDEF --name OTAKKVM-DEV
//   mwb-client listen  --port 15101        --code 1234567890ABCDEF --name OTAKKVM-DEV

using System.Net;
using System.Net.NetworkInformation;
using OtakKvm.Core;
using OtakKvm.Transport.Legacy.Server;
using OtakKvm.Transport.Legacy.Session;

if (args.Length == 0)
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  mwb-client connect --host <ip> [--port <15101>] --code <security-code> [--name <hostname>]");
    Console.WriteLine("  mwb-client listen  [--port <15101>] --code <security-code> [--name <hostname>]");
    return 1;
}

var options = ParseOptions(args[1..]);
var name = options.GetValueOrDefault("name", Environment.MachineName);
var code = options.GetValueOrDefault("code") ?? throw new ArgumentException("--code is required");

var self = DeriveMachineId(name);
var context = new LegacyPeerContext(self, name, code, new SystemClock());

Console.WriteLine($"self id   : {self}");
Console.WriteLine($"self name : {name}");

var mode = args[0].ToLowerInvariant();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

return mode switch
{
    "connect" => await RunConnectAsync(options, context, cts.Token),
    "listen" => await RunListenAsync(options, context, cts.Token),
    _ => UsageError(),
};

static async Task<int> RunConnectAsync(
    Dictionary<string, string> options,
    LegacyPeerContext context,
    CancellationToken ct)
{
    var host = options.GetValueOrDefault("host") ?? throw new ArgumentException("--host is required");
    var port = int.Parse(options.GetValueOrDefault("port", "15101"));

    Console.WriteLine($"connecting to {host}:{port}...");
    await using var peer = await LegacyPeer.ConnectAsync(host, port, context, ct: ct);
    Console.WriteLine($"connected: remote id={peer.Id}, name={peer.DisplayName}");

    var receive = Task.Run(async () =>
    {
        await foreach (var evt in peer.Incoming.ReadAllAsync(ct))
        {
            Console.WriteLine($"  <- {evt.GetType().Name} from={evt.Origin}");
        }
    }, ct);

    // Send a stream of synthetic mouse moves so MWB shows activity.
    var rand = new Random(42);
    int step = 0;
    while (!ct.IsCancellationRequested)
    {
        var x = rand.Next(10000, 55000);
        var y = rand.Next(10000, 40000);
        await peer.SendAsync(
            new MouseMoveEvent
            {
                Origin = context.SelfId,
                Target = MachineId.None,
                TimestampUnixNs = context.Clock.UnixNanosNow(),
                DeltaX = 0,
                DeltaY = 0,
                Absolute = true,
                VirtualX = x,
                VirtualY = y,
            },
            ct);

        if (++step % 30 == 0)
        {
            await peer.SendAsync(
                new PeerHeartbeatEvent
                {
                    Origin = context.SelfId,
                    Target = MachineId.None,
                    TimestampUnixNs = context.Clock.UnixNanosNow(),
                },
                ct);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(33), ct);
    }

    try { await receive; } catch (OperationCanceledException) { }
    return 0;
}

static async Task<int> RunListenAsync(
    Dictionary<string, string> options,
    LegacyPeerContext context,
    CancellationToken ct)
{
    var port = int.Parse(options.GetValueOrDefault("port", "15101"));
    await using var server = new LegacyTcpServer(context, new IPEndPoint(IPAddress.Any, port));
    server.Start();
    Console.WriteLine($"listening on {server.LocalEndPoint}");

    try
    {
        await foreach (var peer in server.AcceptedPeers.ReadAllAsync(ct))
        {
            _ = HandlePeerAsync(peer, ct);
        }
    }
    catch (OperationCanceledException) { }

    return 0;
}

static async Task HandlePeerAsync(LegacyPeer peer, CancellationToken ct)
{
    Console.WriteLine($"  peer connected: id={peer.Id}, name={peer.DisplayName}");
    try
    {
        await foreach (var evt in peer.Incoming.ReadAllAsync(ct))
        {
            Console.WriteLine($"  <- {evt.GetType().Name} from={evt.Origin} target={evt.Target}");
        }
    }
    catch (OperationCanceledException) { }
    finally
    {
        await peer.DisposeAsync();
        Console.WriteLine($"  peer {peer.Id} disposed");
    }
}

static Dictionary<string, string> ParseOptions(string[] args)
{
    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i].StartsWith("--") && i + 1 < args.Length)
        {
            result[args[i][2..]] = args[++i];
        }
    }

    return result;
}

static MachineId DeriveMachineId(string name)
{
    var mac = NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .Select(n => n.GetPhysicalAddress())
        .FirstOrDefault() ?? PhysicalAddress.None;
    return MachineId.FromMachine(name, mac);
}

static int UsageError()
{
    Console.Error.WriteLine("Unknown mode. Use 'connect' or 'listen'.");
    return 1;
}
