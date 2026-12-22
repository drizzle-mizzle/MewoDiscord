using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Chat.Records;

internal sealed class MemoryDatabase : IDisposable
{
    internal const int CachePages = 8192;
    private readonly byte[] _key;
    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();
    private SqliteTransaction? _transaction;

    internal static MemoryDatabase Open(string root, bool cache = false, int pages = CachePages)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, cache ? "search" : "members");
        var keyFile = path + ".key";
        var file = path + ".sqlite";
        if (!File.Exists(keyFile) && !File.Exists(file))
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using var stream = new FileStream(keyFile, options);
            stream.Write(RandomNumberGenerator.GetBytes(32));
            stream.Flush(true);
        }

        return new(file, File.ReadAllBytes(keyFile), cache ? pages : null);
    }

    private MemoryDatabase(string file, byte[] key, int? pages)
    {
        if (key.Length != 32)
        {
            throw new CryptographicException();
        }

        _key = key;
        _connection = new(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 2 }.ToString());
        try
        {
            _connection.Open();
            Execute("PRAGMA page_size=4096; PRAGMA secure_delete=ON; PRAGMA cache_size=-512; PRAGMA temp_store=MEMORY;");
            if (pages != null)
            {
                Execute($"PRAGMA max_page_count={pages}; PRAGMA journal_mode=MEMORY;");
            }

            Execute("""
                CREATE TABLE IF NOT EXISTS items(
                    guild TEXT, kind TEXT, owner TEXT, id TEXT, stamp INTEGER, payload BLOB,
                    PRIMARY KEY(guild,kind,owner,id)) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS timeline ON items(guild,kind,owner,stamp DESC,id);
                CREATE INDEX IF NOT EXISTS recent ON items(guild,kind,stamp DESC,owner,id);
                CREATE INDEX IF NOT EXISTS oldest ON items(stamp);
                """);
            if (Read<byte[]>(0, "version", 0, "1") == null)
            {
                if (Count(0, "version") > 0 || Scalar("SELECT count(*) FROM items") != 0)
                {
                    throw new CryptographicException();
                }

                Put(0, "version", 0, "1", new byte[] { 1 }, long.MaxValue);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal T Run<T>(Func<T> work, T failure = default!, T full = default!)
    {
        lock (_gate)
        {
            try
            {
                using var tx = _connection.BeginTransaction();
                _transaction = tx;
                var result = work();
                tx.Commit();
                return result;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 13)
            {
                return full;
            }
            catch (Exception ex)
            {
                BotLogger.Warning("Память недоступна ({Type})", ex.GetType().Name);
                return failure;
            }
            finally
            {
                _transaction = null;
            }
        }
    }

    internal string Keyword(ulong guild, string word) => Tag($"{guild}/term/{word}");

    private string Tag(object id) => Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(id.ToString()!)).AsSpan(0, 16));

    private SqliteCommand Command(string sql, params object[] args)
    {
        var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        cmd.CommandText = sql;
        for (var i = 0; i < args.Length; i++)
        {
            cmd.Parameters.AddWithValue($"@p{i}", args[i]);
        }

        return cmd;
    }

    private void Execute(string sql, params object[] args)
    {
        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }

    private long Scalar(string sql, params object[] args)
    {
        using var cmd = Command(sql, args);
        return (long)cmd.ExecuteScalar()!;
    }

    internal void Put<T>(ulong guild, string kind, ulong owner, string id, T item, long stamp)
    {
        var g = Tag(guild);
        var o = Tag($"{guild}/{owner}");
        var k = Tag(id);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(item);
        var buffer = new byte[28 + bytes.Length];
        RandomNumberGenerator.Fill(buffer.AsSpan(0, 12));
        using var cipher = new AesGcm(_key, 16);
        cipher.Encrypt(buffer.AsSpan(0, 12), bytes, buffer.AsSpan(28), buffer.AsSpan(12, 16),
            Encoding.UTF8.GetBytes($"{g}/{kind}/{o}/{k}/{stamp}"));
        Execute("INSERT OR REPLACE INTO items VALUES(@p0,@p1,@p2,@p3,@p4,@p5)", g, kind, o, k, stamp, buffer);
    }

    internal T? Read<T>(ulong guild, string kind, ulong owner, string id) where T : class =>
        Rows<T>(guild, kind, owner, id).SingleOrDefault();

    internal IEnumerable<T> Rows<T>(ulong guild, string kind, ulong? owner = null, string? id = null, int limit = -1, int offset = 0)
    {
        var g = Tag(guild);
        var sql = "SELECT owner,id,stamp,payload FROM items WHERE guild=@p0 AND kind=@p1";
        var args = new List<object> { g, kind, limit, offset };
        if (owner != null)
        {
            sql += " AND owner=@p4";
            args.Add(Tag($"{guild}/{owner}"));
        }

        if (id != null)
        {
            sql += " AND id=@p" + args.Count;
            args.Add(Tag(id));
        }

        using var cmd = Command(sql + " ORDER BY stamp DESC,owner,id LIMIT @p2 OFFSET @p3", [.. args]);
        using var reader = cmd.ExecuteReader();
        using var cipher = new AesGcm(_key, 16);
        while (reader.Read())
        {
            var data = (byte[])reader[3];
            var bytes = new byte[data.Length - 28];
            cipher.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), bytes,
                Encoding.UTF8.GetBytes($"{g}/{kind}/{reader[0]}/{reader[1]}/{reader[2]}"));
            yield return JsonSerializer.Deserialize<T>(bytes)!;
        }
    }

    internal long Count(ulong guild, string kind) => Scalar("SELECT count(*) FROM items WHERE guild=@p0 AND kind=@p1", Tag(guild), kind);

    internal void Remove(ulong guild, string kind, ulong? owner = null, string? id = null) =>
        Execute("DELETE FROM items WHERE guild=@p0 AND kind=@p1 AND (@p2='' OR owner=@p2) AND (@p3='' OR id=@p3)",
            Tag(guild), kind, owner == null ? "" : Tag($"{guild}/{owner}"), id == null ? "" : Tag(id));

    internal bool Evict()
    {
        using var cmd = Command("""
            DELETE FROM items WHERE (guild,kind,owner,id) IN
            (SELECT guild,kind,owner,id FROM items WHERE kind!='version' ORDER BY stamp LIMIT 1)
            """);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void Dispose()
    {
        _connection.Dispose();
        CryptographicOperations.ZeroMemory(_key);
    }
}
