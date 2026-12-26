namespace OtakKvm.Ipc;

/// <summary>
/// The error messages of the <c>uploadFile</c> method. An RPC error reaches the
/// App as its message only, so the App tells the cases apart by these.
/// </summary>
public static class FileUploadFailure
{
    /// <summary>The target is neither connected nor configured.</summary>
    public const string UnknownTarget = "The target is not a connected or configured peer.";

    /// <summary>The caller may not read the file, or it is gone or locked.</summary>
    public const string Unreadable = "The file cannot be read.";

    /// <summary>The file is over the MWB limit of 100 MB.</summary>
    public const string TooLarge = "The file is larger than 100 MB.";

    /// <summary>No connection to the target's clipboard port.</summary>
    public const string Unreachable = "The target does not accept a connection.";

    /// <summary>The target was reached but did not take the whole file.</summary>
    public const string NotReceived = "The target did not take the file.";
}
