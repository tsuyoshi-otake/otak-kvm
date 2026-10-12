using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.Ipc.Tests;

public sealed class BoundedLineReaderTests
{
    [Fact]
    public async Task ReadsLines_LikeReadLine()
    {
        var reader = new BoundedLineReader(new StringReader("one\r\ntwo\n\nlast"), maxLineChars: 16);

        (await reader.ReadLineAsync(CancellationToken.None)).ShouldBe("one");
        (await reader.ReadLineAsync(CancellationToken.None)).ShouldBe("two");
        (await reader.ReadLineAsync(CancellationToken.None)).ShouldBe(string.Empty);
        (await reader.ReadLineAsync(CancellationToken.None)).ShouldBe("last");
        (await reader.ReadLineAsync(CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task LineAtTheLimit_IsAccepted()
    {
        var reader = new BoundedLineReader(new StringReader(new string('a', 16) + "\n"), maxLineChars: 16);

        (await reader.ReadLineAsync(CancellationToken.None)).ShouldBe(new string('a', 16));
    }

    [Fact]
    public async Task LineOverTheLimit_Throws_EvenAcrossBufferRefills()
    {
        // Longer than the internal 4096-char buffer, so the limit is checked across reads.
        var reader = new BoundedLineReader(new StringReader(new string('a', 10_000) + "\n"), maxLineChars: 5_000);

        var ex = await Should.ThrowAsync<LineTooLongException>(() => reader.ReadLineAsync(CancellationToken.None));
        ex.MaxLineChars.ShouldBe(5_000);
    }

    [Fact]
    public async Task UnterminatedHugeInput_ThrowsInsteadOfBuffering()
    {
        var reader = new BoundedLineReader(new EndlessReader(), maxLineChars: 64 * 1024);

        await Should.ThrowAsync<LineTooLongException>(() => reader.ReadLineAsync(CancellationToken.None));
    }

    /// <summary>A peer that never sends a newline.</summary>
    private sealed class EndlessReader : TextReader
    {
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Fill('z');
            return ValueTask.FromResult(buffer.Length);
        }
    }
}
