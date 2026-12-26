using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace OtakKvm.App.Updates;

/// <summary>GitHub answered that it takes no more requests for now.</summary>
internal sealed class GitHubBusyException(DateTimeOffset? retryAt) : Exception("GitHub limits the requests.")
{
    public DateTimeOffset? RetryAt { get; } = retryAt;
}

/// <summary>The downloaded file is not the one the release describes.</summary>
internal sealed class DamagedDownloadException(string message) : Exception(message);

/// <summary>
/// The two requests of an update (#86), without a sign-in: the latest release
/// and its MSI. Every wait is bounded; the connection is closed afterwards,
/// because an hour passes until the next one.
/// </summary>
internal sealed class GitHubReleases(Func<HttpMessageHandler>? handler = null, TimeProvider? time = null)
    : IUpdateSource
{
    private const int MaxAnswerBytes = 1024 * 1024;

    /// <summary>For the whole latest-release request, and for each silent stretch of a download.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The JSON of the latest release; null when none is published.</summary>
    public async Task<string?> GetLatestAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        client.Timeout = Patience;
        client.MaxResponseContentBufferSize = MaxAnswerBytes;
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease.Endpoint);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        ThrowIfRefused(response);
        return await response.Content.ReadAsStringAsync(ct);
    }

    /// <summary>
    /// Download the MSI to <paramref name="path"/> and check its size and
    /// SHA-256. The returned stream keeps the file readable for everyone and
    /// writable or deletable for no one: hold it until the installer is done,
    /// so what was checked is what gets installed. On failure no file is left.
    /// </summary>
    public async Task<FileStream> DownloadAsync(
        AvailableUpdate update, string path, IProgress<double> progress, CancellationToken ct)
    {
        try
        {
            await FetchAsync(update, path, progress, ct);

            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
                if (hash != update.Sha256)
                {
                    throw new DamagedDownloadException($"The SHA-256 of {update.FileName} is not the release's.");
                }

                return file;
            }
            catch
            {
                await file.DisposeAsync();
                throw;
            }
        }
        catch
        {
            UpdateFolder.TryDelete(path);
            throw;
        }
    }

    private async Task FetchAsync(AvailableUpdate update, string path, IProgress<double> progress, CancellationToken ct)
    {
        using var client = CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;   // bounded per read below
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            stalled.CancelAfter(Patience);
            using var response = await client.GetAsync(update.Download, HttpCompletionOption.ResponseHeadersRead, stalled.Token);
            ThrowIfRefused(response);

            await using var body = await response.Content.ReadAsStreamAsync(stalled.Token);
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, stalled.Token)) > 0)
            {
                stalled.CancelAfter(Patience);
                received += read;
                if (received > update.Size)
                {
                    break;
                }

                await file.WriteAsync(buffer.AsMemory(0, read), stalled.Token);
                progress.Report((double)received / update.Size);
            }

            if (received != update.Size)
            {
                throw new DamagedDownloadException($"{update.FileName} is not {update.Size} bytes long.");
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("GitHub stopped sending the update.", ex);
        }
    }

    private void ThrowIfRefused(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            throw new GitHubBusyException(RetryAt(response));
        }

        response.EnsureSuccessStatusCode();
    }

    private DateTimeOffset? RetryAt(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retry)
        {
            return retry.Date ?? _time.GetUtcNow() + retry.Delta;
        }

        return Header(response, "X-RateLimit-Remaining") == 0 && Header(response, "X-RateLimit-Reset") is { } reset
            && reset <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(reset)
            : null;
    }

    private static long? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
        && long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private HttpClient CreateClient()
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler());
        client.DefaultRequestHeaders.UserAgent.ParseAdd("otak-kvm");
        return client;
    }
}
