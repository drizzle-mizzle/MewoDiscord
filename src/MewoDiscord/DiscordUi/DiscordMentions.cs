using System.Text;
using System.Text.RegularExpressions;

using Discord;
using Discord.WebSocket;

namespace MewoDiscord.DiscordUi;

public static partial class DiscordMentions
{
    internal static string Humanize(string content, Func<ulong, string?> resolve)
    {
        return UserMentionRegex().Replace(content, match =>
        {
            if (!ulong.TryParse(match.Groups[1].Value, out var id))
            {
                return match.Value;
            }

            var name = resolve(id);

            return string.IsNullOrWhiteSpace(name) ? match.Value : "@" + name;
        });
    }

    public static string Humanize(string content, SocketUserMessage message, SocketGuild? guild = null)
    {
        var names = new Dictionary<ulong, string>();

        foreach (var user in message.MentionedUsers)
        {
            names[user.Id] = DisplayNameOf(user);
        }

        return Humanize(content, id => names.GetValueOrDefault(id) ?? NameFromGuild(guild, id));
    }

    public static string Humanize(string content, SocketGuild? guild) =>
        Humanize(content, id => NameFromGuild(guild, id));

    private static string? NameFromGuild(SocketGuild? guild, ulong id)
    {
        var user = guild?.GetUser(id);

        return user == null ? null : DisplayNameOf(user);
    }

    internal static void Allow(Dictionary<string, ulong> names, string name, ulong id)
    {
        // Нулевой ID отмечает неоднозначное имя.
        names[name] = names.TryGetValue(name, out var previous) && previous != id ? 0 : id;
    }

    // Разрешаем уведомления только участникам текущего обмена.
    internal static (string Text, IReadOnlyList<ulong> Mentioned) Restore(string text, IReadOnlyDictionary<string, ulong> names)
    {
        if (names.Count == 0 || !text.Contains('@'))
        {
            return (text, []);
        }

        // Сначала сопоставляем полное имя, затем короткое.
        var ordered = names.OrderByDescending(pair => pair.Key.Length).ToList();
        var result = new StringBuilder(text.Length);
        var mentioned = new List<ulong>();
        var i = 0;
        var excluded = NonMentionRegex().Match(text);

        while (i < text.Length)
        {
            if (excluded.Success && excluded.Index == i)
            {
                result.Append(excluded.Value);
                i += excluded.Length;
                excluded = excluded.NextMatch();
                continue;
            }

            if (text[i] != '@' || (i > 0 && (IsNameChar(text[i - 1]) || text[i - 1] is '/' or '@' or '.' or '+')))
            {
                result.Append(text[i]);
                i++;
                continue;
            }

            var matched = false;

            foreach (var (name, id) in ordered)
            {
                var end = i + 1 + name.Length;

                if (end > text.Length
                    || string.Compare(text, i + 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0
                    || (end < text.Length && IsNameChar(text[end])))
                {
                    continue;
                }

                if (id == 0)
                {
                    break;
                }

                result.Append("<@").Append(id).Append('>');

                if (!mentioned.Contains(id))
                {
                    mentioned.Add(id);
                }

                i = end;
                matched = true;
                break;
            }

            if (!matched)
            {
                result.Append(text[i]);
                i++;
            }
        }

        return (result.ToString(), mentioned);
    }

    [GeneratedRegex(@"```[\s\S]*?(?:```|$)|`[^`\r\n]*(?:`|$)|(?:https?://|www\.)\S+|(?<!\S)\S+@[\w.-]+\.[\w.-]+", RegexOptions.IgnoreCase)]
    private static partial Regex NonMentionRegex();

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    public static IReadOnlyList<ulong> ExplicitUserIds(string content)
    {
        var ids = new List<ulong>();

        foreach (Match match in UserMentionRegex().Matches(content))
        {
            if (ulong.TryParse(match.Groups[1].Value, out var id) && !ids.Contains(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    public static string DisplayNameOf(IUser user) =>
        user is IGuildUser guildUser ? guildUser.DisplayName : user.GlobalName ?? user.Username;

    [GeneratedRegex(@"<@!?(\d+)>")]
    private static partial Regex UserMentionRegex();
}
