using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.State;
using OtakKvm.Input.Switching;

namespace OtakKvm.Service;

/// <summary>
/// The <c>switchActiveMachine</c> IPC method: move the input to a machine
/// (<c>machineId</c> 0 = this PC) through the <see cref="MachineSwitcher"/>.
/// </summary>
/// <remarks>
/// <para>The IPC server starts before the switcher exists, so the switcher
/// is bound later (<see cref="Bind"/>). The result is never a silent
/// success (#13):</para>
/// <list type="bullet">
/// <item><description><see langword="true"/>: the target has the input
/// (switched now, or already had it);</description></item>
/// <item><description><see langword="false"/>: the switcher refused, e.g.
/// the peer has no live session;</description></item>
/// <item><description>an error (the handler throws, the client sees the
/// message): the switcher is not bound yet, input capture is off, or the
/// request has no valid <c>machineId</c>.</description></item>
/// </list>
/// <para>Every request is logged as <see cref="KvmLogEvents.IpcSwitchRequested"/>
/// with its outcome. Who may call it is the pipe's rule
/// (<c>PipeAccess</c>), the same as for the other control methods.</para>
/// </remarks>
internal sealed class IpcSwitchHandler
{
    private readonly ILogger _logger;
    private volatile Binding? _binding;

    public IpcSwitchHandler(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Start serving requests. <paramref name="captureEnabled"/> false makes
    /// every request an error: without the hooks nothing would follow the
    /// input to the peer.
    /// </summary>
    public void Bind(MachineSwitcher switcher, CursorOwnership ownership, bool captureEnabled)
    {
        ArgumentNullException.ThrowIfNull(switcher);
        ArgumentNullException.ThrowIfNull(ownership);
        _binding = new Binding(switcher, ownership, captureEnabled);
    }

    public Task<bool> HandleAsync(JsonElement? parameters, CancellationToken ct)
    {
        var requested = ReadMachineId(parameters);
        var binding = _binding;
        if (binding is null)
        {
            Log(requested, "NotReady");
            throw new InvalidOperationException("The service is still starting; try the switch again shortly.");
        }

        if (!binding.CaptureEnabled)
        {
            Log(requested, "CaptureOff");
            throw new InvalidOperationException(
                "Input capture is off (OtakKvm:CaptureInput=false), so the input cannot be moved.");
        }

        var target = requested == MachineId.None ? binding.Ownership.Self : requested;
        if (binding.Ownership.ActiveMachine == target)
        {
            Log(target, "AlreadyActive");
            return Task.FromResult(true);
        }

        // A concurrent switch (hotkey, edge) may have made the target the
        // owner in between; the switcher then reports a no-op.
        var switched = binding.Switcher.SwitchToMachine(target, SwitchTrigger.Api);
        var hasInput = switched || binding.Ownership.ActiveMachine == target;
        Log(target, switched ? "Switched" : hasInput ? "AlreadyActive" : "Refused");
        return Task.FromResult(hasInput);
    }

    private MachineId ReadMachineId(JsonElement? parameters)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } p
            && p.TryGetProperty("machineId", out var idProp)
            && idProp.ValueKind == JsonValueKind.Number
            && idProp.TryGetUInt32(out var id))
        {
            return new MachineId(id);
        }

        Log(MachineId.None, "InvalidRequest");
        throw new ArgumentException("switchActiveMachine needs a numeric machineId (0 = this PC).");
    }

    private void Log(MachineId target, string result) =>
        _logger.LogInformation(
            KvmLogEvents.IpcSwitchRequested,
            "switchActiveMachine to {Target}: {Result}",
            target,
            result);

    private sealed record Binding(MachineSwitcher Switcher, CursorOwnership Ownership, bool CaptureEnabled);
}
