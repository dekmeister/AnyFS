using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AnyFS.Sdk;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.Rss;

/// <summary>A feed as the source holds it: its line in the settings, what the store keeps of it, and its items.</summary>
internal sealed class FeedState(FeedLine line, FeedRow row)
{
    public FeedLine Line { get; } = line;

    public FeedRow Row { get; } = row;

    public List<ItemRow> Items { get; } = [];

    /// <summary>Moves on every change to what the feed's folder shows.</summary>
    public long Version { get; set; }

    /// <summary>Its folder's listing as last made, and the version it was made at.</summary>
    public (long Version, IReadOnlyList<Node> Nodes)? Listing { get; set; }

    /// <summary>Where it is read from now.</summary>
    public Uri ReadFrom => Row.Current is { } current && Uri.TryCreate(current, UriKind.Absolute, out var uri) ? uri : Line.Address;

    /// <summary>The name its folder is given before any number: the settings' name, else its title at its first good read, else its host.</summary>
    public string FolderName => RssNames.Folder(Line.Name ?? Row.Folder ?? Row.Data?.Title ?? Line.Address.Host);
}

/// <summary>One thing in the tree, a folder or a file, and what it shows.</summary>
internal abstract record Node(VfsEntry Entry)
{
    public sealed record Root() : Node(VfsEntry.Directory(""));

    public sealed record Group(VfsEntry Folder, string Name) : Node(Folder);

    public sealed record Feed(VfsEntry Folder, FeedState State) : Node(Folder);

    public sealed record Opml(VfsEntry File) : Node(File);

    public sealed record FeedMarkdown(VfsEntry File, FeedState State) : Node(File);

    public sealed record Cover(VfsEntry File, string Url) : Node(File);

    public sealed record ItemMarkdown(VfsEntry File, FeedState State, ItemRow Item) : Node(File);

    public sealed record Enclosure(VfsEntry File, string Url) : Node(File);
}

/// <summary>
/// Web feeds as files (type <c>rss</c>, spec 7.14), read-only: RSS 2.0, Atom 1.0 and JSON Feed, a folder per feed (in a group
/// folder where its line names one), each item a Markdown file named by its day and title, a podcast's episodes beside them
/// as files streamed from the publisher when opened (in ranges, so a player can seek), its cover as folder.jpg, feed.md
/// describing each feed and feeds.opml listing them all.
/// <para>
/// What the source has seen is kept in <c>feeds.db</c> in its state folder (<see cref="FeedStore"/>): a restart shows every
/// folder at once, without asking anything, and (with "Keep items that leave the feed") an item stays after its feed has let
/// it go. The store is the tree: there are no kept listings and no walks, since a feed is read whole in one request. Feeds are
/// read in the background, each when it is due (spec 7.14.7), never on a person's open; each enclosure's length is asked of
/// its publisher once (spec 7.14.6), since a feed's can be wrong.
/// </para>
/// </summary>
public sealed class RssSource : SourceBase, ICountable
{
    // the tile follows how the feeds' reads go, not the calls made of the source (which answer from what is held)
    protected override bool HealthFollowsCalls => false;

    /// <summary>How long a feed taken out of the settings keeps its items, in case it was a mistake.</summary>
    internal static readonly TimeSpan RemovedKeptFor = TimeSpan.FromDays(30);

    /// <summary>How long after its first failure (or its file not found) a size probe is tried again; doubled for each failure after.</summary>
    internal static readonly TimeSpan ProbeAgainAfter = TimeSpan.FromHours(1);

    /// <summary>The longest a failing size probe is left before it is tried again. It is never given up.</summary>
    internal static readonly TimeSpan ProbeAgainAtMost = TimeSpan.FromDays(7);

    /// <summary>How long a cover's length is believed before it is asked again: a cover is replaced at the same address, which nothing else would notice.</summary>
    internal static readonly TimeSpan CoverAgainAfter = TimeSpan.FromDays(7);

    /// <summary>How many files' lengths the probe loop asks in one pass, so newly read episodes are not left behind a long list.</summary>
    internal const int ProbesPerPass = 50;

    private readonly RssSettings _settings;
    private readonly HttpMessageHandler? _handler;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;
    private readonly bool _background;
    private readonly bool _jitter;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private readonly List<FeedState> _feeds = [];
    private readonly ConcurrentDictionary<string, LengthRow> _lengths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (Uri Final, DateTimeOffset Until)> _pins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _rangeIgnored = new(StringComparer.OrdinalIgnoreCase);
    private FeedStore? _store;
    private RssHttp? _http;
    private SpoolCache? _spool;
    private Task? _loop;
    private Task? _probeLoop;
    private readonly SemaphoreSlim _probeWake = new(0, 1);
    private long _layoutVersion;
    private (long Version, Dictionary<string, Node> Folders, Dictionary<string, IReadOnlyList<Node>> Children)? _layout;

    public RssSource(RssSettings settings)
        : this(settings, handler: null)
    {
    }

    /// <param name="handler">What sends the requests (tests); the network by default.</param>
    /// <param name="background">Whether feeds are read and probed by the source's own loop; a test drives them by hand.</param>
    /// <param name="jitter">Whether reads due at the start are spread over its first minute.</param>
    internal RssSource(RssSettings settings, HttpMessageHandler? handler, TimeProvider? time = null, TimeZoneInfo? zone = null, bool background = true, bool jitter = true)
    {
        _settings = settings;
        _handler = handler;
        _time = time ?? TimeProvider.System;
        _zone = zone ?? TimeZoneInfo.Local;
        _background = background;
        _jitter = jitter;
    }

    public override SourceCapabilities Capabilities => new(CanWrite: false, CaseInsensitive: true);

    internal RssSettings Settings => _settings;

    private RssHttp Http => _http ?? throw VfsException.Unavailable("the source has not started");

    private FeedStore Store => _store ?? throw VfsException.Unavailable("the source has not started");

    private DateTimeOffset Now => _time.GetUtcNow();

    // --- start and stop ----------------------------------------------------------------------------------------------

