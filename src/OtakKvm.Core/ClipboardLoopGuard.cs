using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OtakKvm.Core;

/// <summary>
/// Recognises clipboard content that comes back to this machine through
/// another peer. The MWB protocol replaces the origin and the time of
/// clipboard content on every hop, so where three machines are all connected
/// to each other only the content itself shows that it went around.
/// </summary>
/// <remarks>
/// Content counts as going around when it was seen within its window from a
/// different peer than the one it comes from now; the same peer sending it
/// again means the user copied it again. The windows are as short as a trip
/// around allows, because a user can also copy the same thing on two machines.
/// Keeps hashes only, at most <see cref="Capacity"/>. Thread-safe.
/// </remarks>
internal sealed class ClipboardLoopGuard(TimeProvider time)
{
    public const int Capacity = 16;

    /// <summary>Text is on the wire for milliseconds.</summary>
    public static readonly TimeSpan TextWindow = TimeSpan.FromSeconds(10);

    /// <summary>An image of several MiB can take a slow link a minute per hop.</summary>
    public static readonly TimeSpan ImageWindow = TimeSpan.FromMinutes(2);

    private readonly record struct Seen(UInt128 Content, bool Image, MachineId Via, long At);

    private readonly Lock _gate = new();
    private readonly List<Seen> _recent = [];

    /// <summary>
    /// Notes that <paramref name="evt"/> reached this machine from
    /// <paramref name="via"/> (this machine itself for a local copy). False
    /// when it is clipboard content that went around; always true for other events.
    /// </summary>
    public bool Record(MachineId via, InputEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        UInt128 content;
        switch (evt)
        {
            case ClipboardTextEvent text:
                content = HashOf(MemoryMarshal.AsBytes(text.Text.AsSpan()));
                break;
            case ClipboardImageEvent image:
                content = HashOf(image.Data.Span);
                break;
            default:
                return true;
        }

        var isImage = evt is ClipboardImageEvent;
        var now = time.GetTimestamp();
        lock (_gate)
        {
            _recent.RemoveAll(s => time.GetElapsedTime(s.At, now) > (s.Image ? ImageWindow : TextWindow));
            var known = _recent.FindIndex(s => s.Content == content && s.Image == isImage);
            if (known >= 0)
            {
                if (_recent[known].Via != via)
                {
                    return false;
                }

                _recent.RemoveAt(known);
            }
            else if (_recent.Count == Capacity)
            {
                _recent.RemoveAt(0);
            }

            _recent.Add(new Seen(content, isImage, via, now));
            return true;
        }
    }

    private static UInt128 HashOf(ReadOnlySpan<byte> content)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(content, hash);
        return MemoryMarshal.Read<UInt128>(hash);
    }
}
