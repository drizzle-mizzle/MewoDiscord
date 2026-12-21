using System.Text.RegularExpressions;
using Discord;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.DiscordUi;
using MewoDiscord.Posts;

namespace MewoDiscord.Chat;

internal sealed partial record ChatMessageContent(string Text, IReadOnlyList<ChatGptClient.ChatPost> Posts)
{
    internal static ChatMessageContent Read(IMessage message, string? sharedBy = null) =>
        Read(message.Content, message.Embeds, message.Components, sharedBy);

    internal static ChatMessageContent Read(
        string? content, IEnumerable<IEmbed> embeds, IReadOnlyCollection<IMessageComponent> components, string? sharedBy = null)
    {
        var lines = new List<string>();
        var posts = new List<ChatGptClient.ChatPost>();
        Add(content);

        foreach (var embed in embeds)
        {
            var body = new List<string?> { embed.Title, embed.Description };
            body.AddRange(embed.Fields.Select(field => $"{field.Name}: {field.Value}"));
            var text = string.Join('\n', body.Where(value => !string.IsNullOrWhiteSpace(value)));

            if (Post(embed.Url ?? embed.Author?.Url, embed.Author?.Name, text, embed.Timestamp, sharedBy) is { } post)
            {
                // Уведомления бота о переводе и размере файла не принадлежат автору публикации.
                var paragraphs = text.Split("\n\n");
                var end = paragraphs.Length;
                while (end > 0 && IsNotice(paragraphs[end - 1], post))
                {
                    end--;
                }

                posts.Add(post with { Text = string.Join("\n\n", paragraphs.Take(end)) });
                foreach (var notice in paragraphs.Skip(end))
                {
                    Add(notice);
                }

                continue;
            }

            Add(embed.Author?.Name);
            Add(text);
            Add(embed.Footer?.Text);
            Add(embed.Url);
        }

        var displays = DiscordComponents.TextDisplays(components);
        foreach (var display in displays)
        {
            var header = PostHeaderRegex().Match(display);
            if (header.Success)
            {
                var author = header.Groups["label"].Value;
                var name = header.Groups["name"].Value;
                if (name.Length > 0)
                {
                    author = $"{name} ({author})";
                }

                var post = Post(header.Groups["url"].Value, author, display[header.Length..], PublishedAt(displays), sharedBy);
                if (post != null)
                {
                    posts.Add(post);
                    continue;
                }
            }

            if (posts.Count == 0 || !display.StartsWith("-# ", StringComparison.Ordinal))
            {
                Add(display);
            }
        }

        return new ChatMessageContent(string.Join('\n', lines), posts);

        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !lines.Contains(value.Trim(), StringComparer.Ordinal))
            {
                lines.Add(value.Trim());
            }
        }
    }

    private static bool IsNotice(string line, ChatGptClient.ChatPost post)
    {
        if (line == BotMessages.XTranslationTranslatedNote())
        {
            return true;
        }

        const string placeholder = "{size}";
        var template = post.Source == "X"
            ? BotMessages.XTooBig(placeholder, post.Url)
            : BotMessages.TelegramTooBig(placeholder, post.Url);
        var parts = template.Split(placeholder, 2);
        return parts.Length == 1
            ? line == template
            : line.StartsWith(parts[0], StringComparison.Ordinal) && line.EndsWith(parts[1], StringComparison.Ordinal);
    }

    private static ChatGptClient.ChatPost? Post(
        string? url, string? author, string caption, DateTimeOffset? publishedAt, string? sharedBy)
    {
        if (url == null || PostLink.Parse(url) is not { } link)
        {
            return null;
        }

        if (author == link.Source && link.Handle == null)
        {
            author = null;
        }

        return new(link.Source, author ?? link.Handle, url, caption, publishedAt, sharedBy);
    }

    private static DateTimeOffset? PublishedAt(List<string> displays)
    {
        foreach (var display in displays)
        {
            var match = FooterTimeRegex().Match(display);
            if (match.Success && long.TryParse(match.Groups[1].Value, out var seconds) && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
        }

        return null;
    }

    // Формат заголовка и подписи задаёт PostMediaHandler.
    [GeneratedRegex(@"^### \[(?<label>[^\n]+?)\]\((?<url>https?://[^\s)]+)\)(?:\r?\n\*\*(?<name>[^\n]+?)\*\*)?(?:\r?\n|$)")]
    private static partial Regex PostHeaderRegex();

    [GeneratedRegex(@"^-# [^\n]* • <t:(\d+):f>$")]
    private static partial Regex FooterTimeRegex();
}
