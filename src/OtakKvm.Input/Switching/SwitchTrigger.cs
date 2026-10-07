namespace OtakKvm.Input.Switching;

/// <summary>
/// What asked <see cref="MachineSwitcher"/> to change the input owner. Carried
/// on the switch / ownership diagnostics (<c>Trigger</c> and <c>Cause</c>
/// properties) and never changes behaviour.
/// </summary>
public enum SwitchTrigger
{
    /// <summary>Caller did not say (default for <see cref="MachineSwitcher.ReturnLocal"/>).</summary>
    Unspecified,

    /// <summary>The local cursor hit a screen edge that has a matrix neighbour.</summary>
    Edge,

    /// <summary>The remote cursor was pushed past its own screen edge.</summary>
    RemoteEdge,

    /// <summary>A global hotkey.</summary>
    Hotkey,

    /// <summary>A request that came in over the service API (IPC).</summary>
    Api,

    /// <summary>The session that owned input dropped.</summary>
    SessionLoss,

    /// <summary>The switcher undid its own switch because the session dropped mid-switch.</summary>
    Revert,
}
