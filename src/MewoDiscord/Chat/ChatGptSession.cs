using System.Text;
using MewoDiscord.Chat.Memory;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Media.Analysis;

namespace MewoDiscord.Chat;

// Обработчик сериализует ходы одной сессии.
public class ChatGptSession
{
    internal List<ChatGptClient.ChatTurn> History { get; } = [];

    internal SessionMemory Memory { get; } = new();

    internal ulong[] ImageChannels { get; set; } = [];

    public ChatGptClient.GeneratedImage? LastImage { get; internal set; }

    internal VideoContext? Videos { get; set; }

    internal int NextCompactionTurn { get; set; }

    public bool HasImage => LastImage != null;

    // Счётчик включает сообщения, вытесненные из истории.
    public int TotalTurns { get; internal set; }

    internal void Commit(ChatGptClient.ChatTurn turn, ChatGptClient.ChatReply delivered, ulong deliveredId = 0)
    {
        if (delivered.Text.Length == 0 && delivered.Images.Count == 0)
        {
            return;
        }

        if (turn.Transient)
        {
            return;
        }

        if (turn.VideoUpdate is { } video)
        {
            Videos = video with { Reply = deliveredId };
        }

        var text = ChatGptClient.BuildAssistantTurnText(delivered);
        var trace = turn.Trace == null ? null : Memory.Observe(turn.Trace, turn.Text, text, deliveredId);
        Append(turn with { VideoUpdate = null, Trace = trace });
        Append(new ChatGptClient.ChatTurn("assistant", text, [], Trace: trace == null ? null : trace with { Brief = null }));
        if (delivered.Images.LastOrDefault(image => image.ReferenceId == null) is { } generated)
        {
            LastImage = generated;
            ImageChannels = trace?.Channels ?? [];
        }

        if (trace != null)
        {
            Trim();
        }
    }

    public void Reset()
    {
        History.Clear();
        Memory.Restore(null);
        ImageChannels = [];
        Videos = null;
        LastImage = null;
        TotalTurns = 0;
        NextCompactionTurn = 0;
    }

    internal int TextBytes => History.Sum(turn => Encoding.UTF8.GetByteCount(turn.Text));

    private void Trim()
    {
        // При нехватке места оставляем конспект и ссылки на исходные сообщения.
        var pressure = TextBytes >= ChatInputBudget.TextLimit * 9 / 10;
        if (pressure || History.Count >= ChatGptClient.MaxHistoryTurns * 9 / 10)
        {
            while (History.Count > ChatGptClient.MaxImageTurns &&
                (History.Count > ChatGptClient.MaxHistoryTurns * 4 / 5 || TextBytes >= ChatInputBudget.TextLimit * 4 / 5))
            {
                History.RemoveRange(0, 2);
            }
        }
    }

    internal void Append(ChatGptClient.ChatTurn turn)
    {
        History.Add(turn with { Text = ChatInputBudget.LimitText(turn.Text) });
        TotalTurns++;

        while (History.Count > ChatGptClient.MaxHistoryTurns)
        {
            History.RemoveAt(0);
        }

        var room = ChatGptClient.MaxInputFileBytes * 4 / 3 + 1024;
        for (var i = History.Count - 1; i >= 0; i--)
        {
            var item = History[i];
            var old = History.Count - i > ChatGptClient.MaxImageTurns;
            if (old && item.Trace is { Brief: { } brief } trace)
            {
                item = item with { Text = brief, Trace = trace with { Brief = null } };
            }

            if (item.ImageDataUrls.Count > 0 && (old || (room -= item.ImageDataUrls.Sum(url => url.Length)) < 0))
            {
                item = item with { ImageDataUrls = [] };
            }

            History[i] = item;
        }
    }
}
