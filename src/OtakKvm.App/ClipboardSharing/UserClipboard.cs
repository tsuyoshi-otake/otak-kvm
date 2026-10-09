using System.Runtime.InteropServices;
using System.Windows;

namespace OtakKvm.App.ClipboardSharing;

/// <summary>
/// Text access to the user's clipboard through WPF. Must be called on the
/// UI (STA) thread. Another process often holds the clipboard open for a
/// moment, so each access retries briefly before giving up.
/// </summary>
internal static class UserClipboard
{
    private const int Attempts = 5;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    // Formats apps (password managers, Windows' own clipboard history rules)
    // set to ask clipboard monitors to leave the content alone.
    private static readonly string[] DoNotShareFormats =
    [
        "ExcludeClipboardContentFromMonitorProcessing",
        "Clipboard Viewer Ignore",
    ];

    /// <summary>
    /// Current text, or null when the clipboard holds no text, asks not to
    /// be monitored, or stayed locked through every attempt.
    /// </summary>
    public static async Task<string?> ReadTextAsync()
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                var data = System.Windows.Clipboard.GetDataObject();
                if (data is null)
                {
                    return null;
                }

                foreach (var format in DoNotShareFormats)
                {
                    if (data.GetDataPresent(format))
                    {
                        return null;
                    }
                }

                return data.GetDataPresent(DataFormats.UnicodeText)
                    ? data.GetData(DataFormats.UnicodeText) as string
                    : null;
            }
            catch (COMException) when (attempt < Attempts)
            {
                await Task.Delay(RetryDelay).ConfigureAwait(true);
            }
            catch (COMException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>Puts <paramref name="text"/> on the clipboard; false when it stayed locked.</summary>
    public static async Task<bool> WriteTextAsync(string text)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                // copy: true keeps the text available after the App exits.
                System.Windows.Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), copy: true);
                return true;
            }
            catch (COMException) when (attempt < Attempts)
            {
                await Task.Delay(RetryDelay).ConfigureAwait(true);
            }
            catch (COMException)
            {
                return false;
            }
        }

        return false;
    }
}
