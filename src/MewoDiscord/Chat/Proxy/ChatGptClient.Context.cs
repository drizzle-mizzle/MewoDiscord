using System.Text;

namespace MewoDiscord.Chat.Proxy;

public static partial class ChatGptClient
{
    internal static ChatTurn PrepareUserTurn(string text, IReadOnlyList<InputFile>? files, ChatContext? context = null)
    {
        var header = BuildHeader(context);
        var body = new StringBuilder(text);
        var images = new List<string>();
        var budget = new ChatInputBudget();

        foreach (var group in (files ?? []).GroupBy(file => file.IsQuoted))
        {
            var prefix = group.Key ? "quoted " : "";
            List<string> imageNames = [];
            List<string> videos = [];
            List<string> other = [];
            List<string> skipped = [];
            foreach (var file in group)
            {
                var name = SingleLine(file.FileName);
                var mime = ResolveImageMime(file);
                if (IsVideo(file))
                {
                    videos.Add(name);
                    if (file.Omission != null)
                    {
                        skipped.Add($"{name} ({file.Omission})");
                    }

                    continue;
                }

                if (file.Omission != null || !budget.TryAdd(file.Content.Length, mime != null))
                {
                    skipped.Add($"{name} ({file.Omission ?? "size limit"})");
                }
                else if (mime != null)
                {
                    images.Add(BuildDataUrl(mime, file.Content));
                    imageNames.Add(name);
                }
                else if (IsTextLikeFile(file))
                {
                    other.Add(name);
                    body.Append($"\n\n--- {prefix}file {name} ---\n{Encoding.UTF8.GetString(file.Content)}\n--- end file ---");
                }
                else
                {
                    other.Add(name);
                    skipped.Add($"{name} (unsupported format)");
                }
            }

            AppendList("images", imageNames);
            AppendList("videos", videos);
            AppendList("files", other);
            AppendList("skipped", skipped);

            void AppendList(string key, List<string> names)
            {
                if (names.Count > 0)
                {
                    header.Append($"[{prefix}{key}: {string.Join(", ", names)}]\n");
                }
            }
        }

        var allowCarryImage = files is not { Count: > 0 } && context?.Posts is not { Count: > 0 }
            && context?.QuotedPosts is not { Count: > 0 } && context?.QuotedText == null
            && (context?.QuotedAuthor == null || context.QuotedAuthor == context.BotName);
        return new ChatTurn("user", ChatInputBudget.LimitText(header.ToString() + body.ToString().Trim()), images, allowCarryImage);
    }

    private static StringBuilder BuildHeader(ChatContext? context)
    {
        var header = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(context?.AuthorName))
        {
            header.Append($"[{SingleLine(context.AuthorName)}]\n");
        }

        if (!string.IsNullOrWhiteSpace(context?.QuotedAuthor))
        {
            var author = SingleLine(context.QuotedAuthor);
            var quoted = SingleLine(context.QuotedText);
            if (quoted.Length > MaxQuotedLength)
            {
                var end = char.IsHighSurrogate(quoted[MaxQuotedLength - 1]) ? MaxQuotedLength - 1 : MaxQuotedLength;
                quoted = quoted[..end] + "…";
            }

            header.Append(quoted.Length > 0 ? $"[quotes {author}: \"{quoted}\"]\n" : $"[quotes {author}]\n");
        }

        AppendPosts(context?.QuotedPosts, "quoted ");
        AppendPosts(context?.Posts, "");
        return header;

        void AppendPosts(IReadOnlyList<ChatPost>? posts, string prefix)
        {
            foreach (var post in posts ?? [])
            {
                Append("post", post.Source);
                Append("shared by", post.SharedBy);
                Append("author", post.Author);
                Append("url", post.Url);
                Append("published", post.PublishedAt?.UtcDateTime.ToString("u"));
                Append("text", post.Text);
            }

            void Append(string key, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    header.Append($"[{prefix}{key}: {SingleLine(value)}]\n");
                }
            }
        }
    }

    private static string SingleLine(string? text) => text?.ReplaceLineEndings(" ").Trim() ?? string.Empty;

    internal static bool IsVideo(InputFile file) =>
        file.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true ||
        Path.GetExtension(file.FileName).ToLowerInvariant() is ".mp4" or ".webm" or ".mov" or ".mkv" or ".avi" or ".m4v";
}
