using System.Text;
using MewoDiscord.Chat.Proxy;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.History;

internal sealed class ReportJob(int? messageLimit = null) : IDisposable
{
    internal const int MaxParts = 100;
    internal Audit.OperationContext? Audit { get; set; }
    internal const int TimeoutMinutes = 10;
    private static readonly SemaphoreSlim _models = new(2, 2);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly int _limit = messageLimit ?? AppConfig.ChatGptSettings.ReportMessageLimit;
    private int _parts;
    private int _read;
    private int _done;
    private DateTimeOffset? _oldest;

    internal CancellationToken Token => _stop.Token;
    internal bool Started { get; private set; }
    internal bool ProcessingFailed { get; set; }
    internal ChatGptClient.ChatReply? DigestFailure { get; private set; }
    internal bool AccessDenied { get; set; }
    internal bool NoMessages => Started && Channels > 0 && Total.Count == 0;
    internal bool Cancelled { get; private set; }
    internal int Read => Volatile.Read(ref _read);
    internal int Done => Volatile.Read(ref _done);
    internal int Remaining => Math.Max(0, _limit - Read);
    internal ReportResult Total { get; } = new();
    internal int Channels { get; private set; }
    internal Func<bool>? CheckAccess { get; set; }
    internal bool CanDeliver => CheckAccess?.Invoke() ?? true;
    internal Action? OnStart { get; set; }

    internal void Start()
    {
        if (Started)
        {
            throw new InvalidOperationException();
        }

        Started = true;
        _stop.CancelAfter(TimeSpan.FromMinutes(TimeoutMinutes));
        OnStart?.Invoke();
    }

    internal void Cancel()
    {
        Cancelled = true;
        _stop.Cancel();
    }

    internal bool Take(DateTimeOffset timestamp)
    {
        lock (_gate)
        {
            if (_read >= _limit)
            {
                return false;
            }

            _read++;
            if (_oldest == null || timestamp < _oldest)
            {
                _oldest = timestamp;
            }

            return true;
        }
    }

    internal string ProgressDate(ChannelClock clock)
    {
        lock (_gate)
        {
            return _oldest is { } time ? clock.Format(time) : "—";
        }
    }

    internal bool ReservePart() => Interlocked.Increment(ref _parts) <= MaxParts;

    internal async Task<string> DigestAsync(string input, Func<string, CancellationToken, Task<string>> summarize,
        Func<bool> allowed, CancellationToken token)
    {
        await _models.WaitAsync(token);
        try
        {
            if (!allowed())
            {
                throw new UnauthorizedAccessException();
            }

            Audit?.Record(Chat.Audit.AuditStage.ModelRequest);
            var text = await summarize(input, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidDataException();
            }

            Interlocked.Increment(ref _done);
            return text;
        }
        catch (DigestRequestException ex)
        {
            DigestFailure = ex.Reply;
            throw;
        }
        finally
        {
            _models.Release();
        }
    }

    // Объединяем только результаты, прошедшие повторную проверку прав.
    internal void Include(ReportResult result)
    {
        Channels++;
        Total.Merge(result);
    }

    public void Dispose() => _stop.Dispose();
}

internal sealed class ReportResult
{
    internal SortedSet<string> Months { get; } = new(StringComparer.Ordinal);
    internal Dictionary<ulong, (string Name, int Count)> Authors { get; } = [];
    internal int Count { get; private set; }
    internal int Files { get; private set; }
    internal string? Oldest { get; private set; }
    internal bool Partial { get; set; }
    internal bool ReadInterrupted { get; set; }
    internal bool Shortened { get; private set; }
    internal string Text { get; set; } = "";

    internal void Add(ChannelMessage message, ChannelClock clock)
    {
        Count++;
        Files += message.Media.Files.Count;
        Shortened |= message.Truncated;
        var id = message.AuthorId;
        var current = Authors.GetValueOrDefault(id);
        Authors[id] = (current.Name ?? message.Author ?? $"user {id}", current.Count + 1);
        Oldest = clock.Format(Discord.SnowflakeUtils.FromSnowflake(message.Id));
        Months.Add(Oldest[..7]);
    }

    internal void Merge(ReportResult source)
    {
        Count += source.Count;
        Files += source.Files;
        Partial |= source.Partial;
        ReadInterrupted |= source.ReadInterrupted;
        Months.UnionWith(source.Months);
        foreach (var (id, author) in source.Authors)
        {
            Authors[id] = (author.Name, Authors.GetValueOrDefault(id).Count + author.Count);
        }

        if (source.Oldest != null && (Oldest == null || string.CompareOrdinal(source.Oldest, Oldest) < 0))
        {
            Oldest = source.Oldest;
        }
    }

    internal string Statistics(int bytes)
    {
        var text = new StringBuilder($"[messages: {Count}; authors: {Authors.Count}; files: {Files}; top authors by message count]\n");
        var left = bytes - Encoding.UTF8.GetByteCount(text.ToString());
        foreach (var (id, author) in Authors.OrderByDescending(pair => pair.Value.Count).ThenBy(pair => pair.Key).Take(20))
        {
            var row = $"[user {id}] {ChatInputBudget.LimitText(author.Name.ReplaceLineEndings(" "), 96)}: {author.Count}\n";
            left -= Encoding.UTF8.GetByteCount(row);
            if (left < 0)
            {
                break;
            }

            text.Append(row);
        }

        return text.ToString();
    }
}
