using OtakKvm.TestSupport;

namespace OtakKvm.Core.Tests;

/// <summary>
/// Clipboard content that went around between machines is told apart from
/// content that was copied again.
/// </summary>
public sealed class ClipboardLoopGuardTests
{
    private static readonly MachineId A = new(0xA);
    private static readonly MachineId B = new(0xB);
    private readonly ManualTime _time = new();

    private sealed class ManualTime : TimeProvider
    {
        private long _now = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now;

        public void Advance(TimeSpan by) => _now += by.Ticks;
    }

    private static ClipboardTextEvent Text(string text, long timestamp = 0) => new()
    {
        Origin = A,
        Target = MachineId.None,
        TimestampUnixNs = timestamp,
        Text = text,
    };

    private static ClipboardImageEvent Image(byte seed) => PngSample.Event(A, PngSample.OfLength(seed: seed));

    [Fact]
    public void SameContentThroughAnotherPeer_WentAround()
    {
        var guard = new ClipboardLoopGuard(_time);

        guard.Record(A, Text("x")).ShouldBeTrue();
        guard.Record(B, Text("x", timestamp: 5)).ShouldBeFalse();
        guard.Record(A, Image(1)).ShouldBeTrue();
        guard.Record(B, Image(1)).ShouldBeFalse();
    }

    [Fact]
    public void SameContentFromTheSamePeer_WasCopiedAgain()
    {
        var guard = new ClipboardLoopGuard(_time);

        guard.Record(A, Text("x")).ShouldBeTrue();
        guard.Record(A, Text("x")).ShouldBeTrue();
        guard.Record(B, Text("y")).ShouldBeTrue();
        guard.Record(A, Image(1)).ShouldBeTrue();
        guard.Record(B, Image(2)).ShouldBeTrue();
    }

    // Two copies in a row go around together, so the older one is recognised too.
    [Fact]
    public void OlderContent_IsStillRecognised_AfterNewerContent()
    {
        var guard = new ClipboardLoopGuard(_time);
        guard.Record(A, Text("first"));
        guard.Record(A, Text("second"));

        guard.Record(B, Text("first")).ShouldBeFalse();
        guard.Record(B, Text("second")).ShouldBeFalse();
    }

    [Fact]
    public void AfterItsWindow_TheSameContentIsNewAgain()
    {
        var guard = new ClipboardLoopGuard(_time);
        guard.Record(A, Text("x"));
        guard.Record(A, Image(1));

        _time.Advance(ClipboardLoopGuard.TextWindow + TimeSpan.FromSeconds(1));
        guard.Record(B, Text("x")).ShouldBeTrue();
        guard.Record(B, Image(1)).ShouldBeFalse();

        _time.Advance(ClipboardLoopGuard.ImageWindow);
        guard.Record(B, Image(1)).ShouldBeTrue();
    }

    [Fact]
    public void OnlyTheNewestContentIsKept_AndOtherEventsAlwaysPass()
    {
        var guard = new ClipboardLoopGuard(_time);
        for (var i = 0; i <= ClipboardLoopGuard.Capacity; i++)
        {
            guard.Record(A, Text($"{i}")).ShouldBeTrue();
        }

        guard.Record(B, Text("1")).ShouldBeFalse();
        guard.Record(B, Text("0")).ShouldBeTrue();
        var heartbeat = new PeerHeartbeatEvent { Origin = A, Target = MachineId.None, TimestampUnixNs = 0 };
        guard.Record(A, heartbeat).ShouldBeTrue();
        guard.Record(B, heartbeat).ShouldBeTrue();
    }
}
