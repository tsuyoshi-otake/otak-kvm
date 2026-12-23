namespace OtakKvm.App.ViewModels;

/// <summary>One choice in an MWB compat selector: the stored value and what the user sees.</summary>
public sealed record LegacyCompatOption(string Value, string Label);

/// <summary>
/// The single mapping from the Service's MWB compat names (the names of
/// <c>OtakKvm.Transport.Legacy.Crypto.MwbCompat</c>, carried as strings over
/// IPC and in profiles) to what the user sees. The App does not reference
/// the Legacy transport, so the names are repeated here; keep them in step.
/// </summary>
public static class LegacyCompatPresentation
{
    public const string Garage = "Garage";
    public const string PowerToys = "PowerToys";
    public const string PowerToysSalted = "PowerToysSalted";
    public const string PowerToysAuthenticated = "PowerToysAuthenticated";

    /// <summary>Choices for the profile-wide compat mode.</summary>
    public static IReadOnlyList<LegacyCompatOption> Options { get; } =
    [
        new(Garage, Label(Garage)),
        new(PowerToys, Label(PowerToys)),
        new(PowerToysSalted, Label(PowerToysSalted)),
        new(PowerToysAuthenticated, Label(PowerToysAuthenticated)),
    ];

    /// <summary>
    /// Choices for one outbound peer: an empty value means "use the
    /// profile-wide mode" (stored as no override).
    /// </summary>
    public static IReadOnlyList<LegacyCompatOption> PeerOptions { get; } =
        [new(string.Empty, "共通の設定"), .. Options];

    /// <summary>
    /// Japanese label for a compat name. Unknown names (a newer Service)
    /// are shown verbatim; null or empty shows a dash.
    /// </summary>
    public static string Label(string? compat) => compat switch
    {
        Garage => "Garage 2.2.1",
        PowerToys => "PowerToys 0.100 以前",
        PowerToysSalted => "PowerToys 0.101〜0.102",
        PowerToysAuthenticated => "PowerToys 0.103 以降",
        null or "" => "—",
        _ => compat,
    };
}
