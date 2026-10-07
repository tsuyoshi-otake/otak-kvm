using OtakKvm.Core;

namespace OtakKvm.Service;

/// <summary>
/// Turns remote events the router delivers to this machine
/// (<c>PacketRouter.DeliverLocal</c>) into local input. Injected input
/// carries <c>LLMHF_INJECTED</c>, so the local hooks do not capture and
/// re-send it.
/// </summary>
public static class RemoteInputDelivery
{
    /// <summary>
    /// Inject <paramref name="evt"/> locally. A
    /// <see cref="MachineFocusEvent"/> (a controller handing input to this
    /// machine) becomes an absolute move to its entry point so the cursor
    /// appears where the user crossed over; everything else is passed
    /// through — the injector ignores non-input types.
    /// </summary>
    public static void Deliver(InputEvent evt, MachineId selfId, Action<InputEvent> inject)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ArgumentNullException.ThrowIfNull(inject);

        if (evt is MachineFocusEvent focus)
        {
            inject(new MouseMoveEvent
            {
                Origin = focus.Origin,
                Target = selfId,
                TimestampUnixNs = focus.TimestampUnixNs,
                DeltaX = 0,
                DeltaY = 0,
                Absolute = true,
                VirtualX = focus.EntryX,
                VirtualY = focus.EntryY,
            });
            return;
        }

        inject(evt);
    }
}
