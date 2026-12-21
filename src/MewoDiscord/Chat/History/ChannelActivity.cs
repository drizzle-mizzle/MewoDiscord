namespace MewoDiscord.Chat.History;

internal readonly record struct ChannelActivity(ulong Message, ulong Author, int Files)
{
    internal static string Summary(IEnumerable<ChannelActivity> cached, ulong before)
    {
        var items = cached.Where(item => item.Message < before).ToArray();
        var files = items.Sum(item => item.Files);
        var users = items.Select(item => item.Author).Distinct().Count();
        return $"[channel activity: {items.Length} unread messages, {files} files, {users} authors since last reply; cached estimate]";
    }
}

// Учитываем длинные паузы без увеличения кэша сообщений Discord.Net.
internal sealed class ChannelActivityLog
{
    private readonly Queue<ChannelActivity> _items = new();

    internal void Record(ChannelActivity item)
    {
        lock (_items)
        {
            _items.Enqueue(item);
            if (_items.Count > 200)
            {
                _items.Dequeue();
            }
        }
    }

    internal ChannelActivity[] Since(ulong last)
    {
        lock (_items)
        {
            return [.. _items.Where(item => item.Message > last)];
        }
    }
}
