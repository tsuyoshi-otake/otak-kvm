using System.Text.Json;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The Service half of clipboard sharing: peer text goes to the App as an
/// IPC notification, App text goes to the router as a broadcast, and the
/// content never reaches the log.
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
}
