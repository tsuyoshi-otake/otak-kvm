using System.Windows;
using Wpf.Ui.Controls;

namespace OtakKvm.App.ViewModels;

/// <summary>One confirmation question shown before an action that is hard to undo.</summary>
/// <param name="Title">Dialog title, e.g. "ペアリングを解除".</param>
/// <param name="Message">What will happen, in one or two sentences.</param>
/// <param name="PrimaryText">Label of the confirming button; names the action ("解除する"), never just "OK".</param>
/// <param name="IsDestructive">Paints the confirming button red.</param>
public sealed record PromptRequest(string Title, string Message, string PrimaryText, bool IsDestructive);

/// <summary>
/// Asks the user to confirm before a destructive action (removing a pairing,
/// restarting the Service, exiting, discarding unsaved edits). ViewModels
/// await <see cref="ConfirmAsync"/> and act only on <c>true</c>; tests
/// replace the dialog through <see cref="Use"/>.
/// </summary>
public static class UserPrompt
{
    private static readonly AsyncLocal<Func<PromptRequest, Task<bool>>?> Override = new();

    /// <summary>
    /// True when the user chose the confirming button; false for Cancel,
    /// closing the dialog, or when no UI is available.
    /// </summary>
    public static Task<bool> ConfirmAsync(
        string title, string message, string primaryText, bool isDestructive = false)
    {
        var request = new PromptRequest(title, message, primaryText, isDestructive);
        return Override.Value is { } handler ? handler(request) : ShowAsync(request);
    }

    /// <summary>Test seam: answer prompts raised on this async flow with <paramref name="handler"/>.</summary>
    internal static IDisposable Use(Func<PromptRequest, Task<bool>> handler)
    {
        var previous = Override.Value;
        Override.Value = handler;
        return new Restore(() => Override.Value = previous);
    }

    private static async Task<bool> ShowAsync(PromptRequest request)
    {
        if (Application.Current is null)
        {
            return false;
        }

        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = request.Title,
            Content = request.Message,
            PrimaryButtonText = request.PrimaryText,
            CloseButtonText = "キャンセル",
            PrimaryButtonAppearance = request.IsDestructive
                ? ControlAppearance.Danger
                : ControlAppearance.Primary,
        };

        if (Application.Current.MainWindow is { IsVisible: true } owner)
        {
            box.Owner = owner;
            box.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        var result = await box.ShowDialogAsync();
        return result == Wpf.Ui.Controls.MessageBoxResult.Primary;
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
