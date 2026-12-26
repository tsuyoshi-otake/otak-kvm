using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Service.Tests;

/// <summary>
/// matrix.json on disk (#12): a failed write leaves the previous file
/// byte-for-byte and no temporary file behind, and a file that cannot be
/// used is copied aside before anything can overwrite it.
/// </summary>
public sealed class MatrixFileTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 3, 4, 5, TimeSpan.Zero);
    private static readonly MachineId Self = new(0xA0000001u);
    private static readonly MachineId PeerB = new(0x1u);

    private readonly string _root;
    private readonly string _path;

    public MatrixFileTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "matrix.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private string BackupPath => _path + ".20261012-030405.bak";

    private MatrixFile NewFile(DiagnosticLogCapture<MatrixStore>? log = null, Func<string, Stream>? openTemp = null) =>
        new(_path, log, new FixedClock(Now), openTemp);

    private static MachineMatrix TwoMachines() =>
        MachineMatrix.Empty(3, 2).WithSlot(0, 0, Self).WithSlot(2, 1, PeerB);

    [Fact]
    public void Write_ThenLoad_KeepsTheLayoutAndTheNames()
    {
        NewFile().TryWrite(TwoMachines(), new Dictionary<MachineId, string> { [PeerB] = "pc-b" }).ShouldBeTrue();

        var stored = NewFile().Load().ShouldNotBeNull();

        stored.Matrix.Width.ShouldBe(3);
        stored.Matrix.Height.ShouldBe(2);
        stored.Matrix.At(0, 0).ShouldBe(Self);
        stored.Matrix.At(2, 1).ShouldBe(PeerB);
        stored.Names.ShouldBe(new Dictionary<MachineId, string> { [PeerB] = "pc-b" });
        File.Exists(_path + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public void Write_ThenLoad_KeepsLastSeen()
    {
        var seen = new Dictionary<MachineId, DateTimeOffset> { [Self] = Now, [PeerB] = Now.AddDays(-3) };

        NewFile().TryWrite(TwoMachines(), new Dictionary<MachineId, string>(), seen).ShouldBeTrue();

        NewFile().Load().ShouldNotBeNull().LastSeen.ShouldBe(seen);
    }

    [Fact]
    public void FileWithoutLastSeen_LoadsWithNone()
    {
        NewFile().TryWrite(TwoMachines(), new Dictionary<MachineId, string> { [PeerB] = "pc-b" }).ShouldBeTrue();

        var stored = NewFile().Load().ShouldNotBeNull();

        stored.LastSeen.ShouldBeEmpty();
        stored.Names[PeerB].ShouldBe("pc-b");
    }

    [Fact]
    public void BlankNameInTheFile_LoadsAsNoName()
    {
        File.WriteAllText(_path, """{"Width":2,"Height":1,"Slots":[{"X":0,"Y":0,"MachineId":1,"Name":"  "}]}""");

        var stored = NewFile().Load().ShouldNotBeNull();

        stored.Matrix.At(0, 0).ShouldBe(PeerB);
        stored.Names.ShouldBeEmpty();
    }

    [Fact]
    public void Write_FailingHalfway_KeepsThePreviousFile_RemovesTheTemp_AndLogsWrite()
    {
        NewFile().TryWrite(TwoMachines(), ImmutableDictionary<MachineId, string>.Empty).ShouldBeTrue();
        var before = File.ReadAllBytes(_path);
        var log = new DiagnosticLogCapture<MatrixStore>();
        var file = NewFile(log, p => new FailAfterStream(new FileStream(p, FileMode.Create, FileAccess.Write), bytesBeforeFailure: 8));

        var written = file.TryWrite(MachineMatrix.Empty(4, 4).WithSlot(0, 0, Self), ImmutableDictionary<MachineId, string>.Empty);

        written.ShouldBeFalse();
        File.ReadAllBytes(_path).ShouldBe(before);
        File.Exists(_path + ".tmp").ShouldBeFalse();
        var warning = log.WithId(KvmLogEvents.MatrixFailed.Id).ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Prop<string>("Operation").ShouldBe("Write");
        warning.Prop<string>("Path").ShouldBe(_path);
        warning.Exception.ShouldBeOfType<IOException>();
    }

    [Fact]
    public void FirstWrite_Failing_CreatesNoFile()
    {
        var file = NewFile(openTemp: _ => throw new UnauthorizedAccessException("denied"));

        file.TryWrite(TwoMachines(), ImmutableDictionary<MachineId, string>.Empty).ShouldBeFalse();

        File.Exists(_path).ShouldBeFalse();
        File.Exists(_path + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public void Load_UnreadableFile_KeepsATimestampedCopyWithTheSameBytes_AndLogsWhereItIs()
    {
        File.WriteAllText(_path, "{ this is not json");
        var original = File.ReadAllBytes(_path);
        var log = new DiagnosticLogCapture<MatrixStore>();

        NewFile(log).Load().ShouldBeNull();

        File.ReadAllBytes(BackupPath).ShouldBe(original);
        var warning = log.WithId(KvmLogEvents.MatrixFailed.Id).ShouldHaveSingleItem();
        warning.Prop<string>("Operation").ShouldBe("Read");
        warning.Prop<string>("Backup").ShouldBe(BackupPath);
        warning.Exception.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("""{"Width":2,"Height":1,"Slots":[{"X":0,"Y":0,"MachineId":1},{"X":1,"Y":0,"MachineId":1}]}""")]
    [InlineData("""{"Width":2,"Height":1,"Slots":[{"X":0,"Y":0,"MachineId":1},{"X":0,"Y":0,"MachineId":2}]}""")]
    [InlineData("""{"Width":2,"Height":1,"Slots":[{"X":5,"Y":0,"MachineId":1}]}""")]
    [InlineData("""{"Width":0,"Height":1,"Slots":[]}""")]
    [InlineData("null")]
    public void Load_InvalidLayout_IsBackedUpInsteadOfHalfLoaded(string json)
    {
        File.WriteAllText(_path, json);

        NewFile().Load().ShouldBeNull();

        File.ReadAllText(BackupPath).ShouldBe(json);
    }

    [Fact]
    public void Load_WhenTheCopyFails_LogsBoth_AndStillStartsEmpty()
    {
        File.WriteAllText(_path, "[[[");
        Directory.CreateDirectory(BackupPath); // a folder where the copy should go
        var log = new DiagnosticLogCapture<MatrixStore>();

        NewFile(log).Load().ShouldBeNull();

        var warnings = log.WithId(KvmLogEvents.MatrixFailed.Id);
        warnings.Select(w => w.Prop<string>("Operation")).ShouldBe(["Backup", "Read"]);
        warnings[1].Properties["Backup"].ShouldBeNull();
        File.ReadAllText(_path).ShouldBe("[[[");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Writes the first bytes through, then fails like a full disk.</summary>
    private sealed class FailAfterStream(Stream inner, int bytesBeforeFailure) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer[..Math.Min(buffer.Length, bytesBeforeFailure)]);
            inner.Flush();
            throw new IOException("There is not enough space on the disk.");
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
