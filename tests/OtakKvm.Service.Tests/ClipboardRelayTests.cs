using System.Text.Json;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using OtakKvm.Service;
using OtakKvm.TestSupport;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The Service half of clipboard sharing: what a peer copied goes to the App
/// as an IPC notification, what the App copied goes to the router as a
/// broadcast, and the content never reaches the log.
/// </summary>
public sealed class ClipboardRelayTests
{
    private const string Secretish = "clipboard-content-must-not-be-logged";
    private static readonly MachineId Self = new(0x1111);
    private static readonly MachineId Peer = new(0x2222);

    private sealed class FixedClock : IOtakKvmClock
    {
        public long UnixNanosNow() => 42;
    }

    private sealed class Harness
    {
        public List<InputEvent> Dispatched { get; } = [];
        public List<(string Method, object Payload)> Notified { get; } = [];
        public DiagnosticLogCapture<ClipboardRelay> Log { get; } = new();
        public bool HasUserSession { get; set; } = true;
        public bool HasPeer { get; set; } = true;
        public TaskCompletionSource NotifySeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ClipboardRelay Create(bool enabled = true, Func<string, object, Task>? notify = null) => new(
            Self,
            enabled,
            dispatch: (evt, _) =>
            {
                Dispatched.Add(evt);
                return ValueTask.CompletedTask;
            },
            notify: notify ?? ((method, payload) =>
            {
                Notified.Add((method, payload));
                NotifySeen.TrySetResult();
                return Task.CompletedTask;
            }),
            hasUserSession: () => HasUserSession,
            hasPeer: () => HasPeer,
            new FixedClock(),
            Log);
    }

    private static ClipboardTextEvent Clip(string text) => new()
    {
        Origin = Peer,
        Target = MachineId.None,
        TimestampUnixNs = 1,
        Text = text,
    };

    private static void ShouldNotContainContent(DiagnosticLogCapture<ClipboardRelay> log)
    {
        foreach (var entry in log.Entries)
        {
            entry.Message.ShouldNotContain(Secretish);
            foreach (var value in entry.Properties.Values)
            {
                (value?.ToString() ?? string.Empty).ShouldNotContain(Secretish);
            }
        }
    }

    [Fact]
    public async Task RemoteText_IsNotifiedToTheApp_AndOnlyItsSizeIsLogged()
    {
        var h = new Harness();
        var relay = h.Create();

        relay.TryDeliverRemote(Clip(Secretish)).ShouldBeTrue();
        await h.NotifySeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var (method, payload) = h.Notified.ShouldHaveSingleItem();
        method.ShouldBe(OtakKvmIpcConstants.ClipboardTextNotification);
        JsonSerializer.SerializeToElement(payload).GetProperty("text").GetString().ShouldBe(Secretish);

        var received = h.Log.WithId(KvmLogEvents.ClipboardReceived.Id).ShouldHaveSingleItem();
        received.Prop<int>("Chars").ShouldBe(Secretish.Length);
        received.Prop<MachineId>("Origin").ShouldBe(Peer);
        ShouldNotContainContent(h.Log);
    }

