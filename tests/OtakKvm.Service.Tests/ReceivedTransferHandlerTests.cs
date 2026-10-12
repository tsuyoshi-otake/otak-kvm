using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Extensions.Logging;
using OtakKvm.Core;
using OtakKvm.Service;
using OtakKvm.Transport.Legacy.Clipboard;

namespace OtakKvm.Service.Tests;

/// <summary>
/// What happens to a complete 15100 transfer, and that the log names the
/// outcome and the size but never the file name or the path (#32), and
/// that a file is written only through the signed-in user's location (#18).
/// </summary>
public sealed class ReceivedTransferHandlerTests : IDisposable
{
    private const string SecretName = "salary-review-2026.xlsx";
    private static readonly MachineId Peer = new(0x2222);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "otak-kvm-received-" + Guid.NewGuid().ToString("N"));
    private readonly DiagnosticLogCapture<ReceivedTransferHandler> _log = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Fact]
    public async Task File_IsSaved_AndLoggedWithoutItsName()
    {
        await Handler(_dir).HandleAsync(FileTransfer(SecretName, 12), TestContext.Current.CancellationToken);

        File.Exists(Path.Combine(_dir, SecretName)).ShouldBeTrue();
        var entry = _log.WithId(6006).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Prop<string>("Outcome").ShouldBe("Saved");
        entry.Prop<int>("Bytes").ShouldBe(12);
        entry.Prop<MachineId>("PeerId").ShouldBe(Peer);
        AssertNoNameOrPathLogged();
    }

    [Fact]
    public async Task UnsafeName_IsNotSaved_AndLoggedAsUnsafeName()
    {
        await Handler(_dir).HandleAsync(FileTransfer("CON", 3), TestContext.Current.CancellationToken);

        Directory.Exists(_dir).ShouldBeFalse();
        var entry = _log.WithId(6006).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe("UnsafeName");
    }

    [Fact]
    public async Task WriteFailure_IsLoggedByExceptionTypeOnly()
    {
        Directory.CreateDirectory(_dir);
        var notAFolder = Path.Combine(_dir, "blocker");
        await File.WriteAllTextAsync(notAFolder, "keep", TestContext.Current.CancellationToken);

        await Handler(notAFolder).HandleAsync(FileTransfer(SecretName, 3), TestContext.Current.CancellationToken);

        var entry = _log.WithId(6006).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe("WriteFailed");
        entry.Prop<string>("ExceptionType").ShouldNotBeNullOrEmpty();
        entry.Exception.ShouldBeNull();
        AssertNoNameOrPathLogged();
    }

    [Fact]
    public async Task NoSignedInUser_SavesNothing_AndIsLoggedAsNoUserSession()
    {
        var handler = new ReceivedTransferHandler(_log, new NoUserLocation());

        await handler.HandleAsync(FileTransfer(SecretName, 7), TestContext.Current.CancellationToken);

        Directory.Exists(_dir).ShouldBeFalse();
        var entry = _log.WithId(6006).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe("NoUserSession");
        entry.Prop<int>("Bytes").ShouldBe(7);
        AssertNoNameOrPathLogged();
    }

    public static TheoryData<Exception, string, int> LocationFailures => new()
    {
        { new Win32Exception(1314), nameof(Win32Exception), unchecked((int)0x80070522) },
        { new COMException(@"D:\work\otak-kvm\" + SecretName, unchecked((int)0x80070002)), nameof(COMException), unchecked((int)0x80070002) },
        { new SecurityException(SecretName), nameof(SecurityException), unchecked((int)0x8013150A) },
        { new UnauthorizedAccessException(SecretName), nameof(UnauthorizedAccessException), unchecked((int)0x80070005) },
        { new IOException(SecretName, unchecked((int)0x80070070)), nameof(IOException), unchecked((int)0x80070070) },
    };

    [Theory]
    [MemberData(nameof(LocationFailures))]
    public async Task LocationFailure_IsLoggedAsWriteFailed_ByTypeAndCodeOnly(Exception failure, string type, int code)
    {
        var handler = new ReceivedTransferHandler(_log, new FailingLocation(failure));

        await handler.HandleAsync(FileTransfer(SecretName, 3), TestContext.Current.CancellationToken);

        var entry = _log.WithId(6006).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Prop<string>("Outcome").ShouldBe("WriteFailed");
        entry.Prop<string>("ExceptionType").ShouldBe(type);
        entry.Prop<int>("ErrorCode").ShouldBe(code);
        entry.Exception.ShouldBeNull();
        AssertNoNameOrPathLogged();
    }

    [Fact]
    public async Task AnUnexpectedFailure_IsPassedOn()
    {
        var handler = new ReceivedTransferHandler(_log, new FailingLocation(new InvalidOperationException()));

        await Should.ThrowAsync<InvalidOperationException>(
            () => handler.HandleAsync(FileTransfer(SecretName, 3), TestContext.Current.CancellationToken));
        _log.WithId(6006).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("text")]
    [InlineData("image")]
    [InlineData(@"C:\tmp\hello.txt")]
    public async Task TextImageAndUnknownLabels_AreDroppedAsUnsupported(string label)
    {
        var transfer = new LegacyClipboardTransfer(new LegacyClipboardHeader(5, label), new byte[5], Peer, "peer");

        await Handler(_dir).HandleAsync(transfer, TestContext.Current.CancellationToken);

        Directory.Exists(_dir).ShouldBeFalse();
        var entry = _log.WithId(6003).ShouldHaveSingleItem();
        entry.Prop<string>("Reason").ShouldBe("Unsupported");
        entry.Prop<int>("Size").ShouldBe(5);
        _log.Entries.ShouldAllBe(e => !e.Message.Contains("hello", StringComparison.Ordinal));
    }

    private ReceivedTransferHandler Handler(string directory) => new(_log, new FixedLocation(directory));

    private static LegacyClipboardTransfer FileTransfer(string name, int bytes) =>
        new(LegacyClipboardHeader.ForFile(bytes, name), new byte[bytes], Peer, "peer");

    private void AssertNoNameOrPathLogged() =>
        _log.Entries.ShouldAllBe(e =>
            !e.Message.Contains("salary", StringComparison.Ordinal)
            && !e.Message.Contains(_dir, StringComparison.OrdinalIgnoreCase)
            && e.Properties.Values.All(v => v == null || !(v.ToString() ?? string.Empty).Contains("salary", StringComparison.Ordinal)));

    private sealed class FixedLocation(string directory) : IReceivedFilesLocation
    {
        public async Task<bool> TryRunAsUserAsync(Func<string, Task> write)
        {
            await write(directory);
            return true;
        }
    }

    private sealed class NoUserLocation : IReceivedFilesLocation
    {
        public Task<bool> TryRunAsUserAsync(Func<string, Task> write) => Task.FromResult(false);
    }

    private sealed class FailingLocation(Exception failure) : IReceivedFilesLocation
    {
        public Task<bool> TryRunAsUserAsync(Func<string, Task> write) => Task.FromException<bool>(failure);
    }
}