    protected override async Task OnInitialiseAsync(CancellationToken ct)
    {
        var lines = _settings.Lines();
        if (lines.Count == 0)
        {
            throw new SourceFailedException("There are no feeds: add a feed's address to the list (one per line).", permanent: true);
        }

        try
        {
            _store = new FeedStore(Path.Combine(Context.StateDirectory, "feeds.db"));
        }
        catch (InvalidDataException ex)
        {
            throw new SourceFailedException(ex.Message, permanent: true, ex);
        }

        _http = new RssHttp(_handler, Context.UpstreamWatcher, _settings.AtATime);
        _spool = new SpoolCache(Path.Combine(Context.CacheDirectory, "spool"), logger: Logger, time: _time);
        Load(lines);

        // a new feed is read as the source starts, so its folder is not empty at first; the rest come when due
        var fresh = _feeds.Where(f => f.Row.Checked is null).ToList();
        if (fresh.Count > 0)
        {
            var done = 0;
            Context.ReportProgress($"Reading feeds: 0 of {fresh.Count}", 0);
            await Task.WhenAll(fresh.Select(async feed =>
            {
                await Http.InBackgroundAsync(feed.ReadFrom, () => ReadAsync(feed, ct), ct).ConfigureAwait(false);
                var n = Interlocked.Increment(ref done);
                Context.ReportProgress($"Reading feeds: {n} of {fresh.Count}", (double)n / fresh.Count);
            })).ConfigureAwait(false);
        }

        var now = Now;
        lock (_gate)
        {
            foreach (var feed in _feeds.Where(f => f.Row.Checked is not null && (f.Row.NextDue is null || f.Row.NextDue <= now)))
            {
                // due already: spread over the first minute, in no particular order, so a restart is not a burst
                feed.Row.NextDue = now + (_jitter ? TimeSpan.FromMilliseconds(Random.Shared.Next(0, 60_000)) : TimeSpan.Zero);
            }
        }

        SayHealth();
        Logger.LogInformation("rss: serving {Count} feeds, {Items:N0} items held", _feeds.Count, _feeds.Sum(f => f.Items.Count));
        if (_background)
        {
            _loop = Task.Run(() => LoopAsync(_stopping.Token));
            _probeLoop = Task.Run(() => ProbeLoopAsync(_stopping.Token));
        }
    }

    /// <summary>
    /// The store read into the feeds the settings list; feeds no longer listed marked, and forgotten 30 days on. A line no
    /// feed in the store is known by takes over the feed it is the new address of (<see cref="Successor"/>), its kept items
    /// with it, so following feed.md's advice to put a moved feed's new address in the settings loses nothing.
    /// </summary>
    private void Load(IReadOnlyList<FeedLine> lines)
    {
        var now = Now;
        var rows = Store.Feeds().ToDictionary(r => r.Address, StringComparer.Ordinal);
        var matched = lines.Select(line => rows.Remove(line.Key, out var held) ? held : null).ToArray();
        for (var i = 0; i < lines.Count; i++)
        {
            if (matched[i] is null && Successor(lines[i].Key, rows.Values) is { } was)
            {
                rows.Remove(was.Address);
                matched[i] = Rekeyed(was, lines[i].Key);
            }
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var row = matched[i] ?? new FeedRow { Address = line.Key };
            row.Removed = null;
            // a feed found gone is asked again after a restart or an edit (spec 7.14.8)
            row.Gone = false;
            Store.Save(row);
            _feeds.Add(new FeedState(line, row));
        }

        // what a length kept in the store can belong to: a cover of a feed still kept, an enclosure of an item still kept
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.Values)
        {
            if (row.Removed is null)
            {
                row.Removed = now;
                Store.Save(row);
            }
            else if (now - row.Removed > RemovedKeptFor)
            {
                Store.Forget(row.Address);
                Logger.LogInformation("rss: {Address} was taken out of the settings over {Days} days ago; its items are forgotten", row.Address, RemovedKeptFor.TotalDays);
                continue;
            }

            if (row.Data?.Image is { } image)
            {
                used.Add(image);
            }
        }

        foreach (var feed in _feeds)
        {
            if (feed.Row.Data?.Image is { } image)
            {
                used.Add(image);
            }
        }

        var byAddress = _feeds.ToDictionary(f => f.Row.Address, StringComparer.Ordinal);
        foreach (var item in Store.Items())
        {
            foreach (var enclosure in item.Head.Enclosures)
            {
                used.Add(enclosure.Url);
            }

            if (byAddress.TryGetValue(item.Feed, out var feed))
            {
                feed.Items.Add(item);
            }
        }

        var unused = new List<string>();
        foreach (var length in Store.Lengths())
        {
            if (!used.Contains(length.Url))
            {
                unused.Add(length.Url);
                continue;
            }

            // a file found not there is asked again soon after a restart, as a feed found gone is; it stays hidden till then
            _lengths[length.Url] = length.Dead ? length with { Failed = null } : length;
        }

