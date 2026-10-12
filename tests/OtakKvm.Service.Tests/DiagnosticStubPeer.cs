using System.Threading.Channels;
using OtakKvm.Core;

namespace OtakKvm.Service.Tests;

/// <summary>Minimal session for diagnostics tests; every descriptive field is settable.</summary>
internal sealed class DiagnosticStubPeer(MachineId id, string? displayName = null) : IPeer
{
    private readonly Channel<InputEvent> _in = Channel.CreateUnbounded<InputEvent>();

    public MachineId Id { get; } = id;

    public string DisplayName { get; init; } = displayName ?? id.ToString();

    public PeerKind Kind { get; init; } = PeerKind.Legacy;

    public PeerState State { get; init; } = PeerState.Connected;

    public PeerDirection Direction { get; init; } = PeerDirection.Unknown;

    public string? RemoteEndpoint { get; init; }

    public List<InputEvent> Sent { get; } = [];

    public event Action<IPeer, PeerState>? StateChanged
    {
        add { }
        remove { }
    }

    public ChannelReader<InputEvent> Incoming => _in.Reader;

    public ValueTask SendAsync(InputEvent evt, CancellationToken ct)
    {
        Sent.Add(evt);
        return ValueTask.CompletedTask;
    }

    public Task ReconnectAsync(CancellationToken ct) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
