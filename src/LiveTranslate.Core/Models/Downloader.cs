using System.Net;
using System.Net.Http.Headers;

namespace LiveTranslate.Core.Models;

public static class Downloader
{
    public static HttpClient Http { get; } = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LiveTranslate/1.0");
        return client;
    }

    /// <summary>
    /// Downloads to <paramref name="destination"/>, resuming a partial download and retrying dropped connections.
    /// </summary>
    public static async Task DownloadAsync(string url, string destination, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        var failures = 0;
        while (true)
        {
            var before = PartLength(destination);
            try
            {
                await AttemptAsync(url, destination, progress, ct).ConfigureAwait(false);
                return;
            }
            // A missing or forbidden file will not fix itself; everything else on the network might.
            catch (Exception ex) when (!ct.IsCancellationRequested
                && (ex is IOException || ex is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError }))
            {
                // Only give up after repeated attempts that got nowhere.
                failures = PartLength(destination) > before + 1_048_576 ? 1 : failures + 1;
                Log.Write($"Download interrupted ({failures}) for {url}: {ex.Message}");
                if (failures >= 6) throw;
                await Task.Delay(TimeSpan.FromSeconds(failures * 2), ct).ConfigureAwait(false);
            }
        }
    }

    private static long PartLength(string destination)
    {
        var info = new FileInfo(destination + ".part");
        return info.Exists ? info.Length : 0;
    }

    private static async Task AttemptAsync(string url, string destination, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        var part = destination + ".part";
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The partial file does not match the server's copy; start over.
            File.Delete(part);
            await AttemptAsync(url, destination, progress, ct).ConfigureAwait(false);
            return;
        }
        response.EnsureSuccessStatusCode();

        var resumed = response.StatusCode == HttpStatusCode.PartialContent;
        if (!resumed) have = 0;
        var total = response.Content.Headers.ContentLength is { } length ? length + have : -1;

        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var target = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
        {
            var buffer = new byte[1 << 20];
            var done = have;
            var lastReport = 0L;
            while (true)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(TimeSpan.FromSeconds(60));
                int read;
                try { read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("Download stalled. Try again to resume it.");
                }
                if (read == 0) break;
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                if (Environment.TickCount64 - lastReport > 200)
                {
                    lastReport = Environment.TickCount64;
                    progress?.Report((done, total));
                }
            }
            progress?.Report((done, total));
            if (total > 0 && done != total)
                throw new IOException($"Download incomplete ({done} of {total} bytes). Try again to resume it.");
        }

        File.Move(part, destination, overwrite: true);
    }
}
