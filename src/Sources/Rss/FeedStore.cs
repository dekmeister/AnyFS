using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AnyFS.Sources.Rss;

/// <summary>What the store keeps of a feed between reads and starts.</summary>
internal sealed class FeedRow
{
    /// <summary>The address the settings give: what the feed is known by.</summary>
    public required string Address { get; init; }

    /// <summary>Where it is read from now: the address, or where a permanent redirect, a page or itunes:new-feed-url led.</summary>
    public string? Current { get; set; }

    public string? ETag { get; set; }

    public string? LastModified { get; set; }

    public string? BodyHash { get; set; }

    public DateTimeOffset? Checked { get; set; }

    /// <summary>How the last check went, as feed.md says it after the time ("unchanged", "3 new items").</summary>
    public string? Result { get; set; }

    public string? Problem { get; set; }

    public int Failures { get; set; }

    public DateTimeOffset? NextDue { get; set; }

    public bool Gone { get; set; }

    public string? MovedTo { get; set; }

    public string? FoundAt { get; set; }

    /// <summary>The folder name it was given at its first good read (its title then), kept so a new title does not rename it.</summary>
    public string? Folder { get; set; }

    public FeedData? Data { get; set; }

    /// <summary>When it was found taken out of the settings: its rows go 30 days later.</summary>
    public DateTimeOffset? Removed { get; set; }

    public TimeSpan Interval { get; set; }

    public string? IntervalWhy { get; set; }

    /// <summary>The same feed known by another address.</summary>
    public FeedRow WithAddress(string address) => new()
    {
        Address = address,
        Current = Current,
        ETag = ETag,
        LastModified = LastModified,
        BodyHash = BodyHash,
        Checked = Checked,
        Result = Result,
        Problem = Problem,
        Failures = Failures,
        NextDue = NextDue,
        Gone = Gone,
        MovedTo = MovedTo,
        FoundAt = FoundAt,
        Folder = Folder,
        Data = Data,
        Removed = Removed,
        Interval = Interval,
        IntervalWhy = IntervalWhy,
    };
}

/// <summary>What the store keeps of an item: its names, when it was seen, and the item read (its body kept apart, compressed).</summary>
internal sealed class ItemRow
{
    public required string Feed { get; init; }

    public required string Key { get; init; }

    public required string Stem { get; init; }

    public DateTimeOffset FirstSeen { get; init; }

    public bool InFeed { get; set; }

    /// <summary>When it was found gone from the feed (null while it is in it).</summary>
    public DateTimeOffset? Left { get; set; }

    /// <summary>The item without its body (enough to list it).</summary>
    public required FeedItem Head { get; set; }

    /// <summary>Its body, gzipped UTF-8.</summary>
    public byte[]? Body { get; set; }

    /// <summary>Moves on every change of what its Markdown is made from.</summary>
    public long Version { get; set; }

    /// <summary>The length of its Markdown as last made, and what it was made from (<see cref="RssSource"/>'s signature of it).</summary>
    public long MarkdownLength { get; set; } = -1;

    public string? MarkdownSignature { get; set; }

    /// <summary>The item whole, its body put back.</summary>
    public FeedItem Item => Body is null ? Head : Head with { Body = Unzip(Body) };

    public static byte[] Zip(string text)
    {
        using var buffer = new MemoryStream();
        using (var zip = new GZipStream(buffer, CompressionLevel.Optimal))
        {
            zip.Write(Encoding.UTF8.GetBytes(text));
        }

        return buffer.ToArray();
    }

