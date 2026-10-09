namespace OtakKvm.Service.SessionAgent;

/// <summary>
/// How long the launcher waits before starting the session agent again after
/// it exited on its own or could not be started: exponential from
/// <see cref="BaseDelay"/> up to <see cref="MaxDelay"/> with ±20% jitter, and
/// back to the base once an agent has run for <see cref="HealthyRun"/>. A
/// crash loop therefore settles at one attempt per ~30 s instead of spinning.
/// </summary>
public sealed class AgentRestartPolicy
{
    private readonly Random _random;
    private int _failures;

    public AgentRestartPolicy(Random? random = null) => _random = random ?? Random.Shared;

    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan HealthyRun { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Consecutive failures counted so far (after the latest <see cref="NextDelay"/>).</summary>
    public int Failures => _failures;

    /// <param name="ranFor">How long the agent ran; zero when it never started.</param>
    public TimeSpan NextDelay(TimeSpan ranFor)
    {
        if (ranFor >= HealthyRun)
        {
            _failures = 0;
        }

        _failures = Math.Min(_failures + 1, 30);
        var exponential = BaseDelay.TotalMilliseconds * Math.Pow(2, _failures - 1);
        var capped = Math.Min(exponential, MaxDelay.TotalMilliseconds);
        var jitter = 0.8 + (_random.NextDouble() * 0.4);
        return TimeSpan.FromMilliseconds(capped * jitter);
    }

    /// <summary>A deliberate stop (session change) is not a failure.</summary>
    public void Reset() => _failures = 0;
}
