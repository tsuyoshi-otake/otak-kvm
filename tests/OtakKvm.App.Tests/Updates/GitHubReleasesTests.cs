using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using OtakKvm.App.Updates;

namespace OtakKvm.App.Tests.Updates;

public sealed class GitHubReleasesTests : IDisposable
{
    private static readonly byte[] Msi = RandomNumberGenerator.GetBytes(300_001);
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 3, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static AvailableUpdate UpdateOf(byte[] content) => new(
        new Version(0, 1, 16),
        new Uri("https://github.com/tsuyoshi-otake/otak-kvm/releases/download/v0.1.16/otak-kvm-0.1.16.msi"),
        content.Length,
        Convert.ToHexStringLower(SHA256.HashData(content)));

    private static GitHubReleases Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new(() => new FakeGitHub(answer), new SetClock(Now));

    private static HttpResponseMessage Bytes(byte[] content) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    private static Task<FileStream> Download(GitHubReleases source, string path) =>
        source.DownloadAsync(UpdateOf(Msi), path, new Progress<double>(), TestContext.Current.CancellationToken);

    [Fact]
    public async Task TheLatestRelease_IsAskedWithoutAnythingAboutTheUser()
    {
        HttpRequestMessage? seen = null;
        var source = Answering(r =>
        {
            seen = r;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });

        (await source.GetLatestAsync(TestContext.Current.CancellationToken)).ShouldBe("{}");

        seen.ShouldNotBeNull().RequestUri!.AbsoluteUri
            .ShouldBe("https://api.github.com/repos/tsuyoshi-otake/otak-kvm/releases/latest");
        seen.Headers.UserAgent.ToString().ShouldBe("otak-kvm");
        seen.Headers.Authorization.ShouldBeNull();
    }

    [Fact]
    public async Task NoPublishedRelease_IsNull() =>
        (await Answering(_ => new HttpResponseMessage(HttpStatusCode.NotFound))
            .GetLatestAsync(TestContext.Current.CancellationToken)).ShouldBeNull();

    [Fact]
    public async Task AServerError_IsAFailure_NotANoRelease() =>
        await Should.ThrowAsync<HttpRequestException>(
            Answering(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))
                .GetLatestAsync(TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("Retry-After", "120", 120)]
    [InlineData("X-RateLimit-Reset", "+300", 300)]
    [InlineData(null, null, null)]
    public async Task ALimit_SaysWhenToComeBack(string? header, string? value, int? seconds)
    {
        var source = Answering(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (header == "X-RateLimit-Reset")
            {
                response.Headers.Add("X-RateLimit-Remaining", "0");
                value = (Now.ToUnixTimeSeconds() + 300).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (header is not null)
            {
                response.Headers.TryAddWithoutValidation(header, value);
            }

            return response;
        });

        var busy = await Should.ThrowAsync<GitHubBusyException>(
            source.GetLatestAsync(TestContext.Current.CancellationToken));

        busy.RetryAt.ShouldBe(seconds is { } s ? Now.AddSeconds(s) : null);
    }

    [Fact]
    public async Task ADownload_IsTheReleasesFile_AndNobodyCanChangeItWhileItIsHeld()
    {
        var path = _folder.Updates.PrepareFor(UpdateOf(Msi));

        await using (await Download(Answering(_ => Bytes(Msi)), path))
        {
            // As Windows Installer opens it: reading, sharing only reads.
            await using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                reader.Length.ShouldBe(Msi.Length);
            }

            Should.Throw<IOException>(() => File.WriteAllText(path, "other"));
            Should.Throw<IOException>(() => File.Delete(path));
            Should.Throw<IOException>(() => File.Move(path, path + ".old"));
        }

        File.ReadAllBytes(path).ShouldBe(Msi);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("short")]
    [InlineData("long")]
    [InlineData("empty")]
    public async Task ADamagedDownload_IsRefused_AndLeavesNoFile(string kind)
    {
        byte[] content = kind switch
        {
            "changed" => [.. Msi[..^1], (byte)(Msi[^1] ^ 1)],
            "short" => Msi[..^1],
            "long" => [.. Msi, 0],
            _ => [],
        };
        var path = _folder.Updates.PrepareFor(UpdateOf(Msi));

        await Should.ThrowAsync<DamagedDownloadException>(Download(Answering(_ => Bytes(content)), path));

        _folder.Files.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedDownload_LeavesNoFile()
    {
        var path = _folder.Updates.PrepareFor(UpdateOf(Msi));

        await Should.ThrowAsync<HttpRequestException>(
            Download(Answering(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), path));

        _folder.Files.ShouldBeEmpty();
    }

    private sealed class FakeGitHub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(answer(request));
    }
}
