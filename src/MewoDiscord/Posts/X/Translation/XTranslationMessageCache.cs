using MewoDiscord.Infrastructure;

namespace MewoDiscord.Posts.X.Translation;

internal sealed class XTranslationMessageCache(string rootDirectory, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    public const int MaxEntries = 20;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(5);

    private readonly Lock _sync = new();
    private readonly Dictionary<ulong, XTranslationMessage> _entries = [];

    public string RootDirectory { get; } = Path.GetFullPath(rootDirectory);

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public static XTranslationMessageCache FromStateDirectory() =>
        new(Path.Combine(AppConfig.StateDirectory, "x-translations"));

    public XTranslationMessage Create(PostMediaHandler.PostSentMessage context, DateTimeOffset now) =>
        new(context, Path.Combine(RootDirectory, $"{context.Message.Id}-{Guid.NewGuid():N}"), now);

    public XTranslationMessage AddOrGet(PostMediaHandler.PostSentMessage context, DateTimeOffset now) =>
        AddOrGet(Create(context, now));

    public XTranslationMessage AddOrGet(XTranslationMessage candidate)
    {
        var now = candidate.CreatedAt;
        var id = candidate.Context.Message.Id;
        var removed = new List<XTranslationMessage>();
        var result = candidate;

        lock (_sync)
        {
            if (_entries.TryGetValue(id, out var existing))
            {
                if (now < existing.ExpiresAt)
                {
                    existing.Touch(now);
                    result = existing;
                    removed.Add(candidate);
                }
                else
                {
                    removed.Add(existing);
                }
            }

            _entries[id] = result;

            while (_entries.Count > MaxEntries)
            {
                var oldest = _entries.Values
                    .OrderBy(entry => entry.LastAccessAt)
                    .ThenBy(entry => entry.CreatedAt)
                    .First();
                _entries.Remove(oldest.Context.Message.Id);
                removed.Add(oldest);
            }
        }

        Retire(removed);
        return result;
    }

    public bool TryGet(ulong messageId, DateTimeOffset now, out XTranslationMessage? entry)
    {
        XTranslationMessage? expired;

        lock (_sync)
        {
            if (!_entries.TryGetValue(messageId, out entry))
            {
                return false;
            }

            if (now >= entry.ExpiresAt)
            {
                _entries.Remove(messageId);
                expired = entry;
                entry = null;
            }
            else
            {
                entry.Touch(now);
                return true;
            }
        }

        if (expired != null)
        {
            Retire([expired]);
        }

        return false;
    }

    public bool IsCurrent(XTranslationMessage entry)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(entry.Context.Message.Id, out var current) &&
                ReferenceEquals(entry, current) &&
                _clock.GetUtcNow() < entry.ExpiresAt;
        }
    }

    public void Remove(XTranslationMessage entry)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(entry.Context.Message.Id, out var current) ||
                !ReferenceEquals(entry, current))
            {
                return;
            }

            _entries.Remove(entry.Context.Message.Id);
        }

        Retire([entry]);
    }

    public void CleanupExpired(DateTimeOffset now)
    {
        var removed = new List<XTranslationMessage>();

        lock (_sync)
        {
            foreach (var pair in _entries.Where(pair => now >= pair.Value.ExpiresAt).ToList())
            {
                _entries.Remove(pair.Key);
                removed.Add(pair.Value);
            }
        }

        Retire(removed);
    }

    public void CleanupStorage()
    {
        lock (_sync)
        {
            _entries.Clear();
        }

        if (Directory.Exists(RootDirectory))
        {
            Directory.Delete(RootDirectory, recursive: true);
        }

        Directory.CreateDirectory(RootDirectory);
    }

    private static void Retire(IEnumerable<XTranslationMessage> entries)
    {
        foreach (var entry in entries)
        {
            entry.Retire();
        }
    }
}
