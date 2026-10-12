namespace OtakKvm.Ipc;

/// <summary>
/// The MWB rule for a shared security code, enforced by both the App (to
/// explain the problem) and the Service (so a request that skips the App
/// cannot store or start with a weak code).
/// </summary>
public static class SecurityCodeRules
{
    /// <summary>MWB refuses shorter codes.</summary>
    public const int MinLength = 16;

    /// <summary>
    /// True when <paramref name="code"/> may be used: at least
    /// <see cref="MinLength"/> printable ASCII characters and not only
    /// spaces. Null or empty is not a code (the MWB listener stays off) and
    /// is reported by <see cref="IsUnset"/>, not here.
    /// </summary>
    public static bool IsAcceptable([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? code) =>
        !string.IsNullOrEmpty(code)
        && code.Length >= MinLength
        && !string.IsNullOrWhiteSpace(code)
        && code.All(ch => ch is >= ' ' and <= '~');

    /// <summary>True when no code is configured.</summary>
    public static bool IsUnset([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] string? code) => string.IsNullOrEmpty(code);
}
