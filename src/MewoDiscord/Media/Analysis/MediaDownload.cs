using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media.Analysis;

internal static class MediaDownload
{
    private const int DownloadTimeoutSeconds = 120;

    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(DownloadTimeoutSeconds)
    };

    internal static async Task<bool> DownloadAsync(string url, string path, long maxBytes)
    {
        try
        {
            // С ResponseHeadersRead тайм-аут HttpClient не охватывает чтение тела ответа.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(DownloadTimeoutSeconds));

            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength > maxBytes)
            {
                return false;
            }

            await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
            await using var target = File.Create(path);

            var buffer = new byte[81920];
            var total = 0L;
            int read;

            while ((read = await source.ReadAsync(buffer, cts.Token)) > 0)
            {
                total += read;

                if (total > maxBytes)
                {
                    return false;
                }

                await target.WriteAsync(buffer.AsMemory(0, read));
            }

            return total > 0;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось скачать файл: {ErrorType}", ex.GetType().Name);
            return false;
        }
    }
}
