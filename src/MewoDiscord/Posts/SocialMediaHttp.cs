using System.Net;
using System.Net.Sockets;

using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts;

// При превышении лимита возвращается только размер файла.
public record MediaDownload(MemoryStream? Content, long SizeBytes);

public static class SocialMediaHttp
{
    private const int RequestTimeoutSeconds = 20;
    private const int DownloadTimeoutSeconds = 120;
    private const int MaxPageBytes = 10 * 1024 * 1024;

    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36";

    public static readonly HttpClient Http = CreateClient();

    public static async Task<MediaDownload?> TryDownloadAsync(string url, ulong maxBytes)
    {
        if (!IsSafeUrl(url))
        {
            return null;
        }

        try
        {
            // При ResponseHeadersRead тайм-аут HttpClient действует только до получения заголовков.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(DownloadTimeoutSeconds));

            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.EnsureSuccessStatusCode();

            var declaredSize = response.Content.Headers.ContentLength;

            if (declaredSize > (long)maxBytes)
            {
                return new MediaDownload(null, declaredSize.Value);
            }

            await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new MemoryStream();
            var chunk = new byte[81920];
            long total = 0;

            while (true)
            {
                var read = await source.ReadAsync(chunk, cts.Token);

                if (read == 0)
                {
                    break;
                }

                total += read;

                if (total > (long)maxBytes)
                {
                    await buffer.DisposeAsync();
                    return new MediaDownload(null, total);
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read));
            }

            buffer.Position = 0;
            return new MediaDownload(buffer, total);
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось скачать медиа: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    public static async Task<long?> TryGetSizeAsync(string url)
    {
        if (!IsSafeUrl(url))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await Http.SendAsync(request);
            response.EnsureSuccessStatusCode();

            return response.Content.Headers.ContentLength;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Не удалось узнать размер: {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    // Проверяем адрес из разметки виджета до запроса. DNS и перенаправления здесь не проверяются.
    internal static bool IsSafeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            LogUnsafe("адрес не разбирается");
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            LogUnsafe("схема не http(s)");
            return false;
        }

        var host = uri.DnsSafeHost;

        if (!host.Contains('.') && !host.Contains(':'))
        {
            LogUnsafe("внутреннее имя хоста");
            return false;
        }

        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localdomain", StringComparison.OrdinalIgnoreCase))
        {
            LogUnsafe("внутренний домен");
            return false;
        }

        if (IPAddress.TryParse(host, out var address) && IsPrivate(address))
        {
            LogUnsafe("приватный адрес");
            return false;
        }

        return true;
    }

    private static void LogUnsafe(string reason) =>
        BotLogger.Warning("Загрузка запрещена: {Reason}", reason);

    private static bool IsPrivate(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6UniqueLocal
                || (address.IsIPv4MappedToIPv6 && IsPrivate(address.MapToIPv4()));
        }

        var octets = address.GetAddressBytes();

        return octets[0] switch
        {
            10 => true,
            127 => true,
            169 => octets[1] == 254,
            172 => octets[1] >= 16 && octets[1] <= 31,
            192 => octets[1] == 168,
            _ => false
        };
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds),
            MaxResponseContentBufferSize = MaxPageBytes
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        return client;
    }
}
