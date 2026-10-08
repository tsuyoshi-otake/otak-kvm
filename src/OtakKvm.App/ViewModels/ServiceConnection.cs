using OtakKvm.Ipc;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// How the App reaches the Service: which pipe and how long to wait for it.
/// ViewModels open one short-lived connection per operation through
/// <see cref="ConnectAsync"/>. A missing Service surfaces as
/// <see cref="ServiceUnavailableException"/> after <see cref="ConnectTimeout"/>,
/// a hung one as <see cref="TimeoutException"/> after the client's per-call
/// bound; <see cref="FriendlyError"/> turns both into user text.
/// </summary>
public static class ServiceConnection
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    private static readonly AsyncLocal<string?> PipeOverride = new();

    public static Task<OtakKvmServiceClient> ConnectAsync(CancellationToken ct = default) =>
        OtakKvmServiceClient.ConnectAsync(ConnectTimeout, ct, PipeOverride.Value);

    /// <summary>Test seam: connections opened on this async flow use <paramref name="pipeName"/>.</summary>
    internal static IDisposable UsePipe(string pipeName)
    {
        var previous = PipeOverride.Value;
        PipeOverride.Value = pipeName;
        return new Restore(() => PipeOverride.Value = previous);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
