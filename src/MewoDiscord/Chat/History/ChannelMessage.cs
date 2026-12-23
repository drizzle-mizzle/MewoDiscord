using Discord;
using Discord.WebSocket;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;

namespace MewoDiscord.Chat.History;

internal sealed record ChannelMessage(ulong Id, ulong AuthorId, string Author, string Text, ChatMedia Media,
    ulong? ReplyTo = null, bool Self = false, bool Truncated = false, ulong ChannelId = 0)
{
    internal string? RequestText { get; init; }

    internal static ChannelMessage Read(IMessage message, SocketGuild guild, bool keepRequest = false)
    {
        var content = ChatMessageContent.Read(message);
        var text = ChatGptClient.PrepareUserTurn(DiscordMentions.Humanize(content.Text, guild), null,
            new(Posts: content.Posts)).Text;
        var reply = message.Reference?.MessageId.IsSpecified == true ? message.Reference.MessageId.Value : (ulong?)null;
        var limited = ChatInputBudget.LimitText(text, 8192);
        return new(message.Id, message.Author.Id, DiscordMentions.DisplayNameOf(message.Author),
            limited, ChatMedia.Read(message), reply, message.Author.Id == guild.CurrentUser.Id, limited.Length < text.Length, message.Channel.Id)
        { RequestText = keepRequest ? message.Content : null };
    }

    internal string Describe(bool full, ChannelClock? clock = null, int previewBytes = 240)
    {
        var author = string.IsNullOrWhiteSpace(Author) ? $"user {AuthorId}" : Author.ReplaceLineEndings(" ");
        var reply = ReplyTo == null ? "" : $" [replies to {ReplyTo}]";
        var files = Media.Files.Take(10).Select((item, index) =>
        {
            if (string.IsNullOrWhiteSpace(item?.Name))
            {
                return $"{index + 1}=file";
            }

            var kind = item.Video ? "video" : IsImage(item) ? "image" : "file";
            var name = full ? " " + ChatInputBudget.LimitText(item.Name.ReplaceLineEndings(" "), 96) : "";
            return $"{index + 1}={kind}{name}";
        });
        var manifest = Media.Files.Count == 0 ? "" : $" [files: {string.Join(", ", files)}]";
        var text = ChatInputBudget.LimitText(Text ?? "", full ? 8192 : previewBytes);
        var time = SnowflakeUtils.FromSnowflake(Id);
        return $"[message {Id}] [{clock?.Format(time) ?? time.UtcDateTime.ToString("u")}] [{author}] [user {AuthorId}]{(Self ? " [self]" : "")}{reply}{manifest} " +
            text.ReplaceLineEndings(" ") + (Truncated || text.Length < (Text?.Length ?? 0) ? "…" : "");
    }

    internal static bool IsImage(ChatMediaFile file) => !file.Video &&
        (file.Size == null || ChatGptClient.ResolveImageMime(new(file.Name, [], file.Mime)) != null);
}
