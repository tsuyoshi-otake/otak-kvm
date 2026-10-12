using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Core.Tests;

/// <summary>
/// The connection status record (#14): what a link's dialler reports turns
/// into Phase, LastError, Since, LastSuccess, NextRetryAt and Attempts, and
/// subscribers hear about a link going up or down or failing differently,
/// not about every retry.
/// </summary>
public sealed class ConnectionStatusRegistryTests
{
    private static readonly DateTimeOffset T0 = DiagnosticManualClock.Start;

    private readonly DiagnosticManualClock _clock = new();
    private readonly ConnectionStatusRegistry _registry;

    public ConnectionStatusRegistryTests()
    {
        _registry = new ConnectionStatusRegistry(_clock);
    }

    private LinkStatus Only => _registry.Links.ShouldHaveSingleItem();

    [Fact]
    public void ANewLink_IsNotUp_AndIsDownSinceItWasRegistered()
    {
        _registry.Register("peer-pc", "Legacy");

        var link = Only;
        link.Target.ShouldBe("peer-pc");
        link.Transport.ShouldBe("Legacy");
        link.Phase.ShouldBe(LinkPhase.Resolving);
        link.IsUp.ShouldBeFalse();
        link.LastError.ShouldBeNull();
        link.Since.ShouldBe(T0);
        link.LastSuccess.ShouldBeNull();
        link.NextRetryAt.ShouldBeNull();
        link.Attempts.ShouldBe(0);
    }

    [Fact]
    public void AFailedRound_ShowsBackoff_TheReason_AndKeepsTheOutageStart()
    {
        // The 10-hour outage of #14: every round fails name resolution.
        var sink = _registry.Register("peer-pc", "Legacy");

        _clock.Advance(TimeSpan.FromSeconds(5));
        sink.Resolving();
        sink.Failed(LinkErrorKind.NameResolution, "No such host is known.");
        sink.BackingOff(TimeSpan.FromSeconds(30));

        var link = Only;
        link.Phase.ShouldBe(LinkPhase.Backoff);
        link.LastError.ShouldBe(new LinkError(LinkErrorKind.NameResolution, "No such host is known."));
        link.Since.ShouldBe(T0);
        link.NextRetryAt.ShouldBe(T0 + TimeSpan.FromSeconds(35));
        link.Attempts.ShouldBe(1);

        _clock.Advance(TimeSpan.FromHours(10));
        sink.Resolving();
        Only.NextRetryAt.ShouldBeNull();   // retrying now, not waiting
        sink.Failed(LinkErrorKind.NameResolution, "No such host is known.");
        sink.BackingOff(TimeSpan.FromSeconds(30));

        link = Only;
        link.Since.ShouldBe(T0);
        link.Attempts.ShouldBe(2);
        link.NextRetryAt.ShouldBe(T0 + TimeSpan.FromHours(10) + TimeSpan.FromSeconds(35));
    }

    [Fact]
    public void TheAttemptPhases_MoveThePhase_ButKeepTheReasonAndTheOutageStart()
    {
        var sink = _registry.Register("peer-pc", "Legacy");
        sink.Failed(LinkErrorKind.Timeout, "timed out");
        sink.BackingOff(TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromSeconds(1));

        sink.Resolving();
        Only.Phase.ShouldBe(LinkPhase.Resolving);
        sink.Connecting();
        Only.Phase.ShouldBe(LinkPhase.Connecting);
        sink.Handshaking();

        var link = Only;
        link.Phase.ShouldBe(LinkPhase.Handshaking);
        link.LastError!.Kind.ShouldBe(LinkErrorKind.Timeout);
        link.Since.ShouldBe(T0);
        link.Attempts.ShouldBe(1);
        link.NextRetryAt.ShouldBeNull();
    }

    [Fact]
    public void Connecting_ClearsTheReason_AndStartsTheUptime()
    {
        var sink = _registry.Register("peer-pc", "Legacy");
        sink.Failed(LinkErrorKind.Refused, "refused");
        sink.BackingOff(TimeSpan.FromSeconds(2));
        _clock.Advance(TimeSpan.FromMinutes(3));

        sink.Connecting();
        sink.Handshaking();
        sink.Connected();

        var link = Only;
        link.Phase.ShouldBe(LinkPhase.Up);
        link.IsUp.ShouldBeTrue();
        link.LastError.ShouldBeNull();
        link.Since.ShouldBe(T0 + TimeSpan.FromMinutes(3));
        link.LastSuccess.ShouldBe(T0 + TimeSpan.FromMinutes(3));
        link.NextRetryAt.ShouldBeNull();
        link.Attempts.ShouldBe(0);
    }

