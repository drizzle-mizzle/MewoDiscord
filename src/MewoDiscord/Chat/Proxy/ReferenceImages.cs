using System.Net;
using System.Net.Sockets;
using System.Text;
using AngleSharp.Html.Parser;
using Discord;
using Discord.WebSocket;
using MewoDiscord.Chat.History;
using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed class ReferenceImages(Func<string, string?> avatar,
    Func<string, CancellationToken, Task<IReadOnlyList<WebPhoto>>>? search, HttpClient? client = null)
{
    private const int ImageLimit = 2 * 1024 * 1024;
    private readonly Dictionary<string, string> _loaded = [];
    private readonly List<string> _attachments = [];
    private static readonly HttpClient _publicHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = ConnectPublicAsync,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    });

    internal static ReferenceImages ForMessage(SocketUserMessage message, IUser? quoted = null, ChannelHistory? history = null)
    {
        var names = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        var urls = new Dictionary<ulong, string>();
        foreach (var user in message.MentionedUsers.Append(message.Author).Append(quoted).OfType<IUser>().DistinctBy(u => u.Id))
        {
            DiscordMentions.Allow(names, DiscordMentions.DisplayNameOf(user), user.Id);
            urls[user.Id] = user.GetDisplayAvatarUrl(ImageFormat.Png, 512) ?? user.GetDefaultAvatarUrl();
        }

        string? Resolve(string user)
        {
            var id = user == "self" ? message.Author.Id : ulong.TryParse(user, out var supplied)
                ? supplied : names.GetValueOrDefault(user.TrimStart('@'));
            if (urls.TryGetValue(id, out var url))
            {
                return url;
            }

            return history?.CanUseMember(id) == true && message.Channel is SocketGuildChannel channel &&
                channel.Guild.GetUser(id) is { } member ? member.GetDisplayAvatarUrl(ImageFormat.Png, 512) ?? member.GetDefaultAvatarUrl() : null;
        }

        return new(Resolve, AppConfig.ChatGptSettings.UseWebSearch ? (query, token) => FindWebPhotosAsync(query, token) : null);
    }

    internal bool CanGetAvatar { get; private set; } = true;
    internal bool WebEnabled => search != null;
    internal bool CanSearch { get; private set; } = search != null;

    internal bool CanAttach => _loaded.Count > _attachments.Count;

    internal ChatTurn Attach(string[] ids)
    {
        if (ids.Length is < 1 or > 4 || ids.Any(id => string.IsNullOrEmpty(id) || !_loaded.ContainsKey(id)))
        {
            return new("user", $"[invalid image selection; available: {string.Join(", ", _loaded.Keys)}]", []) { Outcome = Audit.AuditCode.InvalidArguments };
        }

        foreach (var id in ids)
        {
            if (!_attachments.Contains(id))
            {
                _attachments.Add(id);
            }
        }

        return new("user", $"[queued for the Discord reply: {string.Join(", ", _attachments)}]", []);
    }

    internal ChatReply WithAttachments(ChatReply reply)
    {
        if (_attachments.Count == 0 || reply.Unauthorized || reply.Failure != null)
        {
            return reply;
        }

        var images = reply.Images.ToList();
        foreach (var id in _attachments)
        {
            if (ParseImageDataUrl(_loaded[id]) is { } image)
            {
                images.Add(image with { ReferenceId = id });
            }
        }

        return reply with { Images = images };
    }

    internal async Task<ChatTurn> AvatarAsync(string user, bool attach, ChatInputBudget budget, CancellationToken token)
    {
        if (!CanGetAvatar || avatar(user) is not { } address ||
            !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Host is not ("cdn.discordapp.com" or "media.discordapp.net"))
        {
            return new("user", "[avatar unavailable: use self or an unambiguous mentioned participant]", []);
        }

        CanGetAvatar = false;
        var image = await ReadAsync(url, false, budget, token);
        if (image == null)
        {
            return new("user", "[avatar unavailable]", []);
        }

        _loaded.Add("avatar", image);
        var delivery = attach ? Attach(["avatar"]).Text : "[to show this image use attach_images with ids=[\"avatar\"]]";
        return new("user", $"[Discord avatar reference; id: avatar] {delivery}", [image]);
    }

    internal async Task<ChatTurn> SearchAsync(string query, ChatInputBudget budget, CancellationToken token)
    {
        if (!CanSearch || string.IsNullOrWhiteSpace(query) || query.Length > 300)
        {
            return new("user", "[invalid web image query]", []);
        }

        CanSearch = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var photos = await search!(query, timeout.Token);
        var urls = new List<string>();
        var labels = new List<string>();
        foreach (var photo in photos.Take(3))
        {
            if (timeout.IsCancellationRequested || budget.Available(true) == 0 ||
                CanGetAvatar && urls.Count > 0 && budget.ImageSlots == 1)
            {
                break;
            }

            if (!Uri.TryCreate(photo.Url, UriKind.Absolute, out var url) ||
                await ReadAsync(url, photo.Page, budget, timeout.Token) is not { } image)
            {
                continue;
            }

            urls.Add(image);
            var source = Uri.TryCreate(photo.Source, UriKind.Absolute, out var page) && Allowed(page) ? page : url;
            var id = $"web{urls.Count}";
            _loaded.Add(id, image);
            labels.Add($"[web photo {urls.Count}; id: {id}; source: {source.GetLeftPart(UriPartial.Path)}]");
        }

        return urls.Count == 0 ? new("user", "[web photos unavailable]", []) :
            new("user", string.Join('\n', labels), urls);
    }

    private async Task<string?> ReadAsync(Uri url, bool page, ChatInputBudget budget, CancellationToken token)
    {
        var limit = Math.Min(ImageLimit, budget.Available(true));
        if (limit == 0 || !Allowed(url))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var response = await (client ?? _publicHttp).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            var html = page && response.Content.Headers.ContentType?.MediaType == "text/html";
            if (!html && response.Content.Headers.ContentLength > limit)
            {
                return null;
            }

            if (html)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var prefix = new byte[128 * 1024];
                var read = await stream.ReadAtLeastAsync(prefix, prefix.Length, false, timeout.Token);
                using var document = new HtmlParser().ParseDocument(Encoding.UTF8.GetString(prefix, 0, read));
                var preview = document.QuerySelector("meta[property='og:image'], meta[name='twitter:image']")?.GetAttribute("content");
                return !string.IsNullOrWhiteSpace(preview) && Uri.TryCreate(url, preview, out var target)
                    ? await ReadAsync(target, false, budget, timeout.Token) : null;
            }

            await response.Content.LoadIntoBufferAsync(limit, timeout.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            var mime = DetectImageMime(bytes);
            return mime is "image/png" or "image/jpeg" or "image/webp" && budget.TryAdd(bytes.Length, true)
                ? BuildDataUrl(mime, bytes) : null;
        }
        catch (Exception ex)
        {
            BotLogger.Warning("Чат: не удалось загрузить изображение для правки ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    private static bool Allowed(Uri url) => url.Scheme == "https" && url.IsDefaultPort && url.UserInfo.Length == 0 &&
        url.HostNameType == UriHostNameType.Dns && url.Host.Contains('.') && url.AbsoluteUri.Length <= 2048;

    // Проверяем тот самый адрес, с которым устанавливаем соединение, без повторного DNS.
    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, token);
        var ip = addresses.FirstOrDefault(IsPublic) ?? throw new HttpRequestException();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(ip, context.DnsEndPoint.Port, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool IsPublic(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork &&
        address.GetAddressBytes() is not (
            [0 or 10 or 127 or >= 224, ..] or [100, >= 64 and <= 127, ..] or [169, 254, ..] or
            [172, >= 16 and <= 31, ..] or [192, 0 or 168, ..] or [192, 88, 99, ..] or
            [198, 18 or 19, ..] or [198, 51, 100, ..] or [203, 0, 113, ..]);
}
