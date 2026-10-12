using System.IO.Pipes;

namespace OtakKvm.Ipc.JsonRpc;

/// <summary>
/// What a method handler may know about the client that called it. The
/// Service runs as LocalSystem, so anything it does on behalf of the client
/// with its own rights (opening a file the client named, for example) would
/// let the client reach what only SYSTEM can read.
/// </summary>
public abstract class RpcCallContext
{
    /// <summary>
    /// Open <paramref name="path"/> for reading with the calling client's
    /// rights, not the Service's: a file the client cannot read is refused
    /// with <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    public abstract Stream OpenReadAsClient(string path);

    /// <summary>A context for calls that are not tied to a pipe client (tests, in-process calls).</summary>
    public static RpcCallContext ForCurrentProcess { get; } = new CurrentProcessContext();

    internal static RpcCallContext ForPipe(NamedPipeServerStream pipe) => new PipeClientContext(pipe);

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);

    private sealed class CurrentProcessContext : RpcCallContext
    {
        public override Stream OpenReadAsClient(string path) => OpenRead(path);
    }

    private sealed class PipeClientContext(NamedPipeServerStream pipe) : RpcCallContext
    {
        public override Stream OpenReadAsClient(string path)
        {
            // The access check happens when the handle is opened, so only the
            // open runs impersonated; reading the handle afterwards does not
            // need the client's token.
            FileStream? stream = null;
            Exception? failure = null;
            pipe.RunAsClient(() =>
            {
                try
                {
                    stream = OpenRead(path);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });

            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            return stream ?? throw new IOException("The file could not be opened as the client.");
        }
    }
}
