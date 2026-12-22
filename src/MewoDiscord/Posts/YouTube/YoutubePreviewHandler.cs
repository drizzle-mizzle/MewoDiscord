using System.Globalization;

using Discord;
using Discord.WebSocket;

using MewoDiscord.DiscordUi;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.YouTube;

public static class YoutubePreviewHandler
{
    private static readonly Color _youtubeRed = new(0xFF0000);

    private static readonly TimeSpan _nativePreviewWait = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan _nativePreviewPoll = TimeSpan.FromMilliseconds(500);

    private static readonly NumberFormatInfo _counts = new()
    {
        NumberGroupSeparator = "\u00A0",
        NumberDecimalDigits = 0
    };

    public static void HandleInBackground(SocketUserMessage message)
    {
        var videoIds = YoutubeLinks.VideoIds(message.Content, PostMediaHandler.MaxLinksPerMessage);

        if (videoIds.Count == 0 || (AppConfig.UseChatGpt && MentionsBot(message)))
        {
            return;
        }

        BackgroundTasks.Run(async () =>
        {
            try
            {
                await ReplyAsync(message, videoIds);
            }
            catch (Exception ex)
            {
                BotLogger.ReportFailure(FailureKind.YoutubePreview, "Ошибка превью YouTube в сообщении {MessageId} ({ErrorType})", message.Id, ex.GetType().Name);
            }
        });
    }

    internal static bool NeedsFullTitle(string title, string? nativeTitle) =>
        nativeTitle == null || !string.Equals(nativeTitle.Trim(), title.Trim(), StringComparison.Ordinal);

    internal static Dictionary<string, string> NativeTitles(IEnumerable<Embed> embeds, IReadOnlyCollection<string> videoIds)
    {
        var titles = new Dictionary<string, string>();

        foreach (var embed in embeds)
        {
            var id = embed.Url == null ? null : YoutubeLinks.FirstVideoId(embed.Url);

            if (id != null && embed.Title != null && videoIds.Contains(id))
            {
                titles.TryAdd(id, embed.Title);
            }
        }

        return titles;
    }

    internal static string FormatCount(long count) => count.ToString("N0", _counts);

    private static bool MentionsBot(SocketUserMessage message)
    {
        var guild = (message.Channel as SocketGuildChannel)?.Guild;

        return guild != null && DiscordMentions.ExplicitUserIds(message.Content).Contains(guild.CurrentUser.Id);
    }

    private static async Task ReplyAsync(SocketUserMessage message, IReadOnlyList<string> videoIds)
    {
        var infos = (await Task.WhenAll(videoIds.Select(YoutubeVideoClient.TryGetAsync)))
            .OfType<YoutubeVideoClient.VideoInfo>()
            .ToList();

        if (infos.Count == 0)
        {
            BotLogger.ReportFailure(FailureKind.YoutubePreview, "Нет данных для превью YouTube в сообщении {MessageId}", message.Id);
            return;
        }

        var nativeTitles = await WaitNativeTitlesAsync(message, [.. infos.Select(info => info.Id)]);

        var embeds = infos
            .Select(info => BuildEmbed(info, nativeTitles.GetValueOrDefault(info.Id)))
            .OfType<Embed>()
            .ToArray();

        if (embeds.Length == 0)
        {
            return;
        }

        await message.Channel.SendMessageAsync(
            embeds: embeds,
            allowedMentions: AllowedMentions.None,
            messageReference: new MessageReference(message.Id, failIfNotExists: false));
    }

    private static async Task<Dictionary<string, string>> WaitNativeTitlesAsync(
        SocketUserMessage message, IReadOnlyList<string> videoIds)
    {
        var deadline = DateTime.UtcNow + _nativePreviewWait;

        while (true)
        {
            var titles = NativeTitles(message.Embeds, videoIds);

            if (titles.Count == videoIds.Count || DateTime.UtcNow >= deadline)
            {
                return titles;
            }

            await Task.Delay(_nativePreviewPoll);
        }
    }

    internal static Embed? BuildEmbed(YoutubeVideoClient.VideoInfo info, string? nativeTitle)
    {
        // Название и цифры — отдельными абзацами. Пустую строку внутри значения
        // messages.ini не записать, поэтому её ставит код
        var blocks = new List<string>();

        if (NeedsFullTitle(info.Title, nativeTitle))
        {
            blocks.Add(BotMessages.YoutubePreviewTitle(Format.Sanitize(info.Title)));
        }

        var stats = new List<string>();

        if (info.Views != null)
        {
            stats.Add(BotMessages.YoutubePreviewViews(info.Views.Value, FormatCount(info.Views.Value)));
        }

        if (info.Likes != null && info.Dislikes != null)
        {
            stats.Add(BotMessages.YoutubePreviewVotes(FormatCount(info.Likes.Value), FormatCount(info.Dislikes.Value)));
        }

        if (stats.Count > 0)
        {
            blocks.Add(string.Join("\n", stats));
        }

        if (blocks.Count == 0)
        {
            return null;
        }

        var embed = new EmbedBuilder()
            .WithColor(_youtubeRed)
            .WithDescription(string.Join("\n\n", blocks))
            .WithFooter(BotMessages.YoutubeFooter(), BotEmotes.IconUrl(BotEmotes.Youtube));

        if (info.PublishedAt != null)
        {
            // У embed'а под дату свой слот: каждый видит её в своей зоне и на своём языке
            embed.WithTimestamp(info.PublishedAt.Value);
        }

        return embed.Build();
    }
}
