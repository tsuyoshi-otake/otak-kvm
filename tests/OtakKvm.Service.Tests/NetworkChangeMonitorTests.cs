using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace OtakKvm.Service.Tests;

/// <summary>
/// <see cref="NetworkChangeMonitor"/>: a burst of network notifications is one
/// 1028 line and at most one wake; <see cref="PowerModeWake"/>: what a
/// suspend / resume does.
/// </summary>
public sealed class NetworkChangeMonitorTests
{
    private static readonly TimeSpan Quiet = NetworkChangeMonitor.DefaultQuietPeriod;

    private readonly ManualTimerClock _clock = new();
    private readonly FakeNetworkChangeSource _source = new();
    private readonly DiagnosticLogCapture<NetworkChangeMonitorTests> _log = new();
    private int _wakes;

    private NetworkChangeMonitor CreateMonitor(Func<int>? wake = null) =>
        new(_source, _clock, _log, wake ?? (() =>
        {
            _wakes++;
            return 2;
        }));

    [Fact]
    public void Burst_OfRapidChanges_IsOneLogLineAndOneWake()
    {
        using var monitor = CreateMonitor();

        for (var i = 0; i < 5; i++)
        {
            _source.Raise(NetworkChangeKind.AddressChanged);
            _clock.Advance(TimeSpan.FromMilliseconds(200));
        }

        // Each change restarts the quiet period: 2.2 s after the first
        // change, but only 1.4 s after the last one, nothing has happened.
        _clock.Advance(Quiet - TimeSpan.FromMilliseconds(300));
        _wakes.ShouldBe(0);
        _log.WithId(1028).ShouldBeEmpty();

        _clock.Advance(TimeSpan.FromMilliseconds(100));
        _wakes.ShouldBe(1);
        var line = _log.WithId(1028).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Information);
        line.Prop<int>("Changes").ShouldBe(5);
        line.Prop<long>("SpanMs").ShouldBe(800);
        line.Prop<string>("Kinds").ShouldBe("AddressChanged");
        line.Prop<bool>("Available").ShouldBeTrue();
        line.Prop<int>("Notified").ShouldBe(2);

