using System.Text.Json;
using System.Threading.Channels;

namespace MewoDiscord.Chat.Audit;

internal sealed class FileAuditSink : IAsyncDisposable
{
    private sealed record Write(AuditEvent Item, TaskCompletionSource<bool>? Receipt);
    private readonly Channel<Write> _queue;
    private readonly Task _worker;
    private readonly DirectoryInfo _directory;
    private readonly Action _failure;
    private readonly int _segmentBytes;
    private readonly int _segments;
    private readonly TimeProvider _clock;
    private string? _path;
    private DateOnly _day;

    internal FileAuditSink(string path, Action failure, int capacity = 512, int segmentBytes = 1024 * 1024,
        int segments = 32, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _directory = new DirectoryInfo(path);
        _failure = failure;
        _segmentBytes = segmentBytes;
        _segments = segments;
        _queue = Channel.CreateBounded<Write>(new BoundedChannelOptions(capacity) { SingleReader = true });
        _worker = Task.Run(RunAsync);
    }

    internal void Record(AuditEvent item)
    {
        if (!_queue.Writer.TryWrite(new(item, null)))
        {
            _failure();
        }
    }

    internal async Task<bool> ConfirmAsync(AuditEvent item)
    {
        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new(item, receipt)))
        {
            _failure();
            return false;
        }

        try
        {
            return await receipt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            _failure();
            return false;
        }
    }

    private async Task RunAsync()
    {
        await foreach (var write in _queue.Reader.ReadAllAsync())
        {
            try
            {
                Append(write.Item, write.Receipt != null);
                write.Receipt?.TrySetResult(true);
            }
            catch (Exception)
            {
                _path = null;
                write.Receipt?.TrySetResult(false);
                _failure();
            }
        }
    }

    private void Append(AuditEvent item, bool durable)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(item, AuditEvent.Json);
        if (bytes.Length >= _segmentBytes)
        {
            throw new InvalidDataException();
        }

        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        if (_path == null || today != _day || new FileInfo(_path).Length + bytes.Length + 1 > _segmentBytes)
        {
            _directory.Create();
            var files = _directory.GetFiles("audit-*.jsonl").OrderByDescending(file => file.Name, StringComparer.Ordinal).ToArray();
            var prefix = $"audit-{today:yyyyMMdd}-";
            var last = files.FirstOrDefault();
            var reuse = last != null && last.Name.StartsWith(prefix, StringComparison.Ordinal) &&
                last.Length + bytes.Length + 1 <= _segmentBytes && CompleteLine(last);
            var keep = reuse ? _segments : _segments - 1;
            var oldest = $"audit-{today.AddDays(-13):yyyyMMdd}-";
            foreach (var (index, file) in files.Index())
            {
                if (index >= keep || string.CompareOrdinal(file.Name, oldest) < 0)
                {
                    file.Delete();
                }
            }

            var sequence = last != null && last.Name.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(Path.GetFileNameWithoutExtension(last.Name).AsSpan(prefix.Length), out var value) ? value + 1 : 0;
            _path = reuse ? last!.FullName : Path.Combine(_directory.FullName, $"{prefix}{sequence:D6}.jsonl");
            _day = today;
        }

        using var output = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
        output.Write(bytes);
        output.WriteByte((byte)'\n');
        output.Flush(durable);
    }

    private static bool CompleteLine(FileInfo file)
    {
        using var input = file.OpenRead();
        return input.Length == 0 || input.Seek(-1, SeekOrigin.End) >= 0 && input.ReadByte() == '\n';
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _worker;
    }
}