    public static string Unzip(byte[] bytes)
    {
        using var zip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var reader = new StreamReader(zip, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// What the size probe found of an enclosure's (or a cover's) address: its length, or that it was not found (dead) or the
/// probe failed, when that last happened, and how many times in a row, which sets when it is asked again.
/// </summary>
internal sealed record LengthRow(string Url, long? Length, bool Dead, DateTimeOffset? Probed, DateTimeOffset? Failed, int Failures = 0);

/// <summary>
/// The source's store (spec 7.14.5): <c>feeds.db</c>, SQLite, in the source's state folder (not its cache: what a feed has
/// let go cannot be read again). Three tables: the feeds, the items, and the enclosures' lengths as the size probe found
/// them. One connection, its calls one at a time. A database made by a later version (its schema higher than this one's)
/// is refused rather than written over.
/// </summary>
internal sealed class FeedStore : IDisposable
{
    /// <summary>1: the first. 2: lengths.failures, so a failed probe backs off.</summary>
    public const int Schema = 2;

    private readonly SqliteConnection _db;
    private readonly object _gate = new();

    public FeedStore(string path)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        _db.Open();
        Run("PRAGMA journal_mode=WAL");
        Run("PRAGMA synchronous=NORMAL");
        Run("CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT)");
        var schema = Scalar("SELECT value FROM meta WHERE key = 'schema'");
        if (schema is not null && int.Parse(schema, CultureInfo.InvariantCulture) > Schema)
        {
            _db.Dispose();
            throw new InvalidDataException($"feeds.db was written by a later version of AnyFS (its schema is {schema}, this version's is {Schema})");
        }

        Run("""
            CREATE TABLE IF NOT EXISTS feeds (
                address TEXT PRIMARY KEY, current TEXT, etag TEXT, modified TEXT, body_hash TEXT, checked INTEGER, result TEXT,
                problem TEXT, failures INTEGER NOT NULL DEFAULT 0, next_due INTEGER, gone INTEGER NOT NULL DEFAULT 0, moved_to TEXT,
                found_at TEXT, folder TEXT, data TEXT, removed INTEGER, interval_ms INTEGER, interval_why TEXT)
            """);
        Run("""
            CREATE TABLE IF NOT EXISTS items (
                feed TEXT NOT NULL, key TEXT NOT NULL, stem TEXT NOT NULL, first_seen INTEGER NOT NULL, in_feed INTEGER NOT NULL,
                left_at INTEGER, head TEXT NOT NULL, body BLOB, version INTEGER NOT NULL, md_length INTEGER NOT NULL DEFAULT -1,
                md_signature TEXT, PRIMARY KEY (feed, key))
            """);
        Run("CREATE TABLE IF NOT EXISTS lengths (url TEXT PRIMARY KEY, length INTEGER, dead INTEGER NOT NULL DEFAULT 0, probed INTEGER, failed INTEGER, failures INTEGER NOT NULL DEFAULT 0)");
        if (Scalar("SELECT 'yes' FROM pragma_table_info('lengths') WHERE name = 'failures'") is null)
        {
            // schema 1: a failure already kept counts as one
            Run("ALTER TABLE lengths ADD COLUMN failures INTEGER NOT NULL DEFAULT 0");
            Run("UPDATE lengths SET failures = 1 WHERE failed IS NOT NULL OR dead <> 0");
        }

        Run($"INSERT OR REPLACE INTO meta (key, value) VALUES ('schema', '{Schema}')");
    }

    public List<FeedRow> Feeds()
    {
        lock (_gate)
        {
            using var command = _db.CreateCommand();
            command.CommandText = "SELECT address, current, etag, modified, body_hash, checked, result, problem, failures, next_due, gone, moved_to, found_at, folder, data, removed, interval_ms, interval_why FROM feeds";
            using var reader = command.ExecuteReader();
            var rows = new List<FeedRow>();
            while (reader.Read())
            {
                rows.Add(new FeedRow
                {
                    Address = reader.GetString(0),
                    Current = Str(reader, 1),
                    ETag = Str(reader, 2),
                    LastModified = Str(reader, 3),
                    BodyHash = Str(reader, 4),
                    Checked = Time(reader, 5),
                    Result = Str(reader, 6),
                    Problem = Str(reader, 7),
                    Failures = reader.GetInt32(8),
                    NextDue = Time(reader, 9),
                    Gone = reader.GetInt32(10) != 0,
                    MovedTo = Str(reader, 11),
                    FoundAt = Str(reader, 12),
                    Folder = Str(reader, 13),
                    Data = Str(reader, 14) is { } json ? JsonSerializer.Deserialize(json, FeedJson.Default.FeedData) : null,
                    Removed = Time(reader, 15),
                    Interval = reader.IsDBNull(16) ? TimeSpan.Zero : TimeSpan.FromMilliseconds(reader.GetInt64(16)),
                    IntervalWhy = Str(reader, 17),
                });
            }

            return rows;
        }
    }

    public List<ItemRow> Items()
    {
        lock (_gate)
        {
            using var command = _db.CreateCommand();
            command.CommandText = "SELECT feed, key, stem, first_seen, in_feed, left_at, head, body, version, md_length, md_signature FROM items";
            using var reader = command.ExecuteReader();
            var rows = new List<ItemRow>();
            while (reader.Read())
            {
                rows.Add(new ItemRow
                {
                    Feed = reader.GetString(0),
                    Key = reader.GetString(1),
                    Stem = reader.GetString(2),
                    FirstSeen = Time(reader, 3)!.Value,
                    InFeed = reader.GetInt32(4) != 0,
                    Left = Time(reader, 5),
                    Head = JsonSerializer.Deserialize(reader.GetString(6), FeedJson.Default.FeedItem)!,
                    Body = reader.IsDBNull(7) ? null : (byte[])reader.GetValue(7),
                    Version = reader.GetInt64(8),
                    MarkdownLength = reader.GetInt64(9),
                    MarkdownSignature = Str(reader, 10),
                });
            }

            return rows;
        }
    }

    public List<LengthRow> Lengths()
    {
        lock (_gate)
        {
            using var command = _db.CreateCommand();
            command.CommandText = "SELECT url, length, dead, probed, failed, failures FROM lengths";
            using var reader = command.ExecuteReader();
            var rows = new List<LengthRow>();
            while (reader.Read())
            {
                rows.Add(new LengthRow(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetInt32(2) != 0, Time(reader, 3), Time(reader, 4), reader.GetInt32(5)));
            }

            return rows;
        }
    }

    public void Save(FeedRow feed)
    {
        lock (_gate)
        {
            Save(feed, null);
        }
    }

    /// <summary>
    /// A feed known until now by <paramref name="from"/> known from now on by <paramref name="feed"/>'s address, its items
    /// with it, in one transaction: the settings' address was changed to where the feed moved.
    /// </summary>
    public void Rekey(string from, FeedRow feed)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            foreach (var sql in new[] { "DELETE FROM items WHERE feed = $to", "UPDATE items SET feed = $to WHERE feed = $from", "DELETE FROM feeds WHERE address = $from" })
            {
                using var command = _db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                Add(command, "$from", from);
                Add(command, "$to", feed.Address);
                command.ExecuteNonQuery();
            }

            Save(feed, transaction);
            transaction.Commit();
        }
    }

