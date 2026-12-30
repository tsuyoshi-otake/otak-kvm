using System.IO;
using OtakKvm.Ipc;
using OtakKvm.Ipc.JsonRpc;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// Turns failures into Japanese sentences a user can act on. The only place
/// in the App allowed to look at exception types or raw Service messages;
/// pages show what this returns and never <c>ex.Message</c> or a type name.
/// </summary>
public static class FriendlyError
{
    public const string ServiceUnavailable =
        "otak-kvm サービスに接続できません。サービスが起動しているか確認してください。";

    public const string Unexpected =
        "予期しないエラーが発生しました。詳細は %LOCALAPPDATA%\\otak-kvm\\logs のログを確認してください。";

    /// <summary>
    /// Message for a failed call to the Service. Exceptions this does not
    /// recognise are also written to <see cref="AppErrorLog"/>, because the
    /// message deliberately hides their type and text.
    /// </summary>
    public static string Describe(Exception ex) => ex switch
    {
        ServiceUnavailableException => ServiceUnavailable,
        TimeoutException =>
            "サービスから応答がありません。しばらく待ってから再試行してください。",
        RpcException rpc =>
            $"サービスが要求を処理できませんでした: {StripExceptionPrefix(rpc.Message)}",
        UnauthorizedAccessException =>
            "サービスへのアクセスが拒否されました。別のユーザーで起動したサービスには接続できません。",
        OperationCanceledException => "操作を中断しました。",
        IOException => "サービスとの接続が切れました。再試行してください。",
        _ => LogUnexpected(ex),
    };

    /// <summary>
    /// Message for an exception that reached the dispatcher from an unknown
    /// place. Only a type the IPC client alone throws names the Service here:
    /// an <see cref="IOException"/> can just as well be a missing file. The
    /// caller logs the exception.
    /// </summary>
    public static string DescribeUnhandled(Exception ex) =>
        ex is ServiceUnavailableException or RpcException ? Describe(ex) : Unexpected;

    /// <summary>Message for a file that <c>uploadFile</c> did not send.</summary>
    public static string DescribeUploadFailure(Exception ex) => (ex as RpcException)?.Message switch
    {
        FileUploadFailure.UnknownTarget =>
            "送信先が、接続中または設定済みの PC ではありません。アドレスと接続状態を確認してください。",
        FileUploadFailure.Unreadable =>
            "ファイルを読み取れませんでした。ほかのアプリで開いていないか、読み取りの権限があるか確認してください。",
        FileUploadFailure.TooLarge => "100 MB を超えるファイルは送れません。",
        FileUploadFailure.Unreachable =>
            "相手の PC に接続できませんでした。アドレス、ポート (TCP 15100)、相手側のファイアウォールを確認してください。",
        FileUploadFailure.NotReceived =>
            "相手の PC がファイルを受け取りませんでした。相手と接続中か、セキュリティコードが同じか、相手側で保存できる状態か確認してください。",
        _ => Describe(ex),
    };

    private static string LogUnexpected(Exception ex)
    {
        AppErrorLog.Write("Unexpected error shown to the user", ex);
        return Unexpected;
    }

    /// <summary>
    /// Message for an unsuccessful <see cref="JoinResult"/>. Maps the reason
    /// strings the Service and the pairing server are known to send; anything
    /// else is shown with a leading "SomethingException: " removed.
    /// </summary>
    public static string DescribeJoinFailure(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "ペアリングできませんでした（理由は不明です）。";
        }

        if (reason.Contains("invitation code did not match", StringComparison.OrdinalIgnoreCase))
        {
            return "PIN が一致しませんでした。相手の PC に表示されている PIN を確認してください。PIN が正しい場合は、通信が中継されている可能性があります。";
        }

        if (reason.Contains("no pairing invitation is open", StringComparison.OrdinalIgnoreCase))
        {
            return "相手の PC で有効な PIN がありません（有効期限切れか、使用済み）。相手の PC で「PIN を発行」を押し直してください。";
        }

        if (reason.Contains("too many pairing attempts", StringComparison.OrdinalIgnoreCase))
        {
            return "ペアリングの試行が多すぎたため、この PIN は無効になりました。相手の PC で「PIN を発行」を押し直してください。";
        }

        if (reason.Contains("invitation was closed before pairing finished", StringComparison.OrdinalIgnoreCase))
        {
            return "ペアリングの途中で PIN が無効になりました（発行し直されたか、期限切れ）。相手の PC で「PIN を発行」を押し直してください。";
        }

        if (reason.Contains("pairing is not enabled", StringComparison.OrdinalIgnoreCase))
        {
            return "相手の PC で PIN が発行されていません。相手の PC の「ペアリング」ページで「PIN を発行」を押してください。";
        }

        if (reason.Contains("native transport is not initialized", StringComparison.OrdinalIgnoreCase))
        {
            return "この PC の otak-kvm (QUIC) 通信が起動していません。サービスを再起動してください。";
        }

        if (reason.StartsWith("FormatException", StringComparison.Ordinal))
        {
            return "相手のアドレスの形式が正しくありません。";
        }

        if (reason.StartsWith("QuicException", StringComparison.Ordinal)
            || reason.StartsWith("SocketException", StringComparison.Ordinal))
        {
            return "相手の PC に接続できませんでした。アドレス、ポート (UDP 15201)、相手側のファイアウォールを確認してください。";
        }

        // The joiner accepts any certificate while pairing, so this is the
        // inviter refusing ours at TLS: it has no invitation with attempts
        // left (#28).
        if (reason.StartsWith("AuthenticationException", StringComparison.Ordinal))
        {
            return "安全な接続を確立できませんでした（相手の PC が証明書を受け付けませんでした）。相手の PC に有効な PIN がない（有効期限切れ、使用済み、または試行回数の上限）可能性があります。相手の PC で「PIN を発行」を押し直してください。";
        }

        return $"ペアリングできませんでした: {StripExceptionPrefix(reason)}";
    }

    /// <summary>"FooException: text" → "text"; other strings unchanged.</summary>
    internal static string StripExceptionPrefix(string message)
    {
        var colon = message.IndexOf(": ", StringComparison.Ordinal);
        if (colon > 0)
        {
            var head = message[..colon];
            if (head.EndsWith("Exception", StringComparison.Ordinal) && !head.Contains(' '))
            {
                return message[(colon + 2)..];
            }
        }

        return message;
    }
}
