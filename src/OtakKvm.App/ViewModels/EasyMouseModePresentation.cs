namespace OtakKvm.App.ViewModels;

/// <summary>One choice in the Easy Mouse selector: the Service's mode name and what the user sees.</summary>
public sealed record EasyMouseModeOption(string Value, string Label);

/// <summary>
/// The single mapping from the Service's Easy Mouse mode names (the names of
/// <c>OtakKvm.Input.State.EasyMouseMode</c>, carried as strings over IPC,
/// #48) to what the user sees. The App does not reference the Input
/// project, so the names are repeated here; keep them in step.
/// </summary>
public static class EasyMouseModePresentation
{
    public const string Enable = "Enable";
    public const string Ctrl = "Ctrl";
    public const string Shift = "Shift";
    public const string Disable = "Disable";

    /// <summary>The choices, in the order of <c>EasyMouseMode</c>.</summary>
    public static IReadOnlyList<EasyMouseModeOption> Options { get; } =
    [
        new(Disable, "切り替えない（ホットキーでは切り替えられます）"),
        new(Enable, "常に切り替える"),
        new(Ctrl, "Ctrl を押している間だけ切り替える"),
        new(Shift, "Shift を押している間だけ切り替える"),
    ];

    /// <summary>
    /// The choice for <paramref name="mode"/>, ignoring case; null for null
    /// or a name this App does not know (a newer Service).
    /// </summary>
    public static EasyMouseModeOption? Find(string? mode) =>
        Options.FirstOrDefault(o => string.Equals(o.Value, mode, StringComparison.OrdinalIgnoreCase));
}
