using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using OtakKvm.Service;
using OtakKvm.Transport.Legacy.Clipboard;
using OtakKvm.Transport.Legacy.Crypto;

namespace OtakKvm.Service.Tests;

/// <summary>
/// <c>uploadFile</c> runs in a LocalSystem process on behalf of the pipe
/// client, so it must read only what the client can read, send only to known
/// peers and stop at the MWB size limit (<see cref="FileUploadHandler"/>).
/// </summary>
public sealed class FileUploadHandlerTests : IDisposable
{
    // Test value only; not a real security code.
    private const string TestSecurityCode = "test-code-0123456789abcdef";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "otak-kvm-upload-" + Guid.NewGuid().ToString("N"));
    private readonly List<(LegacyClipboardRoute Route, LegacyClipboardHeader Header, int Bytes)> _sent = [];

    public FileUploadHandlerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Fact]
    public async Task UnknownHost_IsRefused_BeforeTheFileIsOpened()
    {
        var handler = CreateHandler(new OtakKvmOptions { LegacySecurityCode = TestSecurityCode });
        var caller = new CountingContext();

        (await Should.ThrowAsync<FileUploadException>(
            () => handler.HandleAsync(Request("198.51.100.9", WriteFile("a.txt", 10)), caller, CancellationToken.None)))
            .Message.ShouldBe(FileUploadFailure.UnknownTarget);

        caller.Opens.ShouldBe(0);
        _sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task ConfiguredOutboundPeer_ByName_ReceivesTheFile()
    {
        var options = new OtakKvmOptions
        {
            LegacySecurityCode = TestSecurityCode,
            LegacyClipboardPort = 15198,
            OutboundLegacyPeers = [new LegacyOutboundPeer { Host = "peer-a.example" }],
        };
        var handler = CreateHandler(options);

        (await handler.HandleAsync(Request("peer-a.example", WriteFile("report.txt", 1234)), new CountingContext(), CancellationToken.None))
            .ShouldBeTrue();

        var sent = _sent.ShouldHaveSingleItem();
        sent.Route.EndPoint.ShouldBe(new IPEndPoint(IPAddress.Parse("192.0.2.10"), 15198));
        sent.Header.FileName.ShouldBe("report.txt");
        sent.Bytes.ShouldBe(1234);
    }

    [Theory]
    [InlineData(null, null, TestSecurityCode, MwbCompat.PowerToys)]
    [InlineData("peer-code-0123456789abcdef", MwbCompat.PowerToysAuthenticated, "peer-code-0123456789abcdef", MwbCompat.PowerToysAuthenticated)]
    public async Task ConfiguredPeer_IsSentTo_WithTheSettingsItIsDialledWith(
        string? peerCode, MwbCompat? peerCompat, string code, MwbCompat compat)
    {
        var handler = CreateHandler(new OtakKvmOptions
        {
            LegacySecurityCode = TestSecurityCode,
            LegacyCompat = MwbCompat.PowerToys,
            OutboundLegacyPeers =
            [
                new LegacyOutboundPeer { Host = "192.0.2.99", SecurityCode = "wrong-code-0123456789abcdef" },
                new LegacyOutboundPeer { Host = "192.0.2.10", SecurityCode = peerCode, Compat = peerCompat },
            ],
        });

        (await handler.HandleAsync(Request("peer-a.example", WriteFile("a.txt", 1), 2000), new CountingContext(), CancellationToken.None))
            .ShouldBeTrue();

        var route = _sent.ShouldHaveSingleItem().Route;
        route.EndPoint.Port.ShouldBe(2000);
        route.Context.SecurityCode.ShouldBe(code);
        route.Context.Compat.ShouldBe(compat);
    }

    [Fact]
    public async Task LivePeer_ByAddress_IsKnown_EvenWhenNotConfigured()
    {
        var live = new DiagnosticStubPeer(new MachineId(0x01020304u)) { RemoteEndpoint = "[::ffff:192.0.2.20]:15101" };
        var handler = CreateHandler(new OtakKvmOptions { LegacySecurityCode = TestSecurityCode }, [live]);

        (await handler.ResolveKnownTargetAsync("192.0.2.20", CancellationToken.None))
            .Address.ShouldBe(IPAddress.Parse("192.0.2.20"));
    }

    [Fact]
    public async Task NameWithSeveralAddresses_MeansTheConnectedOne()
    {
        var live = new DiagnosticStubPeer(new MachineId(0x01020304u)) { RemoteEndpoint = "192.0.2.41:15101" };
        var other = new LegacyOutboundPeer { Host = "192.0.2.40" };
        var its = new LegacyOutboundPeer { Host = "192.0.2.41" };
        var handler = CreateHandler(
            new OtakKvmOptions { LegacySecurityCode = TestSecurityCode, OutboundLegacyPeers = [other, its] }, [live]);

        (await handler.ResolveKnownTargetAsync("two-addresses.example", CancellationToken.None))
            .ShouldBe(new FileUploadHandler.KnownTarget(IPAddress.Parse("192.0.2.41"), its));
    }

    [Fact]
    public async Task IpMappingTarget_IsKnown()
    {
        var options = new OtakKvmOptions
        {
            LegacySecurityCode = TestSecurityCode,
            IpMappings = new Dictionary<string, string> { ["Laptop"] = "192.0.2.30" },
        };

        (await CreateHandler(options).ResolveKnownTargetAsync("192.0.2.30", CancellationToken.None))
            .Address.ShouldBe(IPAddress.Parse("192.0.2.30"));
    }

    [Fact]
    public async Task FileTheCallerCannotRead_IsRefused_WithoutNamingIt()
    {
        var options = new OtakKvmOptions
        {
            LegacySecurityCode = TestSecurityCode,
            OutboundLegacyPeers = [new LegacyOutboundPeer { Host = "192.0.2.10" }],
        };

        var refusal = await Should.ThrowAsync<FileUploadException>(() => CreateHandler(options).HandleAsync(
            Request("192.0.2.10", Path.Combine(_dir, "secret.bin")), new DenyingContext(), CancellationToken.None));
        refusal.Message.ShouldBe(FileUploadFailure.Unreadable);
        refusal.ToString().ShouldNotContain("secret");
        _sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task FileOverTheLimit_IsRefusedWithoutReadingItAll()
    {
        var path = Path.Combine(_dir, "big.bin");
        using (var file = File.Create(path))
        {
            file.SetLength(FileUploadHandler.MaxFileBytes + 1);
        }

        var caller = new CountingContext();
        (await Should.ThrowAsync<FileUploadException>(
            () => FileUploadHandler.ReadAsCallerAsync(caller, path, CancellationToken.None)))
            .Message.ShouldBe(FileUploadFailure.TooLarge);
        caller.BytesRead.ShouldBe(0);
    }

    [Fact]
    public async Task NoUsableSharedCode_ReturnsFalse_AndSendsNothing()
    {
        var handler = CreateHandler(new OtakKvmOptions
        {
            LegacySecurityCode = "short",
            OutboundLegacyPeers = [new LegacyOutboundPeer { Host = "192.0.2.10" }],
        });

        (await handler.HandleAsync(Request("192.0.2.10", WriteFile("a.txt", 1)), new CountingContext(), CancellationToken.None))
            .ShouldBeFalse();
        _sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public async Task PortOutOfRange_IsRefused(int port)
    {
        var handler = CreateHandler(new OtakKvmOptions
        {
            LegacySecurityCode = TestSecurityCode,
            OutboundLegacyPeers = [new LegacyOutboundPeer { Host = "192.0.2.10" }],
        });

        await Should.ThrowAsync<ArgumentException>(() => handler.HandleAsync(
            Request("192.0.2.10", WriteFile("a.txt", 1), port), new CountingContext(), CancellationToken.None));
    }

    private FileUploadHandler CreateHandler(OtakKvmOptions options, IReadOnlyList<IPeer>? live = null) =>
        new(
            options,
            () => live ?? [],
            new MachineId(0x0A0B0C0Du),
            "this-pc",
            NullLogger.Instance,
            resolve: (host, _) => Task.FromResult(host switch
            {
                "peer-a.example" => new[] { IPAddress.Parse("192.0.2.10") },
                "two-addresses.example" => [IPAddress.Parse("192.0.2.40"), IPAddress.Parse("192.0.2.41")],
                _ when IPAddress.TryParse(host, out var ip) => [ip],
                _ => throw new System.Net.Sockets.SocketException(11001),
            }),
            send: (route, header, payload, _) =>
            {
                _sent.Add((route, header, payload.Length));
                return Task.CompletedTask;
            });

    private string WriteFile(string name, int bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private static JsonElement? Request(string host, string path, int? port = null)
    {
        var json = port is null
            ? JsonSerializer.Serialize(new { host, path })
            : JsonSerializer.Serialize(new { host, path, port });
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    /// <summary>Opens with the test's own rights and counts what it hands out.</summary>
    private sealed class CountingContext : RpcCallContext
    {
        private CountingStream? _last;

        public int Opens { get; private set; }

        public long BytesRead => _last?.BytesRead ?? 0;

        public override Stream OpenReadAsClient(string path)
        {
            Opens++;
            return _last = new CountingStream(ForCurrentProcess.OpenReadAsClient(path));
        }
    }

    /// <summary>A client without read access to anything.</summary>
    private sealed class DenyingContext : RpcCallContext
    {
        public override Stream OpenReadAsClient(string path) =>
            throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
