using System.Text.RegularExpressions;
using Discord;
using MewoDiscord.DiscordUi;

namespace MewoDiscord.Chat.History;

internal sealed partial class CallerRequest(ulong trigger, string content, ulong bot, ulong lastReply)
{
    internal ulong Id { get; private set; } = trigger;
    internal ulong? MentionId { get; private set; }
    internal string Original { get; private set; } = content;
    internal string Text { get; private set; } = ChatGptSessionHandler.StripBotMention(content, bot);
    internal ulong[] Mentions { get; private set; } = FindMentions(content, bot);
    internal string Hint => $"[caller message: {Id}; member references: {string.Join(',', Mentions)}; links: {Links().Count(Text)}]";

    [GeneratedRegex(@"https://(?:(?:canary|ptb)\.)?discord(?:app)?\.com/channels/(\d+)/(\d+)/(\d+)\b", RegexOptions.IgnoreCase)]
    internal static partial Regex Links();

    private static ulong[] FindMentions(string text, ulong botId) =>
        [.. DiscordMentions.ExplicitUserIds(text).Where(id => id != 0 && id != botId)];

    internal ulong[] MentionsIn(string text) => FindMentions(text, bot);

    internal static bool IsOriginal(IMessage item, ulong actor) =>
        item.Author.Id == actor && item.Source == MessageSource.User && item.Type == MessageType.Default &&
        item.Reference?.MessageId.IsSpecified != true && item.EditedTimestamp == null &&
        item is not IUserMessage { ForwardedMessages.Count: > 0 };

    internal bool Bind(ChannelMessage last, ulong actor, ulong channel)
    {
        if (MentionId != null || !ChatGptSessionHandler.IsBareMention(Original, bot, false, false) ||
            last.Id <= lastReply || last.Id >= Id || last.AuthorId != actor ||
            last.ChannelId != channel || last.ReplyTo != null || last.Self || last.RequestText is not { Length: > 0 } text ||
            SnowflakeUtils.FromSnowflake(Id) - SnowflakeUtils.FromSnowflake(last.Id) > TimeSpan.FromMinutes(2) ||
            ChatGptSessionHandler.StripBotMention(text, bot) != text.Trim())
        {
            return false;
        }

        MentionId = Id;
        Id = last.Id;
        Original = text;
        Text = text.Trim();
        Mentions = FindMentions(text, bot);
        return true;
    }
}
