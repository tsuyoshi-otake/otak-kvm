using System.IO;
using OtakKvm.App.ClipboardSharing;

namespace OtakKvm.App.Tests;

/// <summary>
/// The App half of clipboard sharing, driven through a fake clipboard and a
/// fake Service: local copies go out once, peer text is applied, and applied
/// text never bounces back to the peers.
/// </summary>
public sealed class ClipboardSyncTests
{
    private sealed class Fakes
    {
        public string? Clipboard;
        public bool ClipboardLocked;
        public bool ServiceDown;
        public bool ServiceRefuses;
        public List<string> Published { get; } = [];
        public ClipboardSync? Sync;

        // Set to raise the clipboard-change notification from inside the
        // write, the way WM_CLIPBOARDUPDATE can arrive while applying.
        public bool NotifyDuringWrite;
        public Task<bool>? NotificationDuringWrite;

        public ClipboardSync Create()
        {
            Sync = new ClipboardSync(
                () => Task.FromResult(ClipboardLocked ? null : Clipboard),
                text =>
                {
                    if (ClipboardLocked)
                    {
                        return Task.FromResult(false);
                    }

                    Clipboard = text;
                    if (NotifyDuringWrite)
                    {
                        NotificationDuringWrite = Sync!.OnLocalClipboardChangedAsync();
                    }

                    return Task.FromResult(true);
                },
                text =>
                {
                    if (ServiceDown)
                    {
                        throw new IOException("pipe closed");
                    }

                    if (ServiceRefuses)
                    {
                        return Task.FromResult(false);
                    }

                    Published.Add(text);
                    return Task.FromResult(true);
                });
            return Sync;
        }
    }

    [Fact]
    public async Task LocalCopy_IsPublishedOnce_EvenWhenTheChangeRepeats()
    {
        var f = new Fakes();
        using var sync = f.Create();
        f.Clipboard = "copied";

        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();

        f.Published.ShouldBe(["copied"]);
    }

    [Fact]
    public async Task RemoteText_IsApplied_AndItsChangeNotificationIsNotEchoed()
    {
        var f = new Fakes();
        using var sync = f.Create();

        (await sync.ApplyRemoteAsync("from peer")).ShouldBeTrue();
        f.Clipboard.ShouldBe("from peer");

        // WM_CLIPBOARDUPDATE for our own write arrives afterwards.
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();
        f.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task ChangeNotificationRacingTheApply_IsNotEchoed()
    {
        var f = new Fakes { NotifyDuringWrite = true };
        using var sync = f.Create();

        (await sync.ApplyRemoteAsync("from peer")).ShouldBeTrue();
        (await f.NotificationDuringWrite.ShouldNotBeNull()).ShouldBeFalse();

        f.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task NewLocalCopyAfterRemoteText_IsPublished()
    {
        var f = new Fakes();
        using var sync = f.Create();
        await sync.ApplyRemoteAsync("from peer");

        f.Clipboard = "my own copy";
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();

        f.Published.ShouldBe(["my own copy"]);
    }

    [Fact]
    public async Task ServiceUnreachable_DoesNotThrow_AndTheSameTextIsRetriedNextTime()
    {
        var f = new Fakes { ServiceDown = true, Clipboard = "copied" };
        using var sync = f.Create();

        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();

        f.ServiceDown = false;
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();
        f.Published.ShouldBe(["copied"]);
    }

    [Fact]
    public async Task ServiceRefusal_IsNotRememberedAsShared()
    {
        var f = new Fakes { ServiceRefuses = true, Clipboard = "copied" };
        using var sync = f.Create();

        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();

        f.ServiceRefuses = false;
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task NoTextOnTheClipboard_PublishesNothing()
    {
        var f = new Fakes { ClipboardLocked = true };
        using var sync = f.Create();

        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();
        (await sync.ApplyRemoteAsync("x")).ShouldBeFalse();
        f.Published.ShouldBeEmpty();
    }
}