    [Fact]
    public void NonClipboardEvent_IsLeftForInputDelivery()
    {
        var h = new Harness();
        var key = new KeyEvent
        {
            Origin = Peer,
            Target = Self,
            TimestampUnixNs = 1,
            VirtualKey = 0x41,
            ScanCode = 0x1E,
            State = KeyState.Down,
        };

        h.Create().TryDeliverRemote(key).ShouldBeFalse();
        h.Notified.ShouldBeEmpty();
        h.Log.Entries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Disabled")]
    [InlineData("TooLarge")]
    [InlineData("NoUserSession")]
    public void RemoteText_ThatCannotBeShared_IsConsumedAndLoggedAsDropped(string reason)
    {
        var h = new Harness { HasUserSession = reason != "NoUserSession" };
        var relay = h.Create(enabled: reason != "Disabled");
        var text = reason == "TooLarge" ? new string('x', ClipboardRelay.MaxChars + 1) : Secretish;

        relay.TryDeliverRemote(Clip(text)).ShouldBeTrue();

        h.Notified.ShouldBeEmpty();
        var dropped = h.Log.WithId(KvmLogEvents.ClipboardDropped.Id).ShouldHaveSingleItem();
        dropped.Prop<string>("Direction").ShouldBe("Inbound");
        dropped.Prop<string>("Reason").ShouldBe(reason);
        dropped.Prop<int>("Size").ShouldBe(text.Length);
        ShouldNotContainContent(h.Log);
    }

    [Fact]
    public async Task RemoteText_WhenTheNotificationFails_IsLoggedAsDropped()
    {
        var h = new Harness();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = h.Create(notify: (_, _) =>
        {
            failed.TrySetResult();
            return Task.FromException(new IOException("pipe broken"));
        });

        relay.TryDeliverRemote(Clip(Secretish)).ShouldBeTrue();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The log call runs right after the faulted task is observed.
        for (var i = 0; i < 100 && h.Log.WithId(KvmLogEvents.ClipboardDropped.Id).Count == 0; i++)
        {
            await Task.Delay(10);
        }

        h.Log.WithId(KvmLogEvents.ClipboardDropped.Id).ShouldHaveSingleItem()
            .Prop<string>("Reason").ShouldBe("NoUserSession");
        h.Log.WithId(KvmLogEvents.ClipboardReceived.Id).ShouldBeEmpty();
        ShouldNotContainContent(h.Log);
    }

    [Fact]
    public async Task LocalText_IsBroadcastFromThisMachine()
    {
        var h = new Harness();

        (await h.Create().PublishLocalAsync(Secretish, CancellationToken.None)).ShouldBeTrue();

        var clip = h.Dispatched.ShouldHaveSingleItem().ShouldBeOfType<ClipboardTextEvent>();
        clip.Origin.ShouldBe(Self);
        clip.Target.ShouldBe(MachineId.None);
        clip.TimestampUnixNs.ShouldBe(42);
        clip.Text.ShouldBe(Secretish);
        h.Log.WithId(KvmLogEvents.ClipboardPublished.Id).ShouldHaveSingleItem()
            .Prop<int>("Chars").ShouldBe(Secretish.Length);
        ShouldNotContainContent(h.Log);
    }

    [Theory]
    [InlineData("Disabled")]
    [InlineData("TooLarge")]
    public async Task LocalText_ThatCannotBeShared_IsRefused(string reason)
    {
        var h = new Harness();
        var text = reason == "TooLarge" ? new string('x', ClipboardRelay.MaxChars + 1) : Secretish;

        (await h.Create(enabled: reason != "Disabled").PublishLocalAsync(text, CancellationToken.None)).ShouldBeFalse();

        h.Dispatched.ShouldBeEmpty();
        var dropped = h.Log.WithId(KvmLogEvents.ClipboardDropped.Id).ShouldHaveSingleItem();
        dropped.Prop<string>("Direction").ShouldBe("Outbound");
        dropped.Prop<string>("Reason").ShouldBe(reason);
    }

    // The App never sends a text again that the Service accepted, so a copy
    // made while the other PC is asleep must not count as accepted.
    [Fact]
    public async Task LocalText_WithNoPeerConnected_IsRefused_AndSentOnTheNextCopy()
    {
        var h = new Harness { HasPeer = false };
        var relay = h.Create();

        (await relay.PublishLocalAsync(Secretish, CancellationToken.None)).ShouldBeFalse();

        h.Dispatched.ShouldBeEmpty();
        h.Log.WithId(KvmLogEvents.ClipboardPublished.Id).ShouldBeEmpty();
        var dropped = h.Log.WithId(KvmLogEvents.ClipboardDropped.Id).ShouldHaveSingleItem();
        dropped.Level.ShouldBe(Microsoft.Extensions.Logging.LogLevel.Information);
        dropped.Prop<string>("Direction").ShouldBe("Outbound");
        dropped.Prop<string>("Reason").ShouldBe("NoPeer");
        ShouldNotContainContent(h.Log);

        h.HasPeer = true;
        (await relay.PublishLocalAsync(Secretish, CancellationToken.None)).ShouldBeTrue();
        h.Dispatched.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task LocalText_AtTheLimit_IsBroadcast()
    {
        var h = new Harness();

        (await h.Create().PublishLocalAsync(new string('x', ClipboardRelay.MaxChars), CancellationToken.None))
            .ShouldBeTrue();
        h.Dispatched.Count.ShouldBe(1);
    }

    [Fact]
    public async Task PublishRequest_WithoutTextString_IsRefused()
    {
        var h = new Harness();
        var relay = h.Create();

        (await relay.HandlePublishRequestAsync(null, CancellationToken.None)).ShouldBeFalse();
        (await relay.HandlePublishRequestAsync(JsonSerializer.SerializeToElement(new { text = 5 }), CancellationToken.None))
            .ShouldBeFalse();
        (await relay.HandlePublishRequestAsync(JsonSerializer.SerializeToElement(new { other = "x" }), CancellationToken.None))
            .ShouldBeFalse();
        h.Dispatched.ShouldBeEmpty();
    }

    // JSON writes each of these characters as \uXXXX, six on the wire.
    [Fact]
    public async Task OverTheWire_TheLongestText_PassesBothWays_AndALongerOneIsRefused_OnTheSameConnection()
    {
        var h = new Harness();
        var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
        await using var server = new NdjsonRpcServer(pipe);
        var relay = h.Create(notify: (method, payload) => server.NotifyAsync(method, payload));
        server.RegisterMethod<bool>(OtakKvmIpcConstants.PublishClipboardTextMethod, relay.HandlePublishRequestAsync);
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();
        await using var client = await OtakKvmServiceClient.ConnectAsync(TimeSpan.FromSeconds(5), pipeName: pipe);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ClipboardTextReceived += (_, e) => received.TrySetResult(e.Text);
        var longest = new string('あ', ClipboardRelay.MaxChars);

        (await client.PublishClipboardTextAsync(longest)).ShouldBeTrue();
        h.Dispatched.ShouldHaveSingleItem().ShouldBeOfType<ClipboardTextEvent>().Text.ShouldBe(longest);

        relay.TryDeliverRemote(Clip(longest)).ShouldBeTrue();
        (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(longest);

        (await client.PublishClipboardTextAsync(new string('あ', 2 * ClipboardRelay.MaxChars))).ShouldBeFalse();
        (await client.PingAsync()).ShouldBe("pong");
    }

    [Fact]
    public async Task OverTheWire_AppPublish_ReachesTheRouter_AndPeerTextReachesTheApp()
    {
        var h = new Harness();
        var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
        await using var server = new NdjsonRpcServer(pipe);
        var relay = new ClipboardRelay(
            Self,
            enabled: true,
            dispatch: (evt, _) =>
            {
                h.Dispatched.Add(evt);
                return ValueTask.CompletedTask;
            },
            notify: (method, payload) => server.NotifyAsync(method, payload),
            hasUserSession: () => server.HasClients,
            hasPeer: () => true,
            new FixedClock(),
            h.Log);
        server.RegisterMethod<bool>(OtakKvmIpcConstants.PublishClipboardTextMethod, relay.HandlePublishRequestAsync);
        server.Start();

        await using var client = await OtakKvmServiceClient.ConnectAsync(TimeSpan.FromSeconds(5), pipeName: pipe);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ClipboardTextReceived += (_, e) => received.TrySetResult(e.Text);

        // App → Service → router. Non-ASCII and line breaks survive JSON.
        const string local = "コピー\r\nline 2 ✓";
        (await client.PublishClipboardTextAsync(local)).ShouldBeTrue();
        h.Dispatched.ShouldHaveSingleItem().ShouldBeOfType<ClipboardTextEvent>().Text.ShouldBe(local);

        // Peer → Service → App. The client's push loop may register after
        // the call returns, so wait until the server sees it.
        for (var i = 0; i < 100 && !server.HasClients; i++)
        {
            await Task.Delay(10);
        }

        relay.TryDeliverRemote(Clip(Secretish)).ShouldBeTrue();
        (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(Secretish);
    }

    [Fact]
    public async Task RemoteImage_IsNotifiedToTheApp_AndOnlyItsSizeIsLogged()
    {
        var h = new Harness();
        var png = PngSample.OfLength();

        h.Create().TryDeliverRemote(PngSample.Event(Peer, png)).ShouldBeTrue();
        await h.NotifySeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var (method, payload) = h.Notified.ShouldHaveSingleItem();
        method.ShouldBe(OtakKvmIpcConstants.ClipboardImageNotification);
        JsonSerializer.SerializeToElement(payload).GetProperty("png").GetBytesFromBase64().ShouldBe(png);
        var received = h.Log.WithId(KvmLogEvents.ClipboardReceived.Id).ShouldHaveSingleItem();
        received.Prop<int>("Bytes").ShouldBe(png.Length);
        received.Prop<MachineId>("Origin").ShouldBe(Peer);
        received.Message.ShouldNotContain(Convert.ToBase64String(png)[..24]);
    }

    [Fact]
    public async Task LocalImage_IsBroadcastFromThisMachine()
    {
        var h = new Harness();
        var png = PngSample.OfLength();

        (await h.Create().PublishLocalAsync(png, CancellationToken.None)).ShouldBeTrue();

        var image = h.Dispatched.ShouldHaveSingleItem().ShouldBeOfType<ClipboardImageEvent>();
        image.Origin.ShouldBe(Self);
        image.Target.ShouldBe(MachineId.None);
        image.TimestampUnixNs.ShouldBe(42);
        image.MimeType.ShouldBe(ClipboardPng.MimeType);
        image.Data.ToArray().ShouldBe(png);
        h.Log.WithId(KvmLogEvents.ClipboardPublished.Id).ShouldHaveSingleItem()
            .Prop<int>("Bytes").ShouldBe(png.Length);
    }

    public static TheoryData<string, bool> ImageRefusals()
    {
        var data = new TheoryData<string, bool>();
        foreach (var reason in new[] { "Disabled", "TooLarge", "TooManyPixels", "NotPng", "NoOneThere" })
        {
            data.Add(reason, true);
            data.Add(reason, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ImageRefusals))]
    public async Task Image_ThatCannotBeShared_IsRefused_InBothDirections(string why, bool inbound)
    {
        var h = new Harness { HasUserSession = why != "NoOneThere", HasPeer = why != "NoOneThere" };
        var relay = h.Create(enabled: why != "Disabled");
        var png = why switch
        {
            "TooLarge" => PngSample.OfLength(ClipboardPng.MaxBytes + 1),
            "TooManyPixels" => PngSample.OfLength(width: (uint)(ClipboardPng.MaxPixels / 1024) + 1, height: 1024),
            "NotPng" => [1, 2, 3, 4],
            _ => PngSample.OfLength(),
        };

        if (inbound)
        {
            relay.TryDeliverRemote(PngSample.Event(Peer, png)).ShouldBeTrue();
        }
        else
        {
            (await relay.PublishLocalAsync(png, CancellationToken.None)).ShouldBeFalse();
        }

        h.Notified.ShouldBeEmpty();
        h.Dispatched.ShouldBeEmpty();
        var dropped = h.Log.WithId(KvmLogEvents.ClipboardDropped.Id).ShouldHaveSingleItem();
        dropped.Prop<string>("Direction").ShouldBe(inbound ? "Inbound" : "Outbound");
        dropped.Prop<string>("Reason").ShouldBe(why switch
        {
            "TooManyPixels" => "TooLarge",
            "NotPng" => "Undecodable",
            "NoOneThere" => inbound ? "NoUserSession" : "NoPeer",
            _ => why,
        });
        dropped.Prop<int>("Size").ShouldBe(png.Length);
    }

    [Fact]
    public void RemoteImage_InAnotherFormat_IsDropped()
    {
        var h = new Harness();

        h.Create().TryDeliverRemote(PngSample.Event(Peer, PngSample.OfLength()) with { MimeType = "image/bmp" }).ShouldBeTrue();

        h.Notified.ShouldBeEmpty();
        h.Log.WithId(KvmLogEvents.ClipboardDropped.Id).ShouldHaveSingleItem().Prop<string>("Reason").ShouldBe("Undecodable");
    }

    [Fact]
    public async Task PublishImageRequest_WithoutBase64_IsRefused()
    {
        var h = new Harness();
        var relay = h.Create();

        (await relay.HandlePublishImageRequestAsync(null, CancellationToken.None)).ShouldBeFalse();
        foreach (var body in new object[] { new { png = 5 }, new { png = "not base64!" }, new { other = "x" } })
        {
            (await relay.HandlePublishImageRequestAsync(JsonSerializer.SerializeToElement(body), CancellationToken.None))
                .ShouldBeFalse();
        }

        h.Dispatched.ShouldBeEmpty();
    }

    // The largest image as base64 is one line of 14 million characters, and
    // the App is disconnected when it does not take a push in time.
    [Fact]
    public async Task OverTheWire_TheLargestImage_PassesBothWays_AndALargerOneIsRefused_OnTheSameConnection()
    {
        var h = new Harness();
        var pipe = $"otak-kvm-test-{Guid.NewGuid():N}";
        // About size, not speed: a second here, but over ten on two starved cores.
        // The push needs that time too, or the server drops the client as stalled
        // and the image never comes.
        var patience = TimeSpan.FromSeconds(60);
        await using var server = new NdjsonRpcServer(pipe, options: new NdjsonRpcServerOptions { NotifyTimeout = patience });
        var relay = h.Create(notify: (method, payload) => server.NotifyAsync(method, payload));
        server.RegisterMethod<bool>(OtakKvmIpcConstants.PublishClipboardImageMethod, relay.HandlePublishImageRequestAsync);
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();
        await using var client = await OtakKvmServiceClient.ConnectAsync(patience, pipeName: pipe, callTimeout: patience);
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ClipboardImageReceived += (_, e) => received.TrySetResult(e.Png);
        var largest = PngSample.AllPlusInBase64(ClipboardPng.MaxBytes);

        (await client.PublishClipboardImageAsync(largest)).ShouldBeTrue();
        h.Dispatched.ShouldHaveSingleItem().ShouldBeOfType<ClipboardImageEvent>()
            .Data.Span.SequenceEqual(largest).ShouldBeTrue();

        relay.TryDeliverRemote(PngSample.Event(Peer, largest)).ShouldBeTrue();
        (await received.Task.WaitAsync(patience)).AsSpan().SequenceEqual(largest).ShouldBeTrue();

        (await client.PublishClipboardImageAsync(PngSample.OfLength(ClipboardPng.MaxBytes + 1))).ShouldBeFalse();
        (await client.PingAsync()).ShouldBe("pong");
    }
}
