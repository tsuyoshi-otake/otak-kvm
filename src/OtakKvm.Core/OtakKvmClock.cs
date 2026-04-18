namespace OtakKvm.Core;

/// <summary>
/// Small shim around a monotonic clock so tests can pin the timestamp on
/// generated events.
/// </summary>
public interface IOtakKvmClock
{
    long UnixNanosNow();
}

public sealed class SystemClock : IOtakKvmClock
{
    public long UnixNanosNow() =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
}
