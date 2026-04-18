using System.Net.NetworkInformation;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Input;

namespace OtakKvm.Service;

/// <summary>
/// Background worker that composes the service-side moving parts:
/// resolves the self machine id, starts the Input HAL (optional in dev),
/// and holds them open until the host shuts down. Transports and bridge
/// wiring will land in later milestones.
/// </summary>
/// <remarks>
/// Input capture is off by default because a long-running capture in a
/// console dev-run would swallow every keystroke the developer types into
/// the host shell. Set <c>OTAKKVM_CAPTURE_INPUT=1</c> (or pass <c>true</c>
/// via the host config) to exercise the hooks end-to-end.
/// </remarks>
internal sealed class KvmWorker(
    ILogger<KvmWorker> logger,
    PacketRouter router) : BackgroundService
{
    private const string EnableCaptureEnv = "OTAKKVM_CAPTURE_INPUT";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("otak-kvm service starting (self={SelfId})", router.SelfId);
        router.SelfId = ResolveSelfId();
        logger.LogInformation("self machine id resolved: {SelfId}", router.SelfId);

        var captureEnabled = string.Equals(
            Environment.GetEnvironmentVariable(EnableCaptureEnv), "1", StringComparison.Ordinal);

        using var engine = new InputEngine(logger);
        Task? drain = null;
        if (captureEnabled)
        {
            engine.Start(router.SelfId);
            drain = Task.Run(() => DrainCapturedAsync(engine, stoppingToken), CancellationToken.None);
            logger.LogInformation("Input capture enabled (mouse + keyboard hooks installed).");
        }
        else
        {
            logger.LogInformation(
                "Input capture disabled; set {Var}=1 to enable WH_MOUSE_LL / WH_KEYBOARD_LL.",
                EnableCaptureEnv);
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }

        if (drain is not null)
        {
            try
            {
                await drain.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
    }

    private async Task DrainCapturedAsync(InputEngine engine, CancellationToken ct)
    {
        var mouseMoves = 0;
        var buttons = 0;
        var keys = 0;
        using var reportTimer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        var reportTask = Task.Run(async () =>
        {
            try
            {
                while (await reportTimer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    if (mouseMoves + buttons + keys > 0)
                    {
                        logger.LogInformation(
                            "input stats (last 5s): moves={Moves} buttons={Buttons} keys={Keys}",
                            mouseMoves, buttons, keys);
                        Interlocked.Exchange(ref mouseMoves, 0);
                        Interlocked.Exchange(ref buttons, 0);
                        Interlocked.Exchange(ref keys, 0);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            await foreach (var evt in engine.Captured.ReadAllAsync(ct).ConfigureAwait(false))
            {
                switch (evt)
                {
                    case MouseMoveEvent: Interlocked.Increment(ref mouseMoves); break;
                    case MouseButtonEvent: Interlocked.Increment(ref buttons); break;
                    case KeyEvent: Interlocked.Increment(ref keys); break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }

        await reportTask.ConfigureAwait(false);
    }

    private static MachineId ResolveSelfId()
    {
        var mac = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Select(n => n.GetPhysicalAddress())
            .FirstOrDefault() ?? PhysicalAddress.None;
        return MachineId.FromMachine(Environment.MachineName, mac);
    }
}
