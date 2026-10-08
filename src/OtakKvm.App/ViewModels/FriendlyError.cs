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

        if (reason.Contains("PIN is unknown or expired", StringComparison.OrdinalIgnoreCase))
        {
            return "PIN が違うか、有効期限が切れています。相手の PC に表示されている PIN を確認してください。";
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

        if (reason.StartsWith("AuthenticationException", StringComparison.Ordinal))
        {
            return "安全な接続を確立できませんでした（証明書の検証に失敗しました）。";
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