        // lengths of addresses nothing refers to any more (items pruned or forgotten, signed addresses that rotate): let go
        if (unused.Count > 0)
        {
            Store.ForgetLengths(unused);
            Logger.LogInformation("rss: let go of the lengths of {Count} files no item or cover refers to any more", unused.Count);
        }
    }

    /// <summary>
    /// The feed in the store, known by no line now, that <paramref name="key"/> is the new address of: where it moved
    /// permanently, where its page led, or its own address with http and https swapped. The latest checked where more than one is.
    /// </summary>
    private static FeedRow? Successor(string key, IEnumerable<FeedRow> unclaimed)
    {
        var kin = Kin(key);
        return unclaimed
            .Where(r => new[] { r.Address, r.Current, r.MovedTo, r.FoundAt }.Any(a => a is not null && Kin(a) == kin))
            .MaxBy(r => r.Checked ?? DateTimeOffset.MinValue);
    }

    /// <summary>An address as a feed's addresses are matched: without its scheme, so http and https are the same.</summary>
    private static string? Kin(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.Authority.ToLowerInvariant() + uri.PathAndQuery : null;

    /// <summary>A feed in the store, and its items, known by a new address from now on; what pointed at that address put by.</summary>
    private FeedRow Rekeyed(FeedRow was, string key)
    {
        var kin = Kin(key);
        var row = was.WithAddress(key);
        if (row.Current is { } current && Kin(current) == kin)
        {
            row.Current = null;
        }

        if (row.FoundAt is { } found && Kin(found) == kin)
        {
            row.FoundAt = null;
        }

        row.MovedTo = row.Current is { } still && row.FoundAt is null && !string.Equals(still, key, StringComparison.Ordinal) ? still : null;
        Store.Rekey(was.Address, row);
        Logger.LogInformation("rss: {Address} is the new address of {Was}; its kept items are kept under it", key, was.Address);
        return row;
    }

    public override async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        foreach (var loop in new[] { _loop, _probeLoop })
        {
            if (loop is null)
            {
                continue;
            }

            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_spool is not null)
        {
            await _spool.DisposeAsync().ConfigureAwait(false);
        }

        _http?.Dispose();
        _store?.Dispose();
        _stopping.Dispose();
        _probeWake.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await RefreshDueAsync(ct).ConfigureAwait(false) > 0)
                {
                    WakeProbes();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogWarning(ex, "rss: a pass over the feeds failed; trying again shortly");
            }

            DateTimeOffset? next;
            lock (_gate)
            {
                next = _feeds.Where(f => !f.Row.Gone).Select(f => f.Row.NextDue).Min();
            }

            var wait = next is { } at ? at - Now : TimeSpan.FromMinutes(1);
            await Task.Delay(TimeSpan.FromTicks(Math.Clamp(wait.Ticks, TimeSpan.FromSeconds(5).Ticks, TimeSpan.FromMinutes(1).Ticks)), _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The size probes' own loop (spec 7.14.6), apart from the feeds', so a long list of files or a host that does not
    /// answer never holds up a read: a pass of at most <see cref="ProbesPerPass"/>, straight on to the next while there is
    /// more, else a wait of a minute, or until a read brings new files.
    /// </summary>
    private async Task ProbeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var asked = 0;
            try
            {
                asked = await ProbePendingAsync(ct, ProbesPerPass).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogWarning(ex, "rss: a pass of size probes failed; trying again shortly");
            }

            if (asked < ProbesPerPass)
            {
                try
                {
                    await _probeWake.WaitAsync(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private void WakeProbes()
    {
        try
        {
            if (_probeWake.CurrentCount == 0)
            {
                _probeWake.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
    }

    // --- reading feeds -----------------------------------------------------------------------------------------------

    /// <summary>Reads every feed that is due (all of them with <paramref name="all"/>), a few at a time and two to a host.</summary>
    internal async Task<int> RefreshDueAsync(CancellationToken ct, bool all = false)
    {
        var now = Now;
        List<FeedState> due;
        lock (_gate)
        {
            due = _feeds.Where(f => !f.Row.Gone && (all || f.Row.NextDue is null || f.Row.NextDue <= now)).ToList();
        }

        await Task.WhenAll(due.Select(feed => Http.InBackgroundAsync(feed.ReadFrom, () => ReadAsync(feed, ct), ct))).ConfigureAwait(false);
        if (due.Count > 0)
        {
            SayHealth();
        }

        return due.Count;
    }

    /// <summary>
    /// One read of a feed, and what follows from it: its items merged, its next read set, its folder made again. Whatever
    /// goes wrong that the read does not expect (a body that will not decompress, a figure too large, the store) is a
    /// failed read like any other, so the feed is asked again after the usual wait and the tile says it is failing.
    /// </summary>
    private async Task<bool> ReadAsync(FeedState feed, CancellationToken ct)
    {
        try
        {
            return await ReadOnceAsync(feed, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            Logger.LogWarning(ex, "rss: reading {Address} went wrong", feed.Row.Address);
            var now = Now;
            lock (_gate)
            {
                feed.Row.Checked = now;
                Failed(feed.Row, $"reading it went wrong ({ex.Message})");
                Settle(feed, now, null, null);
            }

            return true;
        }
    }

    private async Task<bool> ReadOnceAsync(FeedState feed, CancellationToken ct)
    {
        var row = feed.Row;
        var from = feed.ReadFrom;
        var fetched = await Http.FetchFeedAsync(from, row.ETag, row.LastModified, row.BodyHash, ct).ConfigureAwait(false);
        string? foundAt = null;

        // an address that is a page linking to one feed: that feed, and feed.md says where it was found
        if (fetched is Fetched.Read { What: FeedRead.Page { Feeds: [var only], BotCheck: false } })
        {
            foundAt = only.AbsoluteUri;
            fetched = await Http.FetchFeedAsync(only, null, null, null, ct).ConfigureAwait(false);
        }

        // itunes:new-feed-url: the publisher says the feed has moved; it is used once it has been read there
        if (fetched is Fetched.Read { What: FeedRead.Feed { Data.NewFeedUrl: { } moved } } && FeedLine.ParseAddress(moved) is { } movedTo
            && !string.Equals(FeedLine.Normalised(movedTo), FeedLine.Normalised(from), StringComparison.Ordinal))
        {
            var there = await Http.FetchFeedAsync(movedTo, null, null, null, ct).ConfigureAwait(false);
            if (there is Fetched.Read { What: FeedRead.Feed } readThere)
            {
                Logger.LogInformation("rss: {From} says the feed has moved to {To} (itunes:new-feed-url); reading it there", from, movedTo);
                fetched = readThere with { Final = movedTo, Permanent = true };
            }
        }

        var now = Now;
        lock (_gate)
        {
            row.Checked = now;
            TimeSpan? asked = null;
            string? askedBy = null;
            switch (fetched)
            {
                case Fetched.Unchanged unchanged:
                    Validators(row, unchanged.ETag, unchanged.LastModified, null);
                    Moved(feed, unchanged.Final, unchanged.Permanent, foundAt);
                    row.Result = unchanged.Downgraded ? "unchanged (it redirects from https to http)" : "unchanged";
                    row.Problem = null;
                    row.Failures = 0;
                    (asked, askedBy) = Asked(row.Data, unchanged.MaxAge);
                    break;

                case Fetched.Read { What: FeedRead.Feed { Data: var data, Note: var note } } read:
                    Validators(row, read.ETag, read.LastModified, read.Hash);
                    Moved(feed, read.Final, read.Permanent, foundAt);
                    var added = Merge(feed, data, now);
                    row.Result = (added switch { 0 => "no new items", 1 => "1 new item", _ => $"{added} new items" })
                        + (read.Downgraded ? " (it redirects from https to http)" : "");
                    row.Problem = note;
                    row.Failures = 0;
                    (asked, askedBy) = Asked(data, read.MaxAge);
                    break;

                case Fetched.Read { What: FeedRead.Page page }:
                    Failed(row, page.BotCheck
                        ? "the site answered with a bot check instead of the feed; look for another address for it (a site's API often has one)"
                        : page.Feeds.Count == 0
                            ? "the address is a web page that links to no feed"
                            : $"the address is a web page that links to {page.Feeds.Count} feeds; put one of them in the settings: {string.Join(", ", page.Feeds.Select(f => f.AbsoluteUri))}");
                    break;

                case Fetched.Read { What: FeedRead.Refused refused }:
                    Failed(row, $"what the address sent is not a feed this source reads: {refused.Why}");
                    break;

                case Fetched.Gone:
                    row.Gone = true;
                    row.Problem = "the feed is gone (HTTP 410); it is not checked again until the source is edited or restarted";
                    row.Result = "gone";
                    break;

                case Fetched.Failed failed:
                    Failed(row, failed.Problem);
                    if (failed.RetryAfter is { } retry)
                    {
                        (asked, askedBy) = (retry, "Retry-After");
                    }

                    break;
            }

            Settle(feed, now, asked, askedBy);
        }

        return true;
    }

    /// <summary>After a read, good or failed: its next read set, its problem worded, the row saved, its folder made again. Under the lock.</summary>
    private void Settle(FeedState feed, DateTimeOffset now, TimeSpan? asked, string? askedBy)
    {
        var row = feed.Row;
        Schedule(row, now, asked, askedBy);
        if (row.Problem is { } problem && row.Failures > 0)
        {
            row.Problem = $"the last {(row.Failures == 1 ? "check" : $"{row.Failures} checks")} failed ({problem}); checking again at {RssDocuments.Date(row.NextDue!.Value, _zone)}";
        }

        try
        {
            Store.Save(row);
        }
        catch (Exception ex)
        {
            // held in memory still: the next read saves it, and the folder shows what was read meanwhile
            Logger.LogWarning(ex, "rss: {Address} could not be saved to feeds.db", row.Address);
        }

        Changed(feed);
    }

    private void Failed(FeedRow row, string problem)
    {
        row.Failures++;
        row.Problem = problem;
        row.Result = "failed";
        Logger.LogInformation("rss: {Address} could not be read: {Problem}", row.Address, problem);
    }

    private static void Validators(FeedRow row, string? etag, string? lastModified, string? hash)
    {
        row.ETag = etag;
        row.LastModified = lastModified;
        if (hash is not null)
        {
            row.BodyHash = hash;
        }
    }

    /// <summary>Where the feed is read from after this read: a permanent move's end, or the page's feed; feed.md says either.</summary>
    private void Moved(FeedState feed, Uri final, bool permanent, string? foundAt)
    {
        var row = feed.Row;
        if (foundAt is not null)
        {
            row.FoundAt = foundAt;
            row.Current = foundAt;
        }

        if (permanent && !string.Equals(FeedLine.Normalised(final), FeedLine.Normalised(feed.ReadFrom), StringComparison.Ordinal))
        {
            Logger.LogInformation("rss: {Address} has moved permanently to {To}", row.Address, final);
            row.Current = final.AbsoluteUri;
        }

        row.MovedTo = row.Current is { } current && foundAt is null && row.FoundAt is null
            && !string.Equals(current, feed.Line.Key, StringComparison.Ordinal) ? current : null;
    }

    /// <summary>The longest the feed or its server asks to be left (its ttl or update period, Cache-Control's max-age), and by what.</summary>
    private static (TimeSpan?, string?) Asked(FeedData? data, TimeSpan? maxAge)
    {
        var asks = new List<(TimeSpan Span, string By)>();
        if (data?.Asks is { } span)
        {
            asks.Add((span, data.AsksBy ?? "the feed"));
        }

        if (maxAge is { } age)
        {
            asks.Add((age, "Cache-Control max-age"));
        }

        if (asks.Count == 0)
        {
            return (null, null);
        }

        var longest = asks.MaxBy(a => a.Span);
        return (longest.Span, longest.By);
    }

    /// <summary>
    /// When the feed is next read (spec 7.14.7): the setting's interval (15 minutes at the least), longer where the feed or its
    /// server asks for longer (a day at the most), and after failures doubled for each, up to a day.
    /// </summary>
    private void Schedule(FeedRow row, DateTimeOffset now, TimeSpan? asked, string? askedBy)
    {
        var interval = _settings.Interval;
        string? why = null;
        if (asked is { } ask && Math.Min(ask.Ticks, RssSettings.LongestInterval.Ticks) > interval.Ticks)
        {
            interval = TimeSpan.FromTicks(Math.Min(ask.Ticks, RssSettings.LongestInterval.Ticks));
            why = $"the feed asks for {Words(ask)}: {askedBy}{(ask > RssSettings.LongestInterval ? "; a day at the most" : "")}";
        }

        if (row.Failures > 0)
        {
            var backoff = TimeSpan.FromTicks(Math.Min(_settings.Interval.Ticks * (1L << Math.Min(row.Failures, 20)), RssSettings.LongestInterval.Ticks));
            if (backoff > interval)
            {
                interval = backoff;
                why = $"after {row.Failures} failed {(row.Failures == 1 ? "check" : "checks")}";
            }
        }

        row.Interval = interval;
        row.IntervalWhy = why;
        row.NextDue = now + interval;
    }

    private static string Words(TimeSpan span)
        => span.TotalMinutes < 120 ? $"{span.TotalMinutes:0} minutes" : span.TotalHours < 48 ? $"{span.TotalHours:0.#} hours" : $"{span.TotalDays:0.#} days";

    /// <summary>
    /// A read's items merged into what is held (spec 7.14.5): new ones named once and for good, changed ones updated in place,
    /// ones gone from the feed kept (or, with history off, let go), and what the forget and limit settings say pruned.
    /// Returns how many are new. Under the lock.
    /// </summary>
    private int Merge(FeedState feed, FeedData data, DateTimeOffset now)
    {
        var row = feed.Row;
        row.Data = data;
        row.Folder ??= data.Title;
        var held = feed.Items.ToDictionary(i => i.Key, StringComparer.Ordinal);
        var taken = new HashSet<string>(feed.Items.Select(i => i.Stem), StringComparer.OrdinalIgnoreCase);
        var inFeed = new HashSet<string>(StringComparer.Ordinal);
        var save = new List<ItemRow>();
        var added = 0;
        foreach (var item in data.Items)
        {
            var key = item.Key;
            if (!inFeed.Add(key))
            {
                continue; // twice in one read: the first stands
            }

            var head = item with { Body = null };
            var body = item.Body is null ? null : ItemRow.Zip(item.Body);
            if (held.TryGetValue(key, out var existing))
            {
                var changed = !SameHead(existing.Head, head) || !string.Equals(existing.Body is null ? null : ItemRow.Unzip(existing.Body), item.Body, StringComparison.Ordinal);
                if (changed || !existing.InFeed || existing.Left is not null)
                {
                    if (changed)
                    {
                        AskAgainWhereChanged(existing.Head.Enclosures, head.Enclosures);
                        existing.Head = head;
                        existing.Body = body;
                        existing.Version++;
                    }

                    existing.InFeed = true;
                    existing.Left = null;
                    save.Add(existing);
                }

                continue;
            }

            var created = new ItemRow
            {
                Feed = row.Address,
                Key = key,
                Stem = RssNames.Unique(RssNames.Stem(item), taken),
                FirstSeen = now,
                InFeed = true,
                Head = head,
                Body = body,
                Version = 1,
            };
            feed.Items.Add(created);
            save.Add(created);
            added++;
        }

        var delete = new List<ItemRow>();
        foreach (var item in feed.Items.Where(i => !inFeed.Contains(i.Key)))
        {
            if (!item.InFeed)
            {
                continue; // gone before this read: kept, or hidden with history off
            }

            if (_settings.KeepHistory)
            {
                item.InFeed = false;
                item.Left = now;
                save.Add(item);
            }
            else
            {
                delete.Add(item);
            }
        }

        delete.AddRange(Prune(feed, now, delete));
        foreach (var gone in delete)
        {
            feed.Items.Remove(gone);
            save.Remove(gone);
        }

        Store.SaveItems(save, delete.Select(d => (d.Feed, d.Key)));
        return added;
    }

    /// <summary>Items no longer in the feed past the forget setting's days, then the oldest of them past the limit's count.</summary>
    private IEnumerable<ItemRow> Prune(FeedState feed, DateTimeOffset now, List<ItemRow> going)
    {
        var gone = feed.Items.Where(i => !i.InFeed && !going.Contains(i)).OrderBy(i => i.Head.Published ?? i.FirstSeen).ToList();
        var pruned = new List<ItemRow>();
        if (_settings.ForgetAfter is { } forgetAfter)
        {
            pruned.AddRange(gone.Where(i => now - (i.Head.Published ?? i.FirstSeen) > forgetAfter));
        }

        if (_settings.MaxItemsPerFeed > 0)
        {
            var over = feed.Items.Count - going.Count - pruned.Count - _settings.MaxItemsPerFeed;
            pruned.AddRange(gone.Except(pruned).Take(Math.Max(0, over)));
        }

        return pruned;
    }

    /// <summary>
    /// An enclosure the feed now lists with another length or type, whose probe failed or found no file: asked again at the
    /// next pass, not after its backoff, since the publisher has changed it (a file listed before it reached the server, say).
    /// </summary>
    private void AskAgainWhereChanged(IReadOnlyList<FeedEnclosure> before, IReadOnlyList<FeedEnclosure> now)
    {
        foreach (var enclosure in now)
        {
            if (before.FirstOrDefault(b => b.Url == enclosure.Url) is { } was && was != enclosure
                && _lengths.TryGetValue(enclosure.Url, out var known) && known.Length is null && known.Failed is not null)
            {
                var again = known with { Failed = null, Failures = 0 };
                _lengths[enclosure.Url] = again;
                Store.SaveLength(again);
            }
        }
    }

    private static bool SameHead(FeedItem a, FeedItem b)
        => JsonSerializer.Serialize(a, FeedJson.Default.FeedItem) == JsonSerializer.Serialize(b, FeedJson.Default.FeedItem);

    /// <summary>A feed's folder is made again at the next listing, and the folders above it. Under the lock.</summary>
    private void Changed(FeedState feed)
    {
        feed.Version++;
        _layoutVersion++;
    }

    /// <summary>The tile: Degraded while any feed's last read failed, naming up to three (spec 7.14.8).</summary>
    private void SayHealth()
    {
        List<string> failing;
        int total;
        lock (_gate)
        {
            failing = _feeds.Where(f => f.Row.Gone || f.Row.Failures > 0).Select(f => f.FolderName).ToList();
            total = _feeds.Count;
        }

        HoldDegraded("feeds", failing.Count == 0 ? null
            : $"{failing.Count} of {total} feeds can't be read: {string.Join(", ", failing.Take(3))}{(failing.Count > 3 ? ", …" : "")}");
    }

    // --- sizes -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Asks the publisher for the length of every enclosure and cover not asked yet (spec 7.14.6), newest items first, a few at
    /// a time and two to a host, at most <paramref name="most"/>. A length found is kept for good. A probe that failed, or
    /// found no file there (404, 410: hidden meanwhile), is asked again after <see cref="ProbeAgain"/>. Returns how many were asked.
    /// </summary>
    internal async Task<int> ProbePendingAsync(CancellationToken ct, int? most = null)
    {
        if (!_settings.Enclosures)
        {
            return 0;
        }

        var now = Now;
        var wanted = new List<(string Url, FeedState Feed, DateTimeOffset When, bool Cover)>();
        lock (_gate)
        {
            foreach (var feed in _feeds)
            {
                if (feed.Row.Data?.Image is { } image)
                {
                    wanted.Add((image, feed, DateTimeOffset.MaxValue, true));
                }

                foreach (var item in Visible(feed))
                {
                    var (episode, _, attachments) = FeedFiles.Sort(item.Head.Enclosures);
                    foreach (var enclosure in attachments.Prepend(episode).OfType<FeedEnclosure>())
                    {
                        wanted.Add((enclosure.Url, feed, item.Head.Changed ?? item.FirstSeen, false));
                    }
                }
            }
        }

        var pending = wanted
            .Where(w => Uri.TryCreate(w.Url, UriKind.Absolute, out _))
            .Where(w => !_lengths.TryGetValue(w.Url, out var known)
                || known.Length is null && (known.Failed is not { } failed || now - failed >= ProbeAgain(known.Failures))
                || w.Cover && known.Length is not null && now - Latest(known.Probed, known.Failed) >= CoverAgainAfter)
            .OrderByDescending(w => w.When)
            .DistinctBy(w => w.Url)
            .Take(most ?? int.MaxValue)
            .ToList();
        if (pending.Count == 0)
        {
            return 0;
        }

        Logger.LogDebug("rss: asking the length of {Count} files", pending.Count);
        await Task.WhenAll(pending.Select(p => Uri.TryCreate(p.Url, UriKind.Absolute, out var uri)
            ? Http.InBackgroundAsync(uri, async () =>
            {
                var (probed, final) = await Http.ProbeAsync(uri, ct).ConfigureAwait(false);
                var at = Now;
                var before = _lengths.TryGetValue(p.Url, out var known) ? known : null;
                var failures = (before?.Failures ?? 0) + 1;
                var row = probed.Length is { } length ? new LengthRow(p.Url, length, false, at, null)
                    : before?.Length is not null ? before with { Failed = at } // a cover asked again: the length known stands till the next try
                    : probed.Dead ? new LengthRow(p.Url, null, true, at, at, failures)
                    : new LengthRow(p.Url, null, false, null, at, failures);
                if (probed.Problem is not null)
                {
                    Logger.LogDebug("rss: the length of {Url} could not be found ({Problem}); asking again in {Wait}", p.Url, probed.Problem, ProbeAgain(failures));
                }

                if (probed.RangeIgnored)
                {
                    RangeIgnored(uri, p.Url);
                }

                // the address the probe ended at is the one the first open reads, so what it serves is the length it found
                if (final is not null && final != uri)
                {
                    _pins[p.Url] = (final, RssHttp.UsableUntil(final, at));
                }

                _lengths[p.Url] = row;
                Store.SaveLength(row);
                lock (_gate)
                {
                    Changed(p.Feed);
                }

                return true;
            }, ct, RssHttp.Lane.Probes)
            : Task.FromResult(false))).ConfigureAwait(false);
        return pending.Count;
    }

    private static DateTimeOffset Latest(DateTimeOffset? a, DateTimeOffset? b)
        => a is { } x && b is { } y ? (x > y ? x : y) : a ?? b ?? DateTimeOffset.MinValue;

    /// <summary>How long after its last failure a probe that has failed so many times in a row is tried again: an hour, doubled for each failure after, a week at the most.</summary>
    internal static TimeSpan ProbeAgain(int failures)
        => TimeSpan.FromTicks(Math.Min(ProbeAgainAfter.Ticks << Math.Clamp(failures - 1, 0, 20), ProbeAgainAtMost.Ticks));

    private void RangeIgnored(Uri address, string url)
    {
        if (_rangeIgnored.TryAdd(address.Host, 0))
        {
            Logger.LogInformation("rss: {Host} sends files whole when asked for a range ({Url}); its files are copied to the cache as they are read", address.Host, url);
        }
    }

    /// <summary>The length a file of the enclosure lists with: what the probe found, else the feed's; null while neither is known, or the file is gone.</summary>
    private long? LengthOf(FeedEnclosure enclosure)
        => _lengths.TryGetValue(enclosure.Url, out var known)
            ? known.Dead ? null : known.Length ?? enclosure.Length
            : enclosure.Length;

    // --- the tree ----------------------------------------------------------------------------------------------------

    /// <summary>The items a feed's folder shows: those in the feed, and with history on those kept from before.</summary>
    private IEnumerable<ItemRow> Visible(FeedState feed)
        => feed.Items.Where(i => i.InFeed || _settings.KeepHistory && i.Left is not null);

    /// <summary>The items a feed's folder shows, newest first (by name where two are as new).</summary>
    private List<ItemRow> Ordered(FeedState feed)
        => Visible(feed).OrderByDescending(i => i.Head.Changed ?? i.FirstSeen).ThenBy(i => i.Stem, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The root's and the groups' folders, made from the feeds' names; made again after any change.</summary>
    private (Dictionary<string, Node> Folders, Dictionary<string, IReadOnlyList<Node>> Children) Layout()
    {
        lock (_gate)
        {
            if (_layout is { } held && held.Version == _layoutVersion)
            {
                return (held.Folders, held.Children);
            }

            var folders = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase) { [""] = new Node.Root() };
            var rootChildren = new List<Node>();
            var groupChildren = new Dictionary<string, List<Node>>(StringComparer.OrdinalIgnoreCase);
            var rootTaken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RssNames.Opml };
            var groupNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // groups keep their names over feeds at the root
            foreach (var group in _feeds.Select(f => f.Line.Group).OfType<string>().Select(RssNames.Folder))
            {
                if (!groupNames.ContainsKey(group))
                {
                    var name = RssNames.Unique(group, rootTaken);
                    groupNames[group] = name;
                    groupChildren[name] = [];
                }
            }

            var groupTaken = groupNames.Values.ToDictionary(n => n, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
            foreach (var feed in _feeds)
            {
                var newest = Visible(feed).Select(i => i.Head.Changed ?? i.FirstSeen).DefaultIfEmpty(feed.Row.Checked ?? Now).Max();
                if (feed.Line.Group is { } group)
                {
                    var groupName = groupNames[RssNames.Folder(group)];
                    var name = RssNames.Unique(feed.FolderName, groupTaken[groupName]);
                    var node = new Node.Feed(VfsEntry.Directory(name, newest), feed);
                    groupChildren[groupName].Add(node);
                    folders[groupName + "/" + name] = node;
                }
                else
                {
                    var name = RssNames.Unique(feed.FolderName, rootTaken);
                    var node = new Node.Feed(VfsEntry.Directory(name, newest), feed);
                    rootChildren.Add(node);
                    folders[name] = node;
                }
            }

            foreach (var (name, children) in groupChildren)
            {
                var newest = children.Select(c => c.Entry.Modified).Max();
                var node = new Node.Group(VfsEntry.Directory(name, newest), name);
                folders[name] = node;
                rootChildren.Insert(0, node);
            }

            rootChildren.Add(new Node.Opml(VfsEntry.File(RssNames.Opml, OpmlBytes().Length, Now)));
            var all = new Dictionary<string, IReadOnlyList<Node>>(StringComparer.OrdinalIgnoreCase) { [""] = rootChildren };
            foreach (var (name, children) in groupChildren)
            {
                all[name] = children;
            }

            _layout = (_layoutVersion, folders, all);
            return (folders, all);
        }
    }

    /// <summary>A feed's folder: feed.md, folder.jpg, then each item's Markdown and files, newest first. Made again after a change.</summary>
    private IReadOnlyList<Node> FeedChildren(FeedState feed)
    {
        lock (_gate)
        {
            if (feed.Listing is { } held && held.Version == feed.Version)
            {
                return held.Nodes;
            }

            var nodes = new List<Node>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RssNames.FeedMarkdown, RssNames.Cover };
            var items = Ordered(feed);
            var dirty = new List<ItemRow>();
            foreach (var item in items)
            {
                taken.Add(item.Stem + ".md");
            }

            var files = new List<Node>();
            foreach (var item in items)
            {
                var when = item.Head.Changed ?? item.FirstSeen;
                var (context, length) = MarkdownOf(feed, item, dirty);
                files.Add(new Node.ItemMarkdown(VfsEntry.File(item.Stem + ".md", length, when, item.Head.Published ?? item.FirstSeen), feed, item));
                foreach (var file in context.Attachments.Prepend(context.Episode).OfType<ItemFile>())
                {
                    if (file.FileName is { } name && file.Length is { } size)
                    {
                        files.Add(new Node.Enclosure(VfsEntry.File(name, size, when), file.Enclosure.Url));
                    }
                }
            }

            var feedMd = FeedMarkdownBytes(feed, items);
            nodes.Add(new Node.FeedMarkdown(VfsEntry.File(RssNames.FeedMarkdown, feedMd.Length, feed.Row.Checked ?? Now), feed));
            if (_settings.Enclosures && feed.Row.Data?.Image is { } image && _lengths.TryGetValue(image, out var cover) && cover.Length is { } coverLength && !cover.Dead)
            {
                nodes.Add(new Node.Cover(VfsEntry.File(RssNames.Cover, coverLength, feed.Row.Checked), image));
            }

            nodes.AddRange(files);
            if (dirty.Count > 0)
            {
                Store.SaveItems(dirty, []);
            }

            feed.Listing = (feed.Version, nodes);
            return nodes;
        }
    }

    /// <summary>
    /// What an item's Markdown is made from, and its length: from what the store kept where it was made from the same things,
    /// else made now (and kept, in <paramref name="dirty"/>). Under the lock.
    /// </summary>
    private (ItemContext Context, long Length) MarkdownOf(FeedState feed, ItemRow item, List<ItemRow> dirty)
    {
        var context = ContextOf(feed, item);
        var signature = Signature(context, item);
        if (item.MarkdownSignature != signature || item.MarkdownLength < 0)
        {
            item.MarkdownLength = RssDocuments.Item(item.Item, context, _zone).Length;
            item.MarkdownSignature = signature;
            dirty.Add(item);
        }

        return (context, item.MarkdownLength);
    }

    private string Signature(ItemContext context, ItemRow item)
    {
        var sb = new StringBuilder();
        sb.Append(RssDocuments.Format).Append('|').Append(item.Version).Append('|').Append(_zone.Id).Append('|').Append(context.FeedTitle)
            .Append('|').Append(item.Stem).Append('|').Append(context.NotInFeedSince?.ToUnixTimeMilliseconds());
        foreach (var file in context.Attachments.Prepend(context.Episode).OfType<ItemFile>())
        {
            sb.Append('|').Append(file.FileName).Append(':').Append(file.Length);
        }

        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..24];
    }

    /// <summary>An item's files as its Markdown names them, and what else its Markdown says beyond the item.</summary>
    private ItemContext ContextOf(FeedState feed, ItemRow item)
    {
        var (episode, alsoAs, attachments) = FeedFiles.Sort(item.Head.Enclosures);
        var shown = _settings.Enclosures;
        ItemFile? episodeFile = episode is null ? null
            : new ItemFile(episode, shown && LengthOf(episode) is not null ? item.Stem + FeedFiles.Extension(episode) : null, LengthOf(episode));
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attachmentFiles = attachments.Select(a =>
        {
            var name = RssNames.Unique($"{item.Stem} - {FeedFiles.OwnName(a)}", taken);
            return new ItemFile(a, shown && LengthOf(a) is not null ? name : null, LengthOf(a));
        }).ToList();
        return new ItemContext(feed.FolderName, episodeFile, alsoAs, attachmentFiles, item.FirstSeen, item.InFeed ? null : item.Left);
    }

    private byte[] FeedMarkdownBytes(FeedState feed, IReadOnlyList<ItemRow> items)
    {
        var row = feed.Row;
        var inFeed = items.Count(i => i.InFeed);
        var context = new FeedContext(feed.Line.Address.AbsoluteUri, feed.FolderName, row.Checked, row.Result, row.Interval > TimeSpan.Zero ? row.Interval : _settings.Interval,
            row.IntervalWhy, inFeed, items.Count - inFeed, row.MovedTo, row.FoundAt, row.Problem, items.Select(i => i.Stem).ToList());
        return RssDocuments.Feed(row.Data, context, _zone);
    }

    private byte[] OpmlBytes()
    {
        var entries = new List<Opml.Entry>();
        foreach (var feed in _feeds)
        {
            entries.Add(new Opml.Entry(feed.Line.Group is { } group ? RssNames.Folder(group) : null, feed.FolderName, feed.Row.Data?.Title, feed.Line.Address.AbsoluteUri, feed.Row.Data?.Site));
        }

        return Opml.Write(Context.SourceName, entries);
    }

    // --- the VFS -----------------------------------------------------------------------------------------------------

    public override async IAsyncEnumerable<VfsEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var node in Children(VfsPath.Normalize(path)))
        {
            yield return node.Entry;
        }
    }

    public override Task<VfsEntry?> StatAsync(string path, CancellationToken ct)
    {
        var normalized = VfsPath.Normalize(path);
        return Task.FromResult(normalized.Length == 0 ? VfsEntry.Directory("") : Find(normalized)?.Entry);
    }

    public override async Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct)
    {
        if (mode.IsWrite())
        {
            throw VfsException.NotSupported("writing to a feed");
        }

        var normalized = VfsPath.Normalize(path);
        var node = Find(normalized) ?? throw VfsException.NotFound(path);
        switch (node)
        {
            case Node.Opml:
                lock (_gate)
                {
                    return new MemoryFile(OpmlBytes(), "a list of the feeds");
                }

            case Node.FeedMarkdown fm:
                lock (_gate)
                {
                    return new MemoryFile(FeedMarkdownBytes(fm.State, Ordered(fm.State)), "a feed's description");
                }

            case Node.ItemMarkdown im:
                ItemContext context;
                lock (_gate)
                {
                    context = ContextOf(im.State, im.Item);
                }

                return new MemoryFile(RssDocuments.Item(im.Item.Item, context, _zone), "an item of a feed");

            case Node.Cover cover:
                return await OpenWholeAsync(cover.Url, cover.Entry.Length, normalized, ct).ConfigureAwait(false);

            case Node.Enclosure enclosure:
                return await OpenEnclosureAsync(enclosure.Url, enclosure.Entry.Length, normalized, ct).ConfigureAwait(false);

            default:
                throw VfsException.IsADirectory(path);
        }
    }

    private IReadOnlyList<Node> Children(string path)
    {
        var (folders, children) = Layout();
        if (children.TryGetValue(path, out var list))
        {
            return list;
        }

        if (folders.TryGetValue(path, out var folder) && folder is Node.Feed feed)
        {
            return FeedChildren(feed.State);
        }

        if (Find(path) is not null)
        {
            throw VfsException.NotADirectory(path);
        }

        throw VfsException.NotFound(path);
    }

    private Node? Find(string path)
    {
        if (path.Length == 0)
        {
            return new Node.Root();
        }

        var (folders, _) = Layout();
        if (folders.TryGetValue(path, out var folder))
        {
            return folder;
        }

        var (parent, name) = VfsPath.SplitLast(path);
        IReadOnlyList<Node> siblings;
        try
        {
            siblings = Children(parent);
        }
        catch (VfsException)
        {
            return null;
        }

        return siblings.FirstOrDefault(n => n.Entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    // --- reading files -----------------------------------------------------------------------------------------------

    /// <summary>
    /// A small file read whole when opened and kept in the cache (a cover; an enclosure from a host that ignores ranges).
    /// Where the answer's length is not the length listed (a cover replaced at its address, an episode uploaded again, an
    /// ad-inserted variant), the length is corrected: the next open has the new length, and its own copy. This open stays at
    /// the length the reader was told, so it may end short or cut off.
    /// </summary>
    private async Task<IVfsFile> OpenWholeAsync(string url, long length, string path, CancellationToken ct)
    {
        if (length == 0)
        {
            return new MemoryFile([]);
        }

        var spool = _spool ?? throw VfsException.Unavailable("the source has not started");
        return await spool.OpenAsync($"rss:{url}:{length}", length, async c =>
        {
            var followed = await Http.WholeAsync(Target(url), c).ConfigureAwait(false);
            if (!followed.Response.IsSuccessStatusCode)
            {
                var status = followed.Response.StatusCode;
                followed.Dispose();
                throw Refused(status, path);
            }

            // the copy is keyed by its length, so the next open, at the corrected length, makes a copy of its own
            if (followed.Response.Content.Headers.ContentLength is { } actual && actual != length)
            {
                Corrected(url, actual, length);
            }

            return await ResponseStream.OpenAsync(followed.Response, c).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// An episode or attachment, read in ranges from the publisher as it is read (spec 7.14.6): nothing is fetched until a
    /// byte is asked for. Every stream of one open reads the address its first request ended at, so an ad-inserted podcast's
    /// variant is not changed part way; that address is used by the next opens too while it lasts. A server that ignores
    /// ranges has its files copied to the cache instead.
    /// </summary>
    private async Task<IVfsFile> OpenEnclosureAsync(string url, long length, string path, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var original))
        {
            throw VfsException.NotFound(path);
        }

        if (_rangeIgnored.ContainsKey(original.Host) || _pins.TryGetValue(url, out var p) && _rangeIgnored.ContainsKey(p.Final.Host))
        {
            return await OpenWholeAsync(url, length, path, ct).ConfigureAwait(false);
        }

        Uri? pinned = null;
        var gate = new object();
        return new RandomAccessOverStream(length, async (offset, c) =>
        {
            Uri target;
            lock (gate)
            {
                target = pinned ?? Target(url);
            }

            var followed = await Http.RangeAsync(target, offset, c).ConfigureAwait(false);
            var status = (int)followed.Response.StatusCode;
            if (status is 401 or 403 or 404 or 410 && target != original)
            {
                // a signed address that has lapsed: from the publisher's own again
                followed.Dispose();
                _pins.TryRemove(url, out _);
                lock (gate)
                {
                    pinned = null;
                }

                followed = await Http.RangeAsync(original, offset, c).ConfigureAwait(false);
                status = (int)followed.Response.StatusCode;
            }

            if (status == 416)
            {
                followed.Dispose();
                return Stream.Null;
            }

            if (status is not (200 or 206))
            {
                followed.Dispose();
                throw Refused(followed.Response.StatusCode, path);
            }

            lock (gate)
            {
                pinned ??= followed.Final;
            }

            if (followed.Final != original)
            {
                _pins[url] = (followed.Final, RssHttp.UsableUntil(followed.Final, Now));
            }

            var total = status == 206 ? followed.Response.Content.Headers.ContentRange?.Length : offset == 0 ? followed.Response.Content.Headers.ContentLength : null;
            if (total is { } actual && actual != length)
            {
                Corrected(url, actual, length);
            }

            if (status == 200 && offset > 0)
            {
                RangeIgnored(followed.Final, url);
            }

            return await ResponseStream.FromOffsetAsync(followed.Response, offset, path, null, c).ConfigureAwait(false);
        }, maxStreams: 4, maxSkipBytes: 1 << 20);
    }

    /// <summary>Where an enclosure is read from: the address its last read or probe ended at while that lasts, else its own.</summary>
    private Uri Target(string url)
        => _pins.TryGetValue(url, out var pin) && pin.Until > Now ? pin.Final : new Uri(url);

    /// <summary>A size found wrong as a file was read: kept, and the next listing has it (spec 7.14.6).</summary>
    private void Corrected(string url, long actual, long listed)
    {
        Logger.LogInformation("rss: {Url} is {Actual:N0} bytes, not the {Listed:N0} listed; the listing is corrected", url, actual, listed);
        var row = new LengthRow(url, actual, false, Now, null);
        _lengths[url] = row;
        Store.SaveLength(row);
        lock (_gate)
        {
            foreach (var feed in _feeds.Where(f => f.Row.Data?.Image == url || f.Items.Any(i => i.Head.Enclosures.Any(e => e.Url == url))))
            {
                Changed(feed);
            }
        }
    }

    private static VfsException Refused(HttpStatusCode status, string path) => (int)status switch
    {
        404 or 410 => new VfsException(VfsError.NotFound, $"'{path}': the publisher no longer has it (HTTP {(int)status})"),
        401 or 403 => new VfsException(VfsError.AccessDenied, $"'{path}': the publisher refused it (HTTP {(int)status})"),
        _ => new VfsException(VfsError.IoError, $"'{path}': the publisher answered HTTP {(int)status}"),
    };

    // --- counting ----------------------------------------------------------------------------------------------------

    /// <summary>"Count files on start": the whole tree is held, so the count is made from it and asks nothing.</summary>
    public Task CountFilesAsync(CancellationToken ct)
    {
        long files = 0, folders = 0;
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.Count > 0)
        {
            var path = pending.Pop();
            foreach (var node in Children(path))
            {
                if (node.Entry.IsDirectory)
                {
                    folders++;
                    pending.Push(path.Length == 0 ? node.Entry.Name : path + "/" + node.Entry.Name);
                }
                else
                {
                    files++;
                }
            }
        }

        Counters.Set(files, folders, EnumerationState.Complete);
        return Task.CompletedTask;
    }

    // --- for tests ---------------------------------------------------------------------------------------------------

    /// <summary>The feeds as held, for tests.</summary>
    internal IReadOnlyList<FeedState> Feeds
    {
        get
        {
            lock (_gate)
            {
                return _feeds.ToList();
            }
        }
    }

    /// <summary>The lengths as found, for tests.</summary>
    internal IReadOnlyDictionary<string, LengthRow> Lengths => _lengths;
}