        // Nothing is left over to fire later.
        _clock.Advance(TimeSpan.FromMinutes(1));
        _wakes.ShouldBe(1);
        _log.WithId(1028).Count.ShouldBe(1);
    }

    [Fact]
    public void ContinuousFlapping_StillWakesWithinTheMaxDelay()
    {
        using var monitor = CreateMonitor();

        // A change every second never leaves 1.5 s of quiet.
        for (var i = 0; i < 12; i++)
        {
            _source.Raise(NetworkChangeKind.AddressChanged);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        _wakes.ShouldBe(2);
        _clock.Advance(Quiet);
        _wakes.ShouldBe(3);
        _log.WithId(1028).Select(e => e.Prop<int>("Changes")).ShouldBe([5, 5, 2]);
    }

    [Fact]
    public void NoNetwork_IsLoggedButWakesNothing_UntilTheNetworkReturns()
    {
        using var monitor = CreateMonitor();
        _source.IsNetworkAvailable = false;

        _source.Raise(NetworkChangeKind.Unavailable);
        _clock.Advance(Quiet);

        _wakes.ShouldBe(0);
        var offline = _log.WithId(1028).ShouldHaveSingleItem();
        offline.Prop<bool>("Available").ShouldBeFalse();
        offline.Prop<int>("Notified").ShouldBe(0);
        offline.Prop<string>("Kinds").ShouldBe("Unavailable");

        _source.IsNetworkAvailable = true;
        _source.Raise(NetworkChangeKind.Available);
        _clock.Advance(Quiet);

        _wakes.ShouldBe(1);
        var online = _log.WithId(1028)[1];
        online.Prop<bool>("Available").ShouldBeTrue();
        online.Prop<string>("Kinds").ShouldBe("Available");
        online.Prop<int>("Changes").ShouldBe(1);
    }

    [Fact]
    public void Kinds_AreListedOnceEach_InTheOrderTheyFirstArrived()
    {
        using var monitor = CreateMonitor();

        _source.Raise(NetworkChangeKind.Unavailable);
        _source.Raise(NetworkChangeKind.AddressChanged);
        _source.Raise(NetworkChangeKind.Available);
        _source.Raise(NetworkChangeKind.AddressChanged);
        _clock.Advance(Quiet);

        var line = _log.WithId(1028).ShouldHaveSingleItem();
        line.Prop<string>("Kinds").ShouldBe("Unavailable,AddressChanged,Available");
        line.Prop<int>("Changes").ShouldBe(4);
        line.Prop<long>("SpanMs").ShouldBe(0);
    }

    [Fact]
    public void Dispose_DropsThePendingBurst_AndReleasesTheSource()
    {
        var monitor = CreateMonitor();
        _source.Raise(NetworkChangeKind.AddressChanged);

        monitor.Dispose();
        _clock.ArmedTimers.ShouldBe(0);
        _clock.Advance(TimeSpan.FromSeconds(10));
        _source.Raise(NetworkChangeKind.AddressChanged);
        _clock.Advance(TimeSpan.FromSeconds(10));

        _wakes.ShouldBe(0);
        _log.WithId(1028).ShouldBeEmpty();
        _source.Subscribers.ShouldBe(0);
        _source.Disposed.ShouldBeTrue();
        Should.NotThrow(monitor.Dispose);
    }

    [Fact]
    public void Wake_ThatThrows_IsAWarning_AndTheNextBurstStillWakes()
    {
        var calls = 0;
        using var monitor = CreateMonitor(() =>
        {
            if (++calls == 1)
            {
                throw new InvalidOperationException("boom");
            }

            return 1;
        });

        _source.Raise(NetworkChangeKind.AddressChanged);
        _clock.Advance(Quiet);
        _source.Raise(NetworkChangeKind.AddressChanged);
        _clock.Advance(Quiet);

        calls.ShouldBe(2);
        var lines = _log.WithId(1028);
        lines.Count.ShouldBe(2);
        lines[0].Level.ShouldBe(LogLevel.Warning);
        lines[0].Exception.ShouldBeOfType<InvalidOperationException>();
        lines[1].Level.ShouldBe(LogLevel.Information);
        lines[1].Prop<int>("Notified").ShouldBe(1);
    }

    [Fact]
    public void Resume_WakesTheReconnectors()
    {
        var notified = PowerModeWake.Handle(PowerModes.Resume, _log, () =>
        {
            _wakes++;
            return 3;
        });

        notified.ShouldBe(3);
        _wakes.ShouldBe(1);
        var line = _log.WithId(1029).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Information);
        line.Prop<string>("Mode").ShouldBe("Resume");
        line.Prop<int>("Notified").ShouldBe(3);
    }

    [Theory]
    [InlineData(PowerModes.Suspend, LogLevel.Information)]
    [InlineData(PowerModes.StatusChange, LogLevel.Debug)]
    public void OtherPowerModes_AreLoggedWithoutWaking(PowerModes mode, LogLevel level)
    {
        var notified = PowerModeWake.Handle(mode, _log, () =>
        {
            _wakes++;
            return 3;
        });

        notified.ShouldBe(0);
        _wakes.ShouldBe(0);
        var line = _log.WithId(1029).ShouldHaveSingleItem();
        line.Level.ShouldBe(level);
        line.Prop<string>("Mode").ShouldBe(mode.ToString());
        line.Prop<int>("Notified").ShouldBe(0);
    }

    private sealed class FakeNetworkChangeSource : INetworkChangeSource
    {
        private Action<NetworkChangeKind>? _changed;

        public event Action<NetworkChangeKind>? Changed
        {
            add
            {
                _changed += value;
                Subscribers++;
            }

            remove
            {
                _changed -= value;
                Subscribers--;
            }
        }

        public bool IsNetworkAvailable { get; set; } = true;

        public int Subscribers { get; private set; }

        public bool Disposed { get; private set; }

        public void Raise(NetworkChangeKind kind) => _changed?.Invoke(kind);

        public void Dispose() => Disposed = true;
    }
}
