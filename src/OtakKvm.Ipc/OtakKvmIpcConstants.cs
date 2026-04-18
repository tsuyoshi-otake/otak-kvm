namespace OtakKvm.Ipc;

/// <summary>
/// Shared constants for the Service ⇄ App named-pipe IPC channel.
/// </summary>
public static class OtakKvmIpcConstants
{
    /// <summary>
    /// Pipe name used for the Service ⇄ App JSON-RPC channel. Matches
    /// the documented path <c>\\.\pipe\otak-kvm.service</c>.
    /// </summary>
    public const string PipeName = "otak-kvm.service";
}
