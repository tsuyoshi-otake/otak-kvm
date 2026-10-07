using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace OtakKvm.App.ViewModels;

/// <summary>
/// Mini log viewer. Tails the current day's Service log file under
/// <c>%ProgramData%\otak-kvm\logs\</c>, keeping only the most recent
/// <see cref="MaxLines"/> lines in memory so the UI stays responsive
/// even when the Service has been running for days.
/// </summary>
public sealed partial class LogViewModel : ObservableObject, IAutoRefreshable
{
    public const int MaxLines = 500;

    public void StartAutoRefresh() => _ = RefreshAsync();

    public void StopAutoRefresh() { }

    [ObservableProperty]
    private ObservableCollection<string> _lines = [];

    [ObservableProperty]
    private string _status = "ログディレクトリを読み込んでいません。";

    [ObservableProperty]
    private string _logDirectory = string.Empty;

    public LogViewModel()
    {
        LogDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "otak-kvm",
            "logs");
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        Lines.Clear();
        try
        {
            if (!Directory.Exists(LogDirectory))
            {
                Status = $"ログディレクトリが未作成: {LogDirectory}";
                return;
            }

            var latest = Directory.EnumerateFiles(LogDirectory, "service-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latest is null)
            {
                Status = "ログファイルなし (Service 未起動?)";
                return;
            }

            // Open sharing-compatible so Serilog can keep writing.
            await using var stream = new FileStream(
                latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);

            var allLines = new List<string>();
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                allLines.Add(line);
            }

            var tail = allLines.Count > MaxLines
                ? allLines.Skip(allLines.Count - MaxLines)
                : allLines;
            foreach (var l in tail)
            {
                Lines.Add(l);
            }

            Status = $"{latest} から最新 {Lines.Count} 行を表示中。";
        }
        catch (Exception ex)
        {
            Status = $"読込失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            if (Directory.Exists(LogDirectory))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = LogDirectory,
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
            // best-effort
        }
    }
}