    [Fact]
    public void ADrop_StartsTheOutageThen_AndKeepsTheLastSuccess()
    {
        var sink = _registry.Register("peer-pc", "Legacy");
        sink.Connected();
        _clock.Advance(TimeSpan.FromHours(2));

        sink.Dropped("Session");
        sink.BackingOff(TimeSpan.FromSeconds(1));

        var link = Only;
        link.Phase.ShouldBe(LinkPhase.Backoff);
        link.LastError.ShouldBe(new LinkError(LinkErrorKind.Dropped, "Session"));
        link.Since.ShouldBe(T0 + TimeSpan.FromHours(2));
        link.LastSuccess.ShouldBe(T0);
        link.Attempts.ShouldBe(0);
        link.NextRetryAt.ShouldBe(T0 + TimeSpan.FromHours(2) + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ASessionRefusedRightAfterItCameUp_IsAFailedAttempt_NotUp()
    {
        // The bridge rejected the session: the dialler reports Failed
        // straight after Connected.
        var sink = _registry.Register("peer-pc", "Legacy");
        sink.Connected();
        _clock.Advance(TimeSpan.FromMilliseconds(5));

        sink.Failed(LinkErrorKind.Other, "rejected");

        var link = Only;
        link.IsUp.ShouldBeFalse();
        link.Phase.ShouldBe(LinkPhase.Backoff);
        link.Since.ShouldBe(T0 + TimeSpan.FromMilliseconds(5));
        link.LastSuccess.ShouldBe(T0);
        link.Attempts.ShouldBe(1);
    }

    [Fact]
    public void ANewAttemptWhileStillMarkedUp_CountsTheLinkAsDownFromThen()
    {
        var sink = _registry.Register("peer-pc", "Legacy");
        sink.Connected();
        _clock.Advance(TimeSpan.FromSeconds(9));

        sink.Resolving();

        Only.IsUp.ShouldBeFalse();
        Only.Since.ShouldBe(T0 + TimeSpan.FromSeconds(9));
    }

    [Fact]
    public void Changed_FiresForUpDownAndANewReason_NotForEveryRetry()
    {
        var changes = 0;
        _registry.Changed += () => changes++;
        var sink = _registry.Register("peer-pc", "Legacy");
        changes.ShouldBe(0);

        void FailRound(LinkErrorKind kind)
        {
            sink.Resolving();
            sink.Connecting();
            sink.Failed(kind, kind.ToString());
            sink.BackingOff(TimeSpan.FromSeconds(1));
        }

        FailRound(LinkErrorKind.Timeout);
        changes.ShouldBe(1);           // no reason -> Timeout
        FailRound(LinkErrorKind.Timeout);
        FailRound(LinkErrorKind.Timeout);
        changes.ShouldBe(1);           // same reason: silent
        FailRound(LinkErrorKind.NameResolution);
        changes.ShouldBe(2);           // a different reason

        sink.Connecting();
        sink.Handshaking();
        sink.Connected();
        changes.ShouldBe(3);           // up
        sink.Dropped("Session");
        changes.ShouldBe(4);           // down
        sink.BackingOff(TimeSpan.FromSeconds(1));
        changes.ShouldBe(4);
    }

    [Fact]
    public void ASubscriberThatThrows_IsLogged_AndTheOthersAndTheWriterCarryOn()
    {
        var log = new DiagnosticLogCapture<ConnectionStatusRegistry>();
        var registry = new ConnectionStatusRegistry(_clock, log);
        var heard = 0;
        registry.Changed += () => throw new InvalidOperationException("subscriber failed");
        registry.Changed += () => heard++;
        var sink = registry.Register("peer-pc", "Legacy");

        Should.NotThrow(() => sink.Connected());

        heard.ShouldBe(1);
        registry.Links.ShouldHaveSingleItem().IsUp.ShouldBeTrue();
        var entry = log.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Exception.ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public void Listeners_AreRecordedByName_AndAFailureKeepsItsWinsockCode()
    {
        var changes = 0;
        _registry.Changed += () => changes++;

        _registry.ListenerStarted("Native", "[::]:15201");
        _registry.ListenerFailed("Legacy", "[::]:15101", 10048, "Only one usage of each socket address is normally permitted.");

        _registry.Listeners.ShouldBe(
        [
            new ListenerStatus("Native", "[::]:15201", true, null, null),
            new ListenerStatus("Legacy", "[::]:15101", false, 10048, "Only one usage of each socket address is normally permitted."),
        ]);
        changes.ShouldBe(2);

        // The same report again is no change; a later success replaces the failure.
        _registry.ListenerFailed("Legacy", "[::]:15101", 10048, "Only one usage of each socket address is normally permitted.");
        changes.ShouldBe(2);
        _registry.ListenerStarted("Legacy", "[::]:15101");
        changes.ShouldBe(3);
        _registry.Listeners.Count.ShouldBe(2);
        _registry.Listeners[1].Up.ShouldBeTrue();
    }

    [Fact]
    public void Snapshots_DoNotChangeAfterwards()
    {
        var sink = _registry.Register("peer-pc", "Legacy");
        var before = _registry.Links;

        sink.Connected();
        _registry.Register("laptop", "Legacy");

        before.ShouldHaveSingleItem().IsUp.ShouldBeFalse();
        _registry.Links.Select(l => l.Target).ShouldBe(["peer-pc", "laptop"]);
    }

    [Fact]
    public async Task ConcurrentDiallers_EachEndInTheirOwnLastState()
    {
        var sinks = Enumerable.Range(0, 8).Select(i => _registry.Register($"pc{i}", "Legacy")).ToArray();

        await Task.WhenAll(sinks.Select((sink, i) => Task.Run(() =>
        {
            for (var round = 0; round < 500; round++)
            {
                sink.Resolving();
                sink.Failed(LinkErrorKind.Timeout, "timed out");
                sink.BackingOff(TimeSpan.FromSeconds(1));
            }

            if (i % 2 == 0)
            {
                sink.Connected();
            }
        }, TestContext.Current.CancellationToken)));

        var links = _registry.Links;
        links.Count.ShouldBe(8);
        for (var i = 0; i < 8; i++)
        {
            links[i].IsUp.ShouldBe(i % 2 == 0);
            links[i].Attempts.ShouldBe(i % 2 == 0 ? 0 : 500);
        }
    }

    [Fact]
    public void Register_RefusesAnEmptyTargetOrTransport()
    {
        Should.Throw<ArgumentException>(() => _registry.Register(" ", "Legacy"));
        Should.Throw<ArgumentException>(() => _registry.Register("peer-pc", ""));
        _registry.Links.ShouldBeEmpty();
    }

    [Fact]
    public void Unregister_RemovesOnlyThatLink_AndLaterWritesThroughItChangeNothing()
    {
        var kept = _registry.Register("peer-a", "Native");
        var removed = _registry.Register("peer-b", "Native");
        var changes = 0;
        _registry.Changed += () => changes++;

        _registry.Unregister(removed).ShouldBeTrue();

        changes.ShouldBe(1, "the link list changed");
        Only.Target.ShouldBe("peer-a");

        removed.Connected();
        removed.Failed(LinkErrorKind.Refused, "late write from a stopped dialler");
        changes.ShouldBe(1, "a stopped dialler's writes are not heard");
        Only.Target.ShouldBe("peer-a");
        Only.IsUp.ShouldBeFalse();

        _registry.Unregister(removed).ShouldBeFalse("already gone");
        changes.ShouldBe(1);

        kept.Connected();
        Only.IsUp.ShouldBeTrue();
        changes.ShouldBe(2);
    }

    [Fact]
    public void Unregister_OfASinkFromElsewhere_IsFalse()
    {
        _registry.Register("peer-a", "Native");
        var foreign = new ConnectionStatusRegistry(_clock).Register("peer-a", "Native");

        _registry.Unregister(foreign).ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => _registry.Unregister(null!));
        Only.Target.ShouldBe("peer-a");
    }
}
