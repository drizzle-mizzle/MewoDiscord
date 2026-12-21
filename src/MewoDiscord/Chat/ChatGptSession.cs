using MewoDiscord.Chat.Proxy;

namespace MewoDiscord.Chat;

// Обработчик сериализует ходы одной сессии.
public class ChatGptSession
{
    internal List<ChatGptClient.ChatTurn> History { get; } = [];

    public ChatGptClient.GeneratedImage? LastImage { get; internal set; }

    public bool HasImage => LastImage != null;

    // Счётчик включает сообщения, вытесненные из истории.
    public int TotalTurns { get; internal set; }

    internal void Commit(ChatGptClient.ChatTurn turn, ChatGptClient.ChatReply delivered)
    {
        if (delivered.Text.Length == 0 && delivered.Images.Count == 0)
        {
            return;
        }

        Append(turn);
        Append(new ChatGptClient.ChatTurn("assistant", ChatGptClient.BuildAssistantTurnText(delivered), []));
        if (delivered.Images.Count > 0)
        {
            LastImage = delivered.Images[^1];
        }
    }

    public void Reset()
    {
        History.Clear();
        LastImage = null;
        TotalTurns = 0;
    }

    internal void Append(ChatGptClient.ChatTurn turn)
    {
        History.Add(turn with { Text = ChatInputBudget.LimitText(turn.Text) });
        TotalTurns++;

        while (History.Count > ChatGptClient.MaxHistoryTurns)
        {
            History.RemoveAt(0);
        }

        for (var i = 0; i < History.Count - ChatGptClient.MaxImageTurns; i++)
        {
            if (History[i].ImageDataUrls.Count > 0)
            {
                History[i] = History[i] with { ImageDataUrls = [] };
            }
        }
    }
}
