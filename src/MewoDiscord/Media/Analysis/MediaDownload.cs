using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media.Analysis;

internal static class MediaDownload
{
    private const int DownloadTimeoutSeconds = 120;

    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(DownloadTimeoutSeconds)
    };

    internal static readonly HttpClient ChatHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    internal static bool AnimationHost(string host) => host is
        "media.tenor.com" or "media1.tenor.com" or "media2.tenor.com" or "media3.tenor.com" or "media4.tenor.com" or "c.tenor.com" or
        "static.klipy.com" or "static1.klipy.com" or "static2.klipy.com" or "media.klipy.com" or
        "media.giphy.com" or "media0.giphy.com" or "media1.giphy.com" or "media2.giphy.com" or "media3.giphy.com" or "media4.giphy.com" or "i.giphy.com";

    internal static bool Allowed(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0)
        {
            return false;
        }

        return AnimationHost(uri.Host) || uri.Host is "cdn.discordapp.com" or "media.discordapp.net" or "video.twimg.com" or "pbs.twimg.com"
            or "cdn-telegram.org" or "telesco.pe" ||
            uri.Host.EndsWith(".cdn-telegram.org", StringComparison.Ordinal) ||
            uri.Host.EndsWith(".telesco.pe", StringComparison.Ordinal) ||
            uri.Host.EndsWith(".discordapp.net", StringComparison.Ordinal);
    }

    internal static async Task<bool> DownloadAsync(string url, string path, long maxBytes)
        => await SaveAsync(_http, url, path, maxBytes, TimeSpan.FromSeconds(DownloadTimeoutSeconds)) == null;

    internal static async Task<string?> SaveAsync(HttpClient client, string url, string path, long maxBytes, TimeSpan timeout,
        VideoDownloadBudget? budget = null)
    {
        try
        {
            // С ResponseHeadersRead тайм-аут HttpClient не охватывает чтение тела ответа.
            using var cts = new CancellationTokenSource(timeout);

            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                return "download failed";
            }

            if (response.Content.Headers.ContentLength > maxBytes)
            {
                return "source size limit";
            }

            await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
            await using var target = File.Create(path);

            var buffer = new byte[81920];
            var total = 0L;
            int read;

            while ((read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, maxBytes - total + 1)), cts.Token)) > 0)
            {
                total += read;
                budget?.Consume(read);

                if (total > maxBytes)
                {
                    return "source size limit";
                }

                await target.WriteAsync(buffer.AsMemory(0, read));
            }

            return total > 0 ? null : "download failed";
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось скачать файл: {ErrorType}", ex.GetType().Name);
            return "download failed";
        }
    }
}

internal sealed class VideoDownloadBudget(long bytes = VideoAnalyzer.MaxBytes)
{
    internal long Remaining { get; private set; } = bytes;

    internal void Consume(int bytes) => Remaining = Math.Max(0, Remaining - bytes);
}
