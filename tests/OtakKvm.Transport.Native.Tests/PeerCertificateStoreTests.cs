using OtakKvm.Transport.Native.Pairing;

namespace OtakKvm.Transport.Native.Tests;

/// <summary>
/// #30: peers.json is the list of machines this host trusts. A failed or
/// concurrent save must not lose it, and a damaged file must not be
/// silently replaced by an empty one.
/// </summary>
public sealed class PeerCertificateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"otak-kvm-peers-{Guid.NewGuid():N}");

    public PeerCertificateStoreTests() => Directory.CreateDirectory(_dir);

    private string PeersPath => Path.Combine(_dir, "peers.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Temp directory; left for the OS to clean.
        }
    }

    [Fact]
    public async Task SaveFailingMidWrite_KeepsThePreviousFile_AndLeavesNoTemp()
    {
        var first = new PeerCertificateStore(PeersPath);
        first.Upsert(Peer(1, "AA01"));
        await first.SaveAsync();
        var before = await File.ReadAllBytesAsync(PeersPath);

        var failing = new PeerCertificateStore(
            PeersPath, path => new FailingStream(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)));
        failing.Upsert(Peer(1, "AA01"));
        failing.Upsert(Peer(2, "BB02"));

        await Should.ThrowAsync<IOException>(() => failing.SaveAsync());

        (await File.ReadAllBytesAsync(PeersPath)).ShouldBe(before);
        File.Exists(PeersPath + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public async Task ConcurrentSaves_AllComplete_AndTheFileHoldsEveryPeer()
    {
        var store = new PeerCertificateStore(PeersPath);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            store.Upsert(Peer((uint)i, $"FP{i:D2}"));
            await store.SaveAsync();
        })));

        var loaded = new PeerCertificateStore(PeersPath);
        (await loaded.LoadAsync()).ShouldBeNull();
        loaded.Snapshot().Count.ShouldBe(20);
        File.Exists(PeersPath + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public async Task SecondSave_KeepsThePreviousFileAsBak()
    {
        var store = new PeerCertificateStore(PeersPath);
        store.Upsert(Peer(1, "AA01"));
        await store.SaveAsync();
        store.Upsert(Peer(2, "BB02"));
        await store.SaveAsync();

        var backup = new PeerCertificateStore(PeersPath + ".bak");
        (await backup.LoadAsync()).ShouldBeNull();
        backup.Snapshot().Count.ShouldBe(1);
        backup.Contains("AA01").ShouldBeTrue();
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"id":1}""")]   // valid JSON, not a list
    public async Task UnreadableFile_IsMovedAside_AndTheNextSaveLeavesItAlone(string content)
    {
        await File.WriteAllTextAsync(PeersPath, content);
        var store = new PeerCertificateStore(PeersPath);

        var aside = await store.LoadAsync();

        aside.ShouldNotBeNull();
        Path.GetDirectoryName(aside).ShouldBe(_dir);
        Path.GetFileName(aside).ShouldStartWith("peers.json.");
        Path.GetFileName(aside).ShouldEndWith(".unreadable");
        (await File.ReadAllTextAsync(aside)).ShouldBe(content);
        File.Exists(PeersPath).ShouldBeFalse();
        store.Snapshot().ShouldBeEmpty();

        store.Upsert(Peer(1, "AA01"));
        await store.SaveAsync();

        (await File.ReadAllTextAsync(aside)).ShouldBe(content);
    }

    [Fact]
    public async Task Load_SkipsEntriesWithoutAFingerprint_AndTheLaterDuplicateWins()
    {
        await File.WriteAllTextAsync(PeersPath, """
            [
              {"id":1,"name":"old","fingerprint":"AA01","pairedAtUnixSeconds":1},
              null,
              {"id":2,"name":"blank","fingerprint":"","pairedAtUnixSeconds":2},
              {"id":3,"name":"missing","pairedAtUnixSeconds":3},
              {"id":4,"name":"new","fingerprint":"aa01","pairedAtUnixSeconds":4}
            ]
            """);
        var store = new PeerCertificateStore(PeersPath);

        (await store.LoadAsync()).ShouldBeNull();

        store.Snapshot().Count.ShouldBe(1);
        store.TryGet("AA01", out var peer).ShouldBeTrue();
        peer!.Name.ShouldBe("new");
    }

    [Fact]
    public async Task DialEndpoint_IsReadFromFilesWithoutIt_NotWrittenWhenNull_AndRoundTrips()
    {
        // A file from before #29 has no dialEndpoint.
        await File.WriteAllTextAsync(PeersPath, """
            [ {"id":1,"name":"old","fingerprint":"AA01","pairedAtUnixSeconds":1} ]
            """);
        var store = new PeerCertificateStore(PeersPath);
        (await store.LoadAsync()).ShouldBeNull();
        store.TryGet("AA01", out var old).ShouldBeTrue();
        old!.DialEndpoint.ShouldBeNull();

        store.Upsert(new PairedPeer(2, "joined", "BB02", 2, "192.0.2.30:15201"));
        await store.SaveAsync();

        var json = await File.ReadAllTextAsync(PeersPath);
        json.Split("dialEndpoint").Length.ShouldBe(2, "written once, for the pin that has one");
        var reloaded = new PeerCertificateStore(PeersPath);
        (await reloaded.LoadAsync()).ShouldBeNull();
        reloaded.TryGet("BB02", out var joined).ShouldBeTrue();
        joined!.DialEndpoint.ShouldBe("192.0.2.30:15201");
        reloaded.TryGet("AA01", out var stillOld).ShouldBeTrue();
        stillOld!.DialEndpoint.ShouldBeNull();
    }

    [Fact]
    public async Task Load_MissingFile_LeavesTheStoreEmpty()
    {
        var store = new PeerCertificateStore(PeersPath);

        (await store.LoadAsync()).ShouldBeNull();

        store.Snapshot().ShouldBeEmpty();
    }

    // #27: the token TryGetPinned hands a session ends it with its pin.
    [Fact]
    public void TryGetPinned_Unknown_IsFalse_WithATokenThatNeverCancels()
    {
        var store = new PeerCertificateStore(PeersPath);

        store.TryGetPinned("aa", out var peer, out var unpinned).ShouldBeFalse();

        peer.ShouldBeNull();
        unpinned.CanBeCanceled.ShouldBeFalse();
    }

    [Fact]
    public void Remove_CancelsTheToken_OfEverySessionOfThatPin()
    {
        var store = new PeerCertificateStore(PeersPath);
        store.Upsert(Peer(1, "aa"));
        store.Upsert(Peer(2, "bb"));

        store.TryGetPinned("aa", out var peer, out var first).ShouldBeTrue();
        store.TryGetPinned("AA", out _, out var second).ShouldBeTrue();
        store.TryGetPinned("bb", out _, out var other).ShouldBeTrue();
        peer!.Id.ShouldBe(1u);
        second.ShouldBe(first);

        store.Remove("aa").ShouldBeTrue();

        first.IsCancellationRequested.ShouldBeTrue();
        other.IsCancellationRequested.ShouldBeFalse();
        store.Remove("aa").ShouldBeFalse();
        store.TryGetPinned("aa", out _, out _).ShouldBeFalse();

        store.Upsert(Peer(1, "aa"));   // paired again: a new session is not ended by the old removal
        store.TryGetPinned("aa", out _, out var again).ShouldBeTrue();
        again.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public void Upsert_UnderTheSameId_KeepsTheSessions_UnderAnotherId_EndsThem()
    {
        var store = new PeerCertificateStore(PeersPath);
        store.Upsert(Peer(1, "aa"));
        store.TryGetPinned("aa", out _, out var unpinned).ShouldBeTrue();

        store.Upsert(Peer(1, "aa") with { Name = "renamed" });
        unpinned.IsCancellationRequested.ShouldBeFalse();

        store.Upsert(Peer(2, "aa"));
        unpinned.IsCancellationRequested.ShouldBeTrue();
        store.TryGetPinned("aa", out var peer, out var renewed).ShouldBeTrue();
        peer!.Id.ShouldBe(2u);
        renewed.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task Load_EndsTheSessionsOfPinsThatAreGoneOrChanged()
    {
        var store = new PeerCertificateStore(PeersPath);
        store.Upsert(Peer(1, "aa"));
        store.Upsert(Peer(2, "bb"));
        store.Upsert(Peer(3, "cc"));
        store.TryGetPinned("aa", out _, out var kept).ShouldBeTrue();
        store.TryGetPinned("bb", out _, out var changed).ShouldBeTrue();
        store.TryGetPinned("cc", out _, out var gone).ShouldBeTrue();
        var onDisk = new PeerCertificateStore(PeersPath);
        onDisk.Upsert(Peer(1, "aa"));
        onDisk.Upsert(Peer(9, "bb"));
        await onDisk.SaveAsync();

        (await store.LoadAsync()).ShouldBeNull();

        kept.IsCancellationRequested.ShouldBeFalse();
        changed.IsCancellationRequested.ShouldBeTrue();
        gone.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task Load_OfAnUnreadableFile_EndsEverySession()
    {
        var store = new PeerCertificateStore(PeersPath);
        store.Upsert(Peer(1, "aa"));
        store.TryGetPinned("aa", out _, out var unpinned).ShouldBeTrue();
        await File.WriteAllTextAsync(PeersPath, "{ not json");

        (await store.LoadAsync()).ShouldNotBeNull();

        unpinned.IsCancellationRequested.ShouldBeTrue();
    }

    private static PairedPeer Peer(uint id, string fingerprint) =>
        new(id, $"peer-{id}", fingerprint, PairedAtUnixSeconds: 0);

    /// <summary>Writes half of what it is given, then fails like a full disk.</summary>
    private sealed class FailingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count / 2);
            throw new IOException("Simulated full disk.");
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer[..(buffer.Length / 2)], cancellationToken);
            throw new IOException("Simulated full disk.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
