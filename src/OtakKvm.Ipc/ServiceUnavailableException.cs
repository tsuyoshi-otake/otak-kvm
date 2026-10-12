namespace OtakKvm.Ipc;

/// <summary>
/// Thrown by <see cref="OtakKvmServiceClient.ConnectAsync"/> when the
/// Service's named pipe does not accept a connection within the connect
/// timeout — in practice "the Service is not running". Callers show a
/// "start the service" message for this instead of a generic I/O error.
/// </summary>
public sealed class ServiceUnavailableException : IOException
{
    public ServiceUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
