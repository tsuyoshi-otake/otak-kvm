using System.IO;
using System.Text.RegularExpressions;
using OtakKvm.App.ViewModels;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.App.Tests;

public class FriendlyErrorTests
{
    private static readonly Regex ExceptionWord = new(@"\w*Exception\b", RegexOptions.Compiled);

    public static TheoryData<Exception> KnownFailures() =>
    [
        new ServiceUnavailableException("pipe"),
        new TimeoutException("IPC call 'ping' did not complete within 10 s."),
        new RpcException(-32603, "InvalidOperationException: boom"),
        new UnauthorizedAccessException("Access to the path is denied."),
        new OperationCanceledException(),
        new IOException("IPC pipe closed."),
    ];

    [Theory]
    [MemberData(nameof(KnownFailures))]
    public void Describe_NeverShowsExceptionNamesOrRawEnglish(Exception ex)
    {
        var text = FriendlyError.Describe(ex);

        text.ShouldNotBeNullOrWhiteSpace();
        ExceptionWord.IsMatch(text).ShouldBeFalse($"'{text}' exposes an exception name");
        text.ShouldNotContain("IPC call");
        text.ShouldNotContain("pipe closed");
    }

    [Fact]
    public void Describe_ServiceUnavailable_TellsTheUserToCheckTheService()
    {
        FriendlyError.Describe(new ServiceUnavailableException("pipe"))
            .ShouldBe(FriendlyError.ServiceUnavailable);
    }

    [Fact]
    public void Describe_ServiceUnavailable_WinsOverItsIOExceptionBase()
    {
        // ServiceUnavailableException derives from IOException; the more
        // specific message must not be shadowed by "connection lost".
        FriendlyError.Describe(new ServiceUnavailableException("pipe"))
            .ShouldNotBe(FriendlyError.Describe(new IOException("x")));
    }

    [Fact]
    public void DescribeUnhandled_BlamesTheServiceOnlyForItsOwnFailures()
    {
        // A missing file is an IOException too, and was shown as "the
        // connection to the Service was lost".
        FriendlyError.DescribeUnhandled(new DirectoryNotFoundException("Connecting.ico"))
            .ShouldBe(FriendlyError.Unexpected);
        FriendlyError.DescribeUnhandled(new IOException("x")).ShouldBe(FriendlyError.Unexpected);
        FriendlyError.DescribeUnhandled(new ServiceUnavailableException("pipe"))
            .ShouldBe(FriendlyError.ServiceUnavailable);
        FriendlyError.DescribeUnhandled(new RpcException(-32603, "InvalidOperationException: boom"))
            .ShouldContain("boom");
    }

    [Fact]
    public void Describe_Unexpected_HidesTheTypeAndLogsIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "otak-kvm-app-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using (AppErrorLog.UseDirectory(dir))
            {
                FriendlyError.Describe(new NotSupportedException("secret-free detail"))
                    .ShouldBe(FriendlyError.Unexpected);
            }

            var log = File.ReadAllText(Directory.GetFiles(dir, "app-*.log").Single());
            log.ShouldContain("NotSupportedException");
            log.ShouldContain("secret-free detail");
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("the invitation code did not match, or the connection was intercepted", "PIN が一致しませんでした")]
    [InlineData("no pairing invitation is open on this host", "有効な PIN がありません")]
    [InlineData("too many pairing attempts; the invitation is closed", "試行が多すぎた")]
    [InlineData("the invitation was closed before pairing finished", "途中で PIN が無効")]
    [InlineData("pairing is not enabled on this host", "PIN が発行されていません")]
    [InlineData("native transport is not initialized", "サービスを再起動")]
    [InlineData("FormatException: An invalid IP address was specified.", "形式が正しくありません")]
    [InlineData("QuicException: Connection refused.", "UDP 15201")]
    [InlineData("SocketException: No such host is known.", "UDP 15201")]
    [InlineData("AuthenticationException: remote certificate invalid", "有効な PIN がない")]
    public void DescribeJoinFailure_MapsKnownReasons(string reason, string expectedFragment)
    {
        var text = FriendlyError.DescribeJoinFailure(reason);
        text.ShouldContain(expectedFragment);
        ExceptionWord.IsMatch(text).ShouldBeFalse();
    }

    [Fact]
    public void DescribeJoinFailure_UnknownReason_StripsTheExceptionPrefix()
    {
        FriendlyError.DescribeJoinFailure("InvalidDataException: bad frame")
            .ShouldBe("ペアリングできませんでした: bad frame");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void DescribeJoinFailure_NoReason_SaysUnknown(string? reason)
    {
        FriendlyError.DescribeJoinFailure(reason).ShouldContain("理由は不明");
    }

    [Theory]
    [InlineData("FooException: text", "text")]
    [InlineData("No colon here", "No colon here")]
    [InlineData("Some words: text", "Some words: text")]
    [InlineData("Ratio: 3", "Ratio: 3")]
    public void StripExceptionPrefix_OnlyRemovesATypeNamePrefix(string input, string expected)
    {
        FriendlyError.StripExceptionPrefix(input).ShouldBe(expected);
    }
}
