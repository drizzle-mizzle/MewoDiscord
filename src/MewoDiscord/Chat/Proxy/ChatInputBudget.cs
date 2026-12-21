using System.Text;
using static MewoDiscord.Chat.Proxy.ChatGptClient;

namespace MewoDiscord.Chat.Proxy;

internal sealed class ChatInputBudget
{
    internal const int TextLimit = 256 * 1024;
    private int _files = MaxInputFileBytes;
    private int _text = TextLimit;
    private int _images = MaxImagesPerRequest;

    internal int ImageSlots => _images;

    internal int Available(bool image) => image
        ? (_images > 0 ? _files : 0)
        : Math.Min(_text, _files);

    internal bool TryAdd(int bytes, bool image)
    {
        var available = Available(image);
        if (bytes < 0 || bytes > available || available == 0)
        {
            return false;
        }

        _files -= bytes;
        if (image)
        {
            _images--;
        }
        else
        {
            _text -= bytes;
        }

        return true;
    }

    // Сначала выделяем место новому ходу, затем истории от новых сообщений к старым.
    internal static IReadOnlyList<ChatTurn> SelectTurns(IReadOnlyList<ChatTurn> history, ChatTurn current, string? carry, int reserve = 0)
    {
        var budget = new ChatInputBudget();
        var turns = new List<ChatTurn>();
        if (carry != null)
        {
            current = current with
            {
                Text = current.Text + "\n[previous generated image]",
                ImageDataUrls = [.. current.ImageDataUrls, carry]
            };
        }

        var sentImages = new HashSet<string>(StringComparer.Ordinal);
        turns.Add(budget.Take(current, sentImages));
        budget._text -= Math.Min(budget._text, reserve);
        if (reserve > 0)
        {
            // Оставляем место под коллаж и уточняющий кадр за счёт старых вложений.
            budget._images = Math.Max(0, budget._images - 2);
            budget._files = Math.Max(0, budget._files - 2 * 1024 * 1024);
        }

        for (var i = history.Count - 1; i >= 0 && budget._text > 0; i--)
        {
            var turn = budget.Take(history[i], sentImages);
            if (turn.Text.Length != 0 || turn.ImageDataUrls.Count != 0)
            {
                turns.Add(turn);
            }
        }

        turns.Reverse();
        return turns;
    }

    private ChatTurn Take(ChatTurn turn, HashSet<string> sentImages)
    {
        var text = LimitText(turn.Text, _text);
        _text -= Encoding.UTF8.GetByteCount(text);
        List<string> images = [];
        foreach (var url in turn.ImageDataUrls)
        {
            if (_images == 0 || _files == 0)
            {
                break;
            }

            if (sentImages.Contains(url))
            {
                continue;
            }

            var data = url.AsSpan(url.IndexOf(',') + 1);
            var bytes = (int)(data.TrimEnd('=').Length * 3L / 4);
            if (TryAdd(bytes, true))
            {
                images.Add(url);
            }
        }

        sentImages.UnionWith(images);
        return turn with { Text = text, ImageDataUrls = images };
    }

    internal static string LimitText(string text, int limit = TextLimit)
    {
        if (Encoding.UTF8.GetByteCount(text) <= limit)
        {
            return text;
        }

        var end = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            limit -= rune.Utf8SequenceLength;
            if (limit < 0)
            {
                break;
            }

            end += rune.Utf16SequenceLength;
        }

        return text[..end];
    }
}
