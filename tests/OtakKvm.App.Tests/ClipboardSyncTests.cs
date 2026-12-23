using System.IO;
using OtakKvm.App.ClipboardSharing;

namespace OtakKvm.App.Tests;

/// <summary>
/// The App half of clipboard sharing, driven through a fake clipboard and a
/// fake Service: local copies go out once, peer content is applied, and
/// applied content never bounces back to the peers.
/// </summary>
public sealed class ClipboardSyncTests
{
    private sealed class Fakes
    {
        public ClipboardContent? Clipboard;
        public bool ClipboardLocked;
        public bool ServiceDown;
        public bool ServiceRefuses;
        public List<ClipboardContent> Published { get; } = [];
        public ClipboardSync? Sync;

        // Set to raise the clipboard-change notification from inside the
        // write, the way WM_CLIPBOARDUPDATE can arrive while applying.
        public bool NotifyDuringWrite;
        public Task<bool>? NotificationDuringWrite;

        public ClipboardSync Create()
        {
            Sync = new ClipboardSync(
                () => Task.FromResult(ClipboardLocked ? null : Clipboard),
                content =>
                {
                    if (ClipboardLocked)
                    {
                        return Task.FromResult(false);
                    }

                    Clipboard = content;
                    if (NotifyDuringWrite)
                    {
                        NotificationDuringWrite = Sync!.OnLocalClipboardChangedAsync();
                    }

                    return Task.FromResult(true);
                },
                content =>
                {
                    if (ServiceDown)
                    {
                        throw new IOException("pipe closed");
                    }

                    if (ServiceRefuses)
                    {
                        return Task.FromResult(false);
                    }

                    Published.Add(content);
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
        f.Clipboard = new ClipboardText("copied");

        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();

        f.Published.ShouldBe([new ClipboardText("copied")]);
    }

    [Fact]
    public async Task RemoteText_IsApplied_AndItsChangeNotificationIsNotEchoed()
    {
        var f = new Fakes();
        using var sync = f.Create();

        (await sync.ApplyRemoteAsync(new ClipboardText("from peer"))).ShouldBeTrue();
        f.Clipboard.ShouldBe(new ClipboardText("from peer"));

        // WM_CLIPBOARDUPDATE for our own write arrives afterwards.
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();
        f.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task ChangeNotificationRacingTheApply_IsNotEchoed()
    {
        var f = new Fakes { NotifyDuringWrite = true };
        using var sync = f.Create();

        (await sync.ApplyRemoteAsync(new ClipboardText("from peer"))).ShouldBeTrue();
        (await f.NotificationDuringWrite.ShouldNotBeNull()).ShouldBeFalse();

        f.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task NewLocalCopyAfterRemoteText_IsPublished()
    {
        var f = new Fakes();
        using var sync = f.Create();
        await sync.ApplyRemoteAsync(new ClipboardText("from peer"));

        f.Clipboard = new ClipboardText("my own copy");
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();

        f.Published.ShouldBe([new ClipboardText("my own copy")]);
    }

    [Fact]
    public async Task ServiceUnreachable_DoesNotThrow_AndTheSameTextIsRetriedNextTime()
    {
        var f = new Fakes { ServiceDown = true, Clipboard = new ClipboardText("copied") };
        using var sync = f.Create();

        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();

        f.ServiceDown = false;
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();
        f.Published.ShouldBe([new ClipboardText("copied")]);
    }

    [Fact]
    public async Task ServiceRefusal_IsNotRememberedAsShared()
    {
        var f = new Fakes { ServiceRefuses = true, Clipboard = new ClipboardText("copied") };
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
        (await sync.ApplyRemoteAsync(new ClipboardText("x"))).ShouldBeFalse();
        f.Published.ShouldBeEmpty();
    }

    // Two arrays with the same bytes, as two reads of one clipboard give.
    private static ClipboardImage Image(byte seed) => new([seed, 2, 3]);

    [Fact]
    public async Task LocalImage_IsPublishedOnce_EvenWhenTheChangeRepeats()
    {
        var f = new Fakes { Clipboard = Image(1) };
        using var sync = f.Create();

        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();
        f.Clipboard = Image(1);
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();
        f.Clipboard = Image(9);
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();

        f.Published.Count.ShouldBe(2);
    }

    [Fact]
    public async Task RemoteImage_IsApplied_AndIsNotEchoed()
    {
        var f = new Fakes();
        using var sync = f.Create();
        var image = Image(1);

        (await sync.ApplyRemoteAsync(image)).ShouldBeTrue();
        f.Clipboard.ShouldBeSameAs(image);
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeFalse();

        f.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task TextSharedBeforeAnImage_IsPublishedWhenCopiedAgain()
    {
        var f = new Fakes { Clipboard = new ClipboardText("copied") };
        using var sync = f.Create();
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();
        await sync.ApplyRemoteAsync(Image(1));

        f.Clipboard = new ClipboardText("copied");
        (await sync.OnLocalClipboardChangedAsync()).ShouldBeTrue();
    }
}
