using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using OtakKvm.Core.Diagnostics;
using OtakKvm.Input.Interop;

namespace OtakKvm.Input.Injection;

/// <summary>
/// Delivers a peer's Ctrl+Alt+Del as the real secure attention sequence.
/// Windows ignores Ctrl+Alt+Del made of injected key strokes, so the only
/// route is <c>SendSAS</c>, which Winlogon honours for a LocalSystem
/// caller only when the <c>SoftwareSASGeneration</c> policy allows
/// services (value 1 or 3). The installer does not change that policy;
/// an administrator has to opt in.
/// </summary>
/// <remarks>
/// The policy is read on every request: it is a rare, user-driven event
/// and the administrator may set the policy while the agent runs.
/// </remarks>
public sealed class SoftwareSas
{
    private const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string PolicyValueName = "SoftwareSASGeneration";

    private readonly ILogger _logger;
    private readonly Func<int?> _readPolicy;
    private readonly Action _sendSas;

    /// <param name="logger">Receives <see cref="KvmLogEvents.SecureAttentionRequested"/>.</param>
    /// <param name="readPolicy">Test seam; defaults to the HKLM policy value (<see langword="null"/> when absent).</param>
    /// <param name="sendSas">Test seam; defaults to <c>SendSAS(FALSE)</c>.</param>
    public SoftwareSas(ILogger? logger = null, Func<int?>? readPolicy = null, Action? sendSas = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _readPolicy = readPolicy ?? ReadPolicyFromRegistry;
        _sendSas = sendSas ?? (() => NativeMethods.SendSAS(asUser: false));
    }

    /// <summary>
    /// True when the policy lets a service generate the SAS. When it does
    /// not, logs <see cref="KvmLogEvents.SecureAttentionRequested"/> with
    /// Result=PolicyNotSet so the administrator sees why nothing happened.
    /// </summary>
    public bool IsPermitted()
    {
        var policy = SafeReadPolicy();
        if (AllowsServices(policy))
        {
            return true;
        }

        _logger.LogWarning(
            KvmLogEvents.SecureAttentionRequested,
            "A peer sent Ctrl+Alt+Del but SendSAS was not called: {Result} (SoftwareSASGeneration={PolicyValue}; set it to 1 or 3 to let services generate it)",
            "PolicyNotSet",
            policy ?? -1);
        return false;
    }

    /// <summary>
    /// Call <c>SendSAS</c>. Returns <see langword="false"/> when the call
    /// threw (for example sas.dll missing); <c>SendSAS</c> reports nothing
    /// else, so <see langword="true"/> means "asked", not "shown".
    /// </summary>
    public bool Send()
    {
        var policy = SafeReadPolicy() ?? -1;
        try
        {
            _sendSas();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                KvmLogEvents.SecureAttentionRequested,
                ex,
                "A peer sent Ctrl+Alt+Del and SendSAS failed: {Result} (SoftwareSASGeneration={PolicyValue})",
                "Failed",
                policy);
            return false;
        }

        _logger.LogInformation(
            KvmLogEvents.SecureAttentionRequested,
            "A peer sent Ctrl+Alt+Del; SendSAS called: {Result} (SoftwareSASGeneration={PolicyValue})",
            "Sent",
            policy);
        return true;
    }

    /// <summary>1 = services, 3 = services and Ease of Access applications.</summary>
    public static bool AllowsServices(int? policy) => policy is 1 or 3;

    private int? SafeReadPolicy()
    {
        try
        {
            return _readPolicy();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static int? ReadPolicyFromRegistry()
    {
        using var key = Registry.LocalMachine.OpenSubKey(PolicyKey);
        return key?.GetValue(PolicyValueName) is int value ? value : null;
    }
}
