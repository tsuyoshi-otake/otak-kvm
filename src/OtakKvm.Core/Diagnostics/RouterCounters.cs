namespace OtakKvm.Core.Diagnostics;

/// <summary>
/// Point-in-time copy of <see cref="PacketRouter"/>'s monotonic counters,
/// read for the periodic health snapshot. Counters only ever grow; compare two
/// snapshots to get a rate.
/// </summary>
/// <param name="RoutedIn">Remote events accepted from peers (echo drops excluded).</param>
/// <param name="RoutedLocal">Locally originated events accepted for dispatch (echo drops excluded).</param>
/// <param name="RoutedOut">Successful sends to peers (forwarded or locally originated).</param>
/// <param name="EchoDropped">Events dropped by the loop guard or because the only target was the source.</param>
/// <param name="UnknownTargetDropped">Events dropped because the target has no live session.</param>
/// <param name="DeliveredLocal">Remote events applied to this host through the local sink.</param>
/// <param name="DeliveryFailures">Local sink invocations that threw.</param>
/// <param name="SendFailures">Sends to a peer that threw.</param>
/// <param name="StalledSkipped">Events not sent to a peer because an earlier send to it had not completed (#20).</param>
public readonly record struct RouterCounters(
    long RoutedIn,
    long RoutedLocal,
    long RoutedOut,
    long EchoDropped,
    long UnknownTargetDropped,
    long DeliveredLocal,
    long DeliveryFailures,
    long SendFailures,
    long StalledSkipped = 0);
