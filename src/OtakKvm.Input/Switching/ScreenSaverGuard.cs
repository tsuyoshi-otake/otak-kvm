using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;

namespace OtakKvm.Input.Switching;

/// <summary>
/// Keeps idle peers awake by broadcasting a tiny periodic "nudge" mouse
/// event while we are the active input owner. Mirrors MWB's
/// <c>Common.cs:548</c> "Block Screen Saver on other machines".
/// </summary>
/// <remarks>
/// The nudge is a zero-delta relative <see cref="MouseMoveEvent"/>. The
/// receiver's <see cref="Injection.InputInjector"/> still fires a
/// <c>SendInput</c> call, which Windows treats as activity and
/// defers screensaver / auto-lock without actually moving the cursor
/// a visible amount.
/// </remarks>
public sealed class ScreenSaverGuard : IAsyncDisposable
{
    public static readonly TimeSpan NudgeInterval = TimeSpan.FromSeconds(30);

    private readonly Func<MouseMoveEvent, Task> _send;
    private readonly State.CursorOwnership _ownership;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public ScreenSaverGuard(
        State.CursorOwnership ownership,
        Func<MouseMoveEvent, Task> send,
        ILogger? logger = null)
    {
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _logger = logger ?? NullLogger.Instance;
    }

    public void Start()
    {
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(NudgeInterval, ct).ConfigureAwait(false);
                if (!_ownership.IsLocal)
                {
                    // Only nudge peers while we are the source of truth.
                    continue;
                }

                var evt = new MouseMoveEvent
                {
                    Origin = _ownership.Self,
                    Target = MachineId.None,
                    TimestampUnixNs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
                    DeltaX = 0,
                    DeltaY = 0,
                    Absolute = false,
                    VirtualX = 0,
                    VirtualY = 0,
                };
                try
                {
                    await _send(evt).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogTrace(ex, "ScreenSaverGuard nudge failed");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _cts.Dispose();
    }
}
