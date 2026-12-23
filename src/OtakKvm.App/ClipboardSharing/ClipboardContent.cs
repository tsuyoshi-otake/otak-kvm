using System.Security.Cryptography;

namespace OtakKvm.App.ClipboardSharing;

/// <summary>One clipboard content the machines share. Never log it.</summary>
public abstract record ClipboardContent
{
    /// <summary>
    /// Equal for equal content, and small: <see cref="ClipboardEchoGuard"/>
    /// keeps it for as long as the App runs.
    /// </summary>
    internal abstract object Identity { get; }
}

public sealed record ClipboardText(string Text) : ClipboardContent
{
    internal override object Identity => Text;
}

public sealed record ClipboardImage(byte[] Png) : ClipboardContent
{
    internal override object Identity => (nameof(ClipboardImage), Convert.ToHexString(SHA256.HashData(Png)));
}
