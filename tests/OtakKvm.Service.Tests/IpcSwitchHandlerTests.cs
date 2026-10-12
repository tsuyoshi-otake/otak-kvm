using System.Collections.Immutable;
using System.Text.Json;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.State;
using OtakKvm.Input.Switching;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The <c>switchActiveMachine</c> IPC method moves the input through the
/// switcher and never reports a switch that did not happen (#13).
/// </summary>
public sealed class IpcSwitchHandlerTests
{
    private static readonly MachineId Self = new(0x11111111u);
    private static readonly MachineId Peer = new(0x22222222u);
    private static readonly MachineId Offline = new(0x33333333u);

    private readonly DiagnosticLogCapture<IpcSwitchHandler> _log = new();
    private readonly CursorOwnership _ownership = new(Self);
    private readonly List<MachineId> _live = [Peer];
    private readonly List<MachineFocusEvent> _focusSent = [];
    private readonly MachineSwitcher _switcher;
    private readonly IpcSwitchHandler _handler;

    public IpcSwitchHandlerTests()
    {
        var matrix = new MachineMatrix(4, 1, ImmutableDictionary<(int, int), MachineId>.Empty
            .Add((0, 0), Self).Add((1, 0), Peer).Add((2, 0), Offline));
        _switcher = new MachineSwitcher(
            _ownership,
            () => matrix,
            _focusSent.Add,
            _ => { },
            isReachable: id => _live.Contains(id),
            screenProvider: () => new ScreenConfiguration(0, 0, 1920, 1080),
            setCursorHidden: _ => { });
        _handler = new IpcSwitchHandler(_log);
    }

    private static JsonElement Request(uint machineId) =>
        JsonDocument.Parse($"{{\"machineId\":{machineId}}}").RootElement;

    private string LastResult() => _log.WithId(KvmLogEvents.IpcSwitchRequested.Id)[^1].Prop<string>("Result");

    [Fact]
    public async Task ReachablePeer_GetsTheInput()
    {
        _handler.Bind(_switcher, _ownership, captureEnabled: true);

        var result = await _handler.HandleAsync(Request(Peer.Value), TestContext.Current.CancellationToken);

        result.ShouldBeTrue();
        _ownership.ActiveMachine.ShouldBe(Peer);
        _focusSent.ShouldHaveSingleItem().Target.ShouldBe(Peer);
        LastResult().ShouldBe("Switched");
        _log.WithId(KvmLogEvents.IpcSwitchRequested.Id)[^1].Prop<MachineId>("Target").ShouldBe(Peer);
    }

    [Fact]
    public async Task PeerWithoutLiveSession_IsRefused_AndTheInputStays()
    {
        _handler.Bind(_switcher, _ownership, captureEnabled: true);

        var result = await _handler.HandleAsync(Request(Offline.Value), TestContext.Current.CancellationToken);

        result.ShouldBeFalse();
        _ownership.ActiveMachine.ShouldBe(Self);
        _focusSent.ShouldBeEmpty();
        LastResult().ShouldBe("Refused");
    }

    [Fact]
    public async Task Zero_BringsTheInputBackToThisPc()
    {
        _handler.Bind(_switcher, _ownership, captureEnabled: true);
        (await _handler.HandleAsync(Request(Peer.Value), TestContext.Current.CancellationToken)).ShouldBeTrue();

        var result = await _handler.HandleAsync(Request(0), TestContext.Current.CancellationToken);

        result.ShouldBeTrue();
        _ownership.ActiveMachine.ShouldBe(Self);
        LastResult().ShouldBe("Switched");
        _log.WithId(KvmLogEvents.IpcSwitchRequested.Id)[^1].Prop<MachineId>("Target").ShouldBe(Self);
    }

    [Fact]
    public async Task TargetThatAlreadyHasTheInput_ReportsTrueWithoutSwitching()
    {
        _handler.Bind(_switcher, _ownership, captureEnabled: true);

        var result = await _handler.HandleAsync(Request(Self.Value), TestContext.Current.CancellationToken);

        result.ShouldBeTrue();
        _ownership.ActiveMachine.ShouldBe(Self);
        LastResult().ShouldBe("AlreadyActive");
    }

    [Fact]
    public async Task SwitchThatRacesAnotherSwitchToTheSameTarget_ReportsTrue()
    {
        // Another trigger (hotkey, edge) makes the peer the owner while the
        // switcher is checking it; the switcher then reports a no-op.
        var raced = new MachineSwitcher(
            _ownership,
            () => MachineMatrix.Empty(4, 1),
            isReachable: id =>
            {
                _ownership.SwitchTo(id);
                return true;
            },
            screenProvider: () => new ScreenConfiguration(0, 0, 1920, 1080),
            setCursorHidden: _ => { });
        _handler.Bind(raced, _ownership, captureEnabled: true);

        var result = await _handler.HandleAsync(Request(Peer.Value), TestContext.Current.CancellationToken);

        result.ShouldBeTrue();
        _ownership.ActiveMachine.ShouldBe(Peer);
        LastResult().ShouldBe("AlreadyActive");
    }

    [Fact]
    public async Task BeforeBind_TheRequestFails_AndNothingMoves()
    {
        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => _handler.HandleAsync(Request(Peer.Value), TestContext.Current.CancellationToken));

        error.Message.ShouldContain("starting");
        _ownership.ActiveMachine.ShouldBe(Self);
        LastResult().ShouldBe("NotReady");
    }

    [Fact]
    public async Task CaptureOff_TheRequestFails_AndNothingMoves()
    {
        _handler.Bind(_switcher, _ownership, captureEnabled: false);

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => _handler.HandleAsync(Request(Peer.Value), TestContext.Current.CancellationToken));

        error.Message.ShouldContain("CaptureInput");
        _ownership.ActiveMachine.ShouldBe(Self);
        _focusSent.ShouldBeEmpty();
        LastResult().ShouldBe("CaptureOff");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"machineId\":\"2\"}")]
    [InlineData("{\"machineId\":-1}")]
    [InlineData("[2]")]
    public async Task RequestWithoutANumericMachineId_IsRejected(string? json)
    {
        _handler.Bind(_switcher, _ownership, captureEnabled: true);
        JsonElement? parameters = json is null ? null : JsonDocument.Parse(json).RootElement;

        await Should.ThrowAsync<ArgumentException>(
            () => _handler.HandleAsync(parameters, TestContext.Current.CancellationToken));

        _ownership.ActiveMachine.ShouldBe(Self);
        LastResult().ShouldBe("InvalidRequest");
    }
}
