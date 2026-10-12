using OtakKvm.Core.Diagnostics;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

/// <summary>
/// The connection status reaches the App (#14): <c>getState</c> carries the
/// links, the listeners and the agent process, and the Service pushes
/// <c>linkChanged</c> so the tray does not wait for its next poll.
/// </summary>
public class ConnectionStatusIpcTests
{
    private static readonly DateTimeOffset Since = new(2026, 10, 11, 22, 39, 0, TimeSpan.Zero);

    private static string UniquePipeName() => $"otak-kvm-test-{Guid.NewGuid():N}";

    [Fact]
    public async Task GetState_CarriesLinksListenersAndTheAgentProcess()
    {
        LinkSnapshot[] links =
        [
            new("peer-pc", "Legacy", "Backoff", new LinkErrorSnapshot("NameResolution", "No such host is known."),
                Since, LastSuccess: null, NextRetryAt: Since.AddSeconds(30), Attempts: 12),
            new("desk", "Legacy", "Up", null, Since.AddMinutes(1), LastSuccess: Since.AddMinutes(1), NextRetryAt: null, Attempts: 0),
        ];
        ListenerSnapshot[] listeners =
        [
            new("Native", "[::]:15201", Up: true, ErrorCode: null, Error: null),
            new("Legacy", "[::]:15101", Up: false, ErrorCode: 10048, Error: "address in use"),
        ];
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<ServiceStatusSnapshot>("getState", (_, _) =>
            Task.FromResult(new ServiceStatusSnapshot(
                SelfId: 0xFEEDBEEFu,
                SelfName: "TEST-HOST",
                NativeEndpoint: "[::]:15201",
                LegacyEndpoint: "[::]:15101",
                MdnsInstance: "TEST-HOST-FEEDBEEF",
                CaptureEnabled: true,
                Peers: [],
                Links: links,
                Listeners: listeners,
                AgentStartedAt: Since.AddHours(-1),
                AgentProcessId: 4242)));
        server.Start();

        await using var client = await OtakKvmServiceClient.ConnectAsync(
            connectTimeout: TimeSpan.FromSeconds(5), pipeName: pipeName);
        var snapshot = await client.GetStateAsync(TestContext.Current.CancellationToken);

        snapshot.Links.ShouldNotBeNull().ShouldBe(links);
        snapshot.Listeners.ShouldNotBeNull().ShouldBe(listeners);
        snapshot.AgentStartedAt.ShouldBe(Since.AddHours(-1));
        snapshot.AgentProcessId.ShouldBe(4242);
    }

    [Fact]
    public void Snapshots_CarryTheRegistryStatus_WithEnumsAsText()
    {
        // Enums travel as text so an App older than the Service still reads
        // a kind it does not know (it shows a plain failure).
        var registry = new ConnectionStatusRegistry();
        registry.Register("peer-pc", "Legacy").Failed(LinkErrorKind.Handshake, "bad code");
        registry.ListenerFailed("LegacyClipboard", "[::]:15100", 10013, "access denied");
        var status = registry.Links[0];

        LinkSnapshot.From(status).ShouldBe(new LinkSnapshot(
            "peer-pc", "Legacy", "Backoff", new LinkErrorSnapshot("Handshake", "bad code"),
            status.Since, status.LastSuccess, status.NextRetryAt, status.Attempts));
        ListenerSnapshot.From(registry.Listeners[0]).ShouldBe(
            new ListenerSnapshot("LegacyClipboard", "[::]:15100", false, 10013, "access denied"));
    }

    [Fact]
    public async Task AnOlderService_LeavesTheNewFieldsNull()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<ServiceStatusSnapshot>("getState", (_, _) =>
            Task.FromResult(new ServiceStatusSnapshot(1u, "OLD", "", "", "", true, [])));
        server.Start();

        await using var client = await OtakKvmServiceClient.ConnectAsync(
            connectTimeout: TimeSpan.FromSeconds(5), pipeName: pipeName);
        var snapshot = await client.GetStateAsync(TestContext.Current.CancellationToken);

        snapshot.Links.ShouldBeNull();
        snapshot.Listeners.ShouldBeNull();
        snapshot.AgentStartedAt.ShouldBeNull();
        snapshot.AgentProcessId.ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LinkChanged_IsRaised_WithOrWithoutParams(bool withParams)
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();

        await using var client = await OtakKvmServiceClient.ConnectAsync(
            connectTimeout: TimeSpan.FromSeconds(5), pipeName: pipeName);
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.LinkChanged += (_, _) => raised.TrySetResult();

        await client.PingAsync(TestContext.Current.CancellationToken);   // the server knows the client now
        await server.NotifyAsync(
            OtakKvmIpcConstants.LinkChangedNotification, withParams ? new { } : null, TestContext.Current.CancellationToken);

        await raised.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LinkChanged_IsNotRaised_ForAnotherNotification()
    {
        var pipeName = UniquePipeName();
        await using var server = new NdjsonRpcServer(pipeName);
        server.RegisterMethod<string>("ping", (_, _) => Task.FromResult("pong"));
        server.Start();

        await using var client = await OtakKvmServiceClient.ConnectAsync(
            connectTimeout: TimeSpan.FromSeconds(5), pipeName: pipeName);
        var linkChanged = 0;
        client.LinkChanged += (_, _) => Interlocked.Increment(ref linkChanged);
        var hotkey = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HotkeyFired += (_, _) => hotkey.TrySetResult();

        await client.PingAsync(TestContext.Current.CancellationToken);
        await server.NotifyAsync("hotkeyFired", new { action = "ShowSettings" }, TestContext.Current.CancellationToken);

        // Notifications are read in order; once the hotkey arrived, a stray
        // linkChanged for it would already have been raised.
        await hotkey.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Volatile.Read(ref linkChanged).ShouldBe(0);
    }
}