    private void Save(FeedRow feed, SqliteTransaction? transaction)
    {
        using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR REPLACE INTO feeds (address, current, etag, modified, body_hash, checked, result, problem, failures, next_due, gone,
                moved_to, found_at, folder, data, removed, interval_ms, interval_why)
            VALUES ($a, $c, $e, $m, $h, $ch, $r, $p, $f, $n, $g, $mv, $fa, $fo, $d, $rm, $i, $iw)
            """;
        Add(command, "$a", feed.Address);
        Add(command, "$c", feed.Current);
        Add(command, "$e", feed.ETag);
        Add(command, "$m", feed.LastModified);
        Add(command, "$h", feed.BodyHash);
        Add(command, "$ch", Ms(feed.Checked));
        Add(command, "$r", feed.Result);
        Add(command, "$p", feed.Problem);
        Add(command, "$f", feed.Failures);
        Add(command, "$n", Ms(feed.NextDue));
        Add(command, "$g", feed.Gone ? 1 : 0);
        Add(command, "$mv", feed.MovedTo);
        Add(command, "$fa", feed.FoundAt);
        Add(command, "$fo", feed.Folder);
        Add(command, "$d", feed.Data is null ? null : JsonSerializer.Serialize(feed.Data, FeedJson.Default.FeedData));
        Add(command, "$rm", Ms(feed.Removed));
        Add(command, "$i", (long)feed.Interval.TotalMilliseconds);
        Add(command, "$iw", feed.IntervalWhy);
        command.ExecuteNonQuery();
    }

    /// <summary>Items written and deleted together, in one transaction.</summary>
    public void SaveItems(IEnumerable<ItemRow> save, IEnumerable<(string Feed, string Key)> delete)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            foreach (var item in save)
            {
                using var command = _db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT OR REPLACE INTO items (feed, key, stem, first_seen, in_feed, left_at, head, body, version, md_length, md_signature)
                    VALUES ($f, $k, $s, $fs, $in, $l, $h, $b, $v, $ml, $ms)
                    """;
                Add(command, "$f", item.Feed);
                Add(command, "$k", item.Key);
                Add(command, "$s", item.Stem);
                Add(command, "$fs", Ms(item.FirstSeen));
                Add(command, "$in", item.InFeed ? 1 : 0);
                Add(command, "$l", Ms(item.Left));
                Add(command, "$h", JsonSerializer.Serialize(item.Head, FeedJson.Default.FeedItem));
                Add(command, "$b", item.Body);
                Add(command, "$v", item.Version);
                Add(command, "$ml", item.MarkdownLength);
                Add(command, "$ms", item.MarkdownSignature);
                command.ExecuteNonQuery();
            }

            foreach (var (feed, key) in delete)
            {
                using var command = _db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM items WHERE feed = $f AND key = $k";
                Add(command, "$f", feed);
                Add(command, "$k", key);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>A feed and all its items gone (30 days after it was taken out of the settings).</summary>
    public void Forget(string address)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            foreach (var sql in new[] { "DELETE FROM items WHERE feed = $a", "DELETE FROM feeds WHERE address = $a" })
            {
                using var command = _db.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                Add(command, "$a", address);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>The lengths of these addresses gone, in one transaction.</summary>
    public void ForgetLengths(IEnumerable<string> urls)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            using var command = _db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM lengths WHERE url = $u";
            var url = command.Parameters.Add("$u", SqliteType.Text);
            foreach (var u in urls)
            {
                url.Value = u;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    public void SaveLength(LengthRow row)
    {
        lock (_gate)
        {
            using var command = _db.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO lengths (url, length, dead, probed, failed, failures) VALUES ($u, $l, $d, $p, $f, $n)";
            Add(command, "$u", row.Url);
            Add(command, "$l", row.Length);
            Add(command, "$d", row.Dead ? 1 : 0);
            Add(command, "$p", Ms(row.Probed));
            Add(command, "$f", Ms(row.Failed));
            Add(command, "$n", row.Failures);
            command.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _db.Dispose();
        }
    }

    private void Run(string sql)
    {
        using var command = _db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private string? Scalar(string sql)
    {
        using var command = _db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }

    private static void Add(SqliteCommand command, string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static long? Ms(DateTimeOffset? time) => time?.ToUnixTimeMilliseconds();

    private static string? Str(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    private static DateTimeOffset? Time(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(i));
}
