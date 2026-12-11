using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AnyFS.Mounts.Http;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using AnyFS.Sources.Rss;

namespace AnyFS.Sources.Tests.Rss;

/// <summary>The RSS source against <see cref="FakeFeeds"/> (spec 7.14): its tree, its reads, its history, its episodes.</summary>
[TestClass]
public class RssSourceTests
{
    private readonly List<IAsyncDisposable> _cleanup = [];
    private readonly List<IDisposable> _contexts = [];

    [TestCleanup]
    public async Task Cleanup()
    {
        foreach (var d in Enumerable.Reverse(_cleanup))
        {
            await d.DisposeAsync();
        }

        foreach (var c in _contexts)
        {
            c.Dispose();
        }
    }

    private FakeFeeds Fake()
    {
        var fake = new FakeFeeds();
        _cleanup.Add(fake);
        return fake;
    }

    private TestSourceContext Context()
    {
        var context = new TestSourceContext("Feeds");
        _contexts.Add(context);
        return context;
    }

    internal static async Task<RssSource> StartAsync(RssSettings settings, TestSourceContext context, FakeTime? time = null)
    {
        var source = new RssSource(settings, handler: null, time ?? new FakeTime(), TimeZoneInfo.Utc, background: false, jitter: false);
        await source.InitialiseAsync(context, CancellationToken.None);
        return source;
    }

    private async Task<RssSource> Start(RssSettings settings, TestSourceContext? context = null, FakeTime? time = null)
    {
        var source = await StartAsync(settings, context ?? Context(), time);
        _cleanup.Add(source);
        return source;
    }

    internal static async Task<List<VfsEntry>> ListAsync(ISource source, string path)
    {
        var entries = new List<VfsEntry>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            entries.Add(e);
        }

        return entries;
    }

    internal static async Task<byte[]> ReadAsync(ISource source, string path, long offset = 0, int? count = null)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[count ?? (int)(file.Length - offset)];
        var read = await file.ReadFullyAsync(offset, buffer, CancellationToken.None);
        return buffer[..read];
    }

    private static async Task<string> TextAsync(ISource source, string path) => Encoding.UTF8.GetString(await ReadAsync(source, path));

    private static string[] Names(IEnumerable<VfsEntry> entries) => entries.Select(e => e.Name).ToArray();

    /// <summary>A podcast feed of the episodes given, each an enclosure at its address with the length the feed claims.</summary>
    internal static byte[] Podcast(string title, params (string Title, string Day, string Url, long? Length)[] episodes)
    {
        var sb = new StringBuilder($"<?xml version=\"1.0\"?><rss version=\"2.0\"><channel><title>{title}</title><link>https://show.test/</link>");
        foreach (var (episode, day, url, length) in episodes)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<item><title>{episode}</title><guid>{url}</guid><pubDate>{day} 10:00:00 GMT</pubDate>")
              .Append(CultureInfo.InvariantCulture, $"<enclosure url=\"{url}\" type=\"audio/mpeg\"{(length is { } l ? $" length=\"{l}\"" : "")}/></item>");
        }

        return Encoding.UTF8.GetBytes(sb.Append("</channel></rss>").ToString());
    }

    // --- the tree ----------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task EachFeedIsAFolderOfItsItemsAsMarkdownBesideFeedMdWithFeedsOpmlAtTheRoot()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml" });

        CollectionAssert.AreEqual(new[] { "Plain Example", "feeds.opml" }, Names(await ListAsync(source, "")));
        var folder = await ListAsync(source, "Plain Example");
        CollectionAssert.AreEqual(new[] { "feed.md", "2026-12-10 Second post.md", "2026-12-07 First post.md", "2026-11-20 Old post.md" }, Names(folder),
            "named by each item's day where the feed wrote it (+11:00), newest first");

        foreach (var entry in folder)
        {
            var bytes = await ReadAsync(source, "Plain Example/" + entry.Name);
            Assert.AreEqual(entry.Length, bytes.Length, $"{entry.Name}: the listing's size is the file's");
        }

        var second = await TextAsync(source, "plain example/2026-12-10 SECOND POST.md");
        StringAssert.StartsWith(second, "https://blog.example.com/2026/12/second\n\n# Second post\n\n**Feed:** Plain Example  \n**Published:** Wed 9 Dec 2026 18:00 (UTC+00:00)  \n");
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.FromHours(11)), folder[1].Modified);

        var feedMd = await TextAsync(source, "Plain Example/feed.md");
        StringAssert.StartsWith(feedMd, $"{fake.Base}/rss-plain.xml\n\n# Plain Example\n\n**Site:** https://blog.example.com/  \n**Format:** RSS 2.0  \n");
        StringAssert.Contains(feedMd, "**Items:** 3 in the feed now  \n");
        StringAssert.Contains(feedMd, "**Checked every:** 120 minutes (the feed asks for 2 hours: ttl)");
        StringAssert.Contains(feedMd, "A blog about **examples**.");
        StringAssert.Contains(feedMd, "- [2026-12-10 Second post](2026-12-10%20Second%20post.md)\n");

        var opml = Opml.Read(await TextAsync(source, "feeds.opml"));
        Assert.AreEqual($"{fake.Base}/rss-plain.xml Plain Example", opml.Single().ToString());

        Assert.IsNull(await source.StatAsync("Plain Example/nothing.md", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<VfsException>(() => ListAsync(source, "Plain Example/feed.md"));
        await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync("Plain Example/feed.md", VfsOpenMode.ReadWrite, CancellationToken.None));
    }

    [TestMethod]
    public async Task FeedsInGroupsAreInTheirGroupsFolderAndFeedsOpmlReadsBackToTheList()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        fake.Serve("atom-plain.xml");
        fake.Serve("jsonfeed-1.0.json", contentType: "application/feed+json");
        var lines = $"{fake.Base}/rss-plain.xml Blogs/Plain\n{fake.Base}/atom-plain.xml Blogs/Atom\n{fake.Base}/jsonfeed-1.0.json JSON";
        var source = await Start(new RssSettings { Feeds = lines });
        CollectionAssert.AreEqual(new[] { "Blogs", "JSON", "feeds.opml" }, Names(await ListAsync(source, "")));
        CollectionAssert.AreEqual(new[] { "Plain", "Atom" }, Names(await ListAsync(source, "Blogs")));
        CollectionAssert.AreEqual(lines.Split('\n'), Opml.Read(await TextAsync(source, "feeds.opml")).Select(l => l.ToString()).ToArray());

        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);
        Assert.AreEqual(4, source.Counters.DirectoriesKnown, "Blogs, Plain, Atom, JSON");
        Assert.AreEqual(1 + 4 + 5 + 3, source.Counters.FilesKnown, "feeds.opml; each feed.md and its items; the Atom feed's enclosure");
    }

    [TestMethod]
    public async Task AFeedServedInTheWrongEncodingIsNamedRight()
    {
        var fake = Fake();
        fake.Serve("rss-utf8-served-as-latin1.xml", contentType: "text/xml; charset=ISO-8859-1");
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-utf8-served-as-latin1.xml" });
        CollectionAssert.Contains(Names(await ListAsync(source, "")), "Größe café — naïve");
    }

    // --- reading politely --------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task ARereadSendsTheValidatorsBackAndANotModifiedChangesNothing()
    {
        var fake = Fake();
        var resource = fake.Serve("rss-plain.xml");
        var time = new FakeTime();
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml" }, time: time);
        var before = await ListAsync(source, "Plain Example");

        time.Advance(TimeSpan.FromMinutes(30));
        await source.RefreshDueAsync(CancellationToken.None);
        Assert.AreEqual(1, fake.Count("/rss-plain.xml"), "not due for 120 minutes (the feed's ttl)");

        time.Advance(TimeSpan.FromMinutes(91));
        await source.RefreshDueAsync(CancellationToken.None);
        Assert.AreEqual(2, fake.Count("/rss-plain.xml"));
        var second = fake.Requests.Last(r => r.Path == "/rss-plain.xml");
        Assert.AreEqual(resource.ETag, second.IfNoneMatch);
        Assert.IsNotNull(second.IfModifiedSince);
        CollectionAssert.AreEqual(Names(before)[1..], Names(await ListAsync(source, "Plain Example"))[1..]);
        StringAssert.Contains(await TextAsync(source, "Plain Example/feed.md"), ", unchanged  \n");

        foreach (var request in fake.Requests)
        {
            Assert.AreEqual(RssHttp.UserAgent, request.UserAgent);
        }

        Assert.IsTrue(Regex.IsMatch(RssHttp.UserAgent, @"^AnyFS/\d+\.\d+\.\d+ \(\+https://github\.com/fiddyschmitt/AnyFS\)$"), RssHttp.UserAgent);
    }

    [TestMethod]
    public async Task HowOftenAFeedIsReadFollowsTheSettingItsOwnWishesTheCapAndFailures()
    {
        var fake = Fake();
        fake.Serve("rss-sy-module.xml");
        fake.Serve("rss-long-ttl.xml");
        fake.Serve("rss-empty.xml").MaxAgeSeconds = 3 * 3600;
        fake.Status("/broken.xml", 503);
        fake.Status("/busy.xml", 429, retryAfterSeconds: 5 * 3600);
        var time = new FakeTime();
        var source = await Start(new RssSettings
        {
            Feeds = string.Join('\n', new[] { "rss-sy-module.xml", "rss-long-ttl.xml", "rss-empty.xml", "broken.xml", "busy.xml" }.Select(f => $"{fake.Base}/{f}")),
            CheckMinutes = 60,
        }, time: time);
        var rows = source.Feeds.ToDictionary(f => f.Line.Address.AbsolutePath, f => f.Row);
        Assert.AreEqual(TimeSpan.FromHours(12), rows["/rss-sy-module.xml"].Interval);
        Assert.AreEqual(TimeSpan.FromDays(1), rows["/rss-long-ttl.xml"].Interval, "a day at the most");
        StringAssert.Contains(rows["/rss-long-ttl.xml"].IntervalWhy, "a day at the most");
        Assert.AreEqual(TimeSpan.FromHours(3), rows["/rss-empty.xml"].Interval, "Cache-Control max-age");
        Assert.AreEqual(TimeSpan.FromHours(2), rows["/broken.xml"].Interval, "doubled after a failure");
        Assert.AreEqual(TimeSpan.FromHours(5), rows["/busy.xml"].Interval, "Retry-After");

        time.Advance(TimeSpan.FromHours(2));
        await source.RefreshDueAsync(CancellationToken.None);
        Assert.AreEqual(TimeSpan.FromHours(4), rows["/broken.xml"].Interval, "doubled again");
        StringAssert.Contains(rows["/broken.xml"].Problem, "the last 2 checks failed (HTTP 503");
        Assert.AreEqual(1, fake.Count("/busy.xml"), "not asked again before its Retry-After");

        Assert.AreEqual(ComponentHealth.Degraded, ((TestSourceContext)ContextOf(source)).LastHealth);
        StringAssert.Contains(((TestSourceContext)ContextOf(source)).HealthReports[^1].Detail, "2 of 5 feeds can't be read");

        fake.Serve("rss-empty.xml", "/broken.xml");
        time.Advance(TimeSpan.FromHours(4));
        await source.RefreshDueAsync(CancellationToken.None);
        Assert.AreEqual(0, rows["/broken.xml"].Failures);
        Assert.AreEqual(TimeSpan.FromHours(1), rows["/broken.xml"].Interval, "back to the setting after a good read");
    }

    private ISourceContext ContextOf(RssSource source) => _contexts.OfType<TestSourceContext>().Last();

    [TestMethod]
    public async Task AFeedLargerThanTheLimitIsNotRead()
    {
        var fake = Fake();
        fake.Put("/huge.xml", new byte[RssHttp.MostFeedBytes + 1], "application/xml");
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/huge.xml" });
        StringAssert.Contains(source.Feeds.Single().Row.Problem, "larger than 50 MB");
    }

    /// <summary>The network, but a request for <see cref="Path"/> throws what <see cref="Throw"/> makes, as nothing else does.</summary>
    private sealed class ThrowingHandler() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        public string Path { get; init; } = "";

        public Func<Exception>? Throw { get; set; }

        public int Asked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == Path)
            {
                Interlocked.Increment(ref Asked);
                if (Throw is { } make)
                {
                    throw make();
                }
            }

            return base.SendAsync(request, cancellationToken);
        }
    }

    [TestMethod]
    public async Task AReadThatThrowsWhatNoReadExpectsIsAFailedReadAndWaitsItsBackoff()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        fake.Serve("rss-empty.xml", "/odd.xml");
        var handler = new ThrowingHandler { Path = "/odd.xml", Throw = () => new InvalidOperationException("something no one expected") };
        var time = new FakeTime();
        var context = Context();
        var source = new RssSource(new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml\n{fake.Base}/odd.xml", CheckMinutes = 60 }, handler, time, TimeZoneInfo.Utc, background: false, jitter: false);
        _cleanup.Add(source);
        await source.InitialiseAsync(context, CancellationToken.None);

        var rows = source.Feeds.ToDictionary(f => f.Line.Address.AbsolutePath, f => f.Row);
        Assert.AreEqual(0, rows["/rss-plain.xml"].Failures, "the other feed is read, and the source starts");
        var odd = rows["/odd.xml"];
        Assert.AreEqual(1, odd.Failures);
        Assert.IsNotNull(odd.Checked);
        Assert.AreEqual(time.GetUtcNow() + TimeSpan.FromHours(2), odd.NextDue, "doubled after a failure");
        StringAssert.Contains(odd.Problem, "something no one expected");
        Assert.AreEqual(ComponentHealth.Degraded, context.LastHealth);

        time.Advance(TimeSpan.FromSeconds(5));
        await source.RefreshDueAsync(CancellationToken.None);
        Assert.AreEqual(1, handler.Asked, "not asked again before its backoff");

        time.Advance(TimeSpan.FromHours(2));
        await source.RefreshDueAsync(CancellationToken.None);
        Assert.AreEqual(2, odd.Failures);
        Assert.AreEqual(TimeSpan.FromHours(4), odd.Interval, "doubled again");

        handler.Throw = null;
        time.Advance(TimeSpan.FromHours(4));
        await source.RefreshDueAsync(CancellationToken.None);
        Assert.AreEqual(0, odd.Failures);
    }

    [TestMethod]
    public async Task ATitleWithCharactersXmlForbidsLeavesThemOutAndTheMountStillLists()
    {
        var fake = Fake();
        fake.Put("/bell.json", Encoding.UTF8.GetBytes("""{"version":"https://jsonfeed.org/version/1.1","title":"News\u0007 \ud800Desk","items":[{"id":"1","title":"Item\u0001","content_text":"x"}]}"""), "application/feed+json");
        fake.Put("/ref.xml", Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><rss version=\"2.0\"><channel><title>Wire&#x1;s</title><item><title>One</title><guid>1</guid></item></channel></rss>"), "application/xml");
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/bell.json\n{fake.Base}/ref.xml" });

        Assert.IsTrue(source.Feeds.All(f => f.Row.Failures == 0), string.Join("; ", source.Feeds.Select(f => f.Row.Problem)));
        CollectionAssert.AreEquivalent(new[] { "News Desk", "Wires", "feeds.opml" }, Names(await ListAsync(source, "")));
        var opml = Opml.Read(await TextAsync(source, "feeds.opml"));
        Assert.AreEqual(2, opml.Count);
        Assert.IsNotNull(await source.StatAsync("feeds.opml", CancellationToken.None));
    }

    [TestMethod]
    public async Task TestReadsTheFeedAPageLinksToWhereItLinksToOnlyOne()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        fake.Serve("page-one-feed.html", "/blog/", "text/html");
        fake.Serve("page-two-feeds.html", "/two/", "text/html");

        var one = await RssPlugin.TestAsync(new RssSettings { Feeds = $"{fake.Base}/blog/" }, new Progress<string>(), handler: null, CancellationToken.None);
        Assert.IsTrue(one.Success, one.Message);
        StringAssert.Contains(one.Message, $"{fake.Base}/rss-plain.xml");
        StringAssert.Contains(one.Message, "Plain Example, RSS 2.0, 3 items.");

        var two = await RssPlugin.TestAsync(new RssSettings { Feeds = $"{fake.Base}/two/" }, new Progress<string>(), handler: null, CancellationToken.None);
        Assert.IsFalse(two.Success, "two feeds: which one is the person's to say");
    }

    // --- history -----------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task ItemsThatLeaveTheFeedAreKeptAndAnEditedItemKeepsItsName()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        var time = new FakeTime();
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml" }, time: time);

        fake.Change("/rss-plain.xml", FakeFeeds.Fixture("rss-plain-v2.xml", fake.Base));
        time.Advance(TimeSpan.FromHours(3));
        await source.RefreshDueAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Plain Example" }, Names(await ListAsync(source, ""))[..1], "a feed renamed keeps its folder's name");
        CollectionAssert.AreEqual(new[] { "feed.md", "2026-12-11 Third post.md", "2026-12-10 Second post.md", "2026-12-07 First post.md", "2026-11-20 Old post.md" },
            Names(await ListAsync(source, "Plain Example")));
        var retitled = await TextAsync(source, "Plain Example/2026-12-10 Second post.md");
        StringAssert.Contains(retitled, "# Second post, retitled\n", "the new title in the file; the old name on it");
        StringAssert.Contains(retitled, "Edited text.");
        StringAssert.Contains(await TextAsync(source, "Plain Example/2026-11-20 Old post.md"), "**Not in the feed since:** Mon 12 Oct 2026  \n");
        StringAssert.Contains(await TextAsync(source, "Plain Example/feed.md"), "**Items:** 3 in the feed now, 1 kept from before  \n");
        StringAssert.Contains(await TextAsync(source, "Plain Example/feed.md"), "1 new item");
    }

    [TestMethod]
    public async Task WithHistoryOffOnlyWhatTheFeedHoldsNowIsShown()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml", KeepHistory = false });
        fake.Change("/rss-plain.xml", FakeFeeds.Fixture("rss-plain-v2.xml", fake.Base));
        await source.RefreshDueAsync(CancellationToken.None, all: true);
        CollectionAssert.AreEqual(new[] { "feed.md", "2026-12-11 Third post.md", "2026-12-10 Second post.md", "2026-12-07 First post.md" }, Names(await ListAsync(source, "Plain Example")));
        Assert.AreEqual(3, source.Feeds.Single().Items.Count, "and not stored");
    }

    [TestMethod]
    public async Task KeptItemsArePrunedByTheirAgeAndByTheLimit()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        var time = new FakeTime();
        time.Advance(TimeSpan.FromDays(60)); // 11-Dec-2026: "Old post" (20-Nov) is 21 days old
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml", ForgetDays = 10 }, time: time);
        fake.Change("/rss-plain.xml", FakeFeeds.Fixture("rss-plain-v2.xml", fake.Base));
        await source.RefreshDueAsync(CancellationToken.None, all: true);
        CollectionAssert.DoesNotContain(Names(await ListAsync(source, "Plain Example")), "2026-11-20 Old post.md", "past the days to keep it");

        var fake2 = Fake();
        fake2.Serve("rss-plain.xml");
        var limited = await Start(new RssSettings { Feeds = $"{fake2.Base}/rss-plain.xml", MaxItemsPerFeed = 3 });
        fake2.Change("/rss-plain.xml", FakeFeeds.Fixture("rss-plain-v2.xml", fake2.Base));
        await limited.RefreshDueAsync(CancellationToken.None, all: true);
        Assert.AreEqual(3, limited.Feeds.Single().Items.Count, "the oldest gone from the feed goes past the limit");
        Assert.IsTrue(limited.Feeds.Single().Items.All(i => i.InFeed));
    }

    [TestMethod]
    public async Task AForgetSettingPastWhatATimeSpanHoldsStillReadsAFeedWithKeptItems()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        var time = new FakeTime();
        // a settings file edited by hand: Validate is not asked
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml", ForgetDays = 99_999_999 }, time: time);
        fake.Change("/rss-plain.xml", FakeFeeds.Fixture("rss-plain-v2.xml", fake.Base));
        time.Advance(TimeSpan.FromHours(3));
        await source.RefreshDueAsync(CancellationToken.None);

        var feed = source.Feeds.Single();
        Assert.AreEqual(0, feed.Row.Failures, feed.Row.Problem);
        CollectionAssert.Contains(Names(await ListAsync(source, "Plain Example")), "2026-12-11 Third post.md", "the new item is read");
        Assert.IsTrue(feed.Items.Any(i => !i.InFeed), "and the one that left is kept");

        time.Advance(TimeSpan.FromHours(3));
        await source.RefreshDueAsync(CancellationToken.None);
        Assert.AreEqual(0, feed.Row.Failures, "a read with an item already kept");
    }

    [TestMethod]
    public async Task PuttingAMovedFeedsNewAddressInTheSettingsKeepsItsKeptItems()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml", "/old.xml");
        fake.Serve("page-one-feed.html", "/blog/", "text/html");
        fake.Serve("rss-plain.xml");
        var context = Context();
        var time = new FakeTime();
        var first = await StartAsync(new RssSettings { Feeds = $"{fake.Base}/old.xml Moved\n{fake.Base}/blog/ Paged" }, context, time);

        // an item leaves each feed and is kept; then the first moves for good
        fake.Change("/old.xml", FakeFeeds.Fixture("rss-plain-v2.xml", fake.Base));
        fake.Change("/rss-plain.xml", FakeFeeds.Fixture("rss-plain-v2.xml", fake.Base));
        fake.Serve("rss-plain-v2.xml", "/new.xml");
        fake.Redirect("/old.xml", "/new.xml", 301);
        time.Advance(TimeSpan.FromHours(3));
        await first.RefreshDueAsync(CancellationToken.None);
        var before = first.Feeds.ToDictionary(f => f.Line.Name!, f => f.Row);
        Assert.AreEqual($"{fake.Base}/new.xml", before["Moved"].MovedTo);
        Assert.AreEqual($"{fake.Base}/rss-plain.xml", before["Paged"].FoundAt);
        var kept = await ListAsync(first, "Moved");
        CollectionAssert.Contains(Names(kept), "2026-11-20 Old post.md");
        await first.DisposeAsync();

        // as feed.md says: the new addresses in the settings
        var second = await Start(new RssSettings { Feeds = $"{fake.Base}/new.xml Moved\n{fake.Base}/rss-plain.xml Paged" }, context, time);
        foreach (var name in new[] { "Moved", "Paged" })
        {
            var feed = second.Feeds.Single(f => f.Line.Name == name);
            Assert.AreEqual(4, feed.Items.Count, $"{name}: its kept item with the rest");
            Assert.IsTrue(feed.Items.All(i => i.Feed == feed.Row.Address), name);
            Assert.IsNull(feed.Row.Current, $"{name}: read from the address given");
            Assert.IsNull(feed.Row.MovedTo, name);
            Assert.IsNull(feed.Row.FoundAt, name);
            Assert.IsNotNull(feed.Row.Checked, $"{name}: not new, so not read again at the start");
            CollectionAssert.Contains(Names(await ListAsync(second, name)), "2026-11-20 Old post.md", name);
        }

        await second.DisposeAsync();
        _cleanup.Remove(second);
        using (var store = new FeedStore(Path.Combine(context.StateDirectory, "feeds.db")))
        {
            CollectionAssert.AreEquivalent(new[] { $"{fake.Base}/new.xml", $"{fake.Base}/rss-plain.xml" }, store.Feeds().Select(r => r.Address).ToArray(),
                "the old addresses are not kept as removed feeds");
            Assert.AreEqual(8, store.Items().Count);
        }
    }

    [TestMethod]
    public async Task AFeedsAddressChangedFromHttpToHttpsKeepsItsItemsButAnAddressStillListedKeepsItsOwn()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        fake.Serve("rss-plain.xml", "/other.xml");
        var context = Context();
        var time = new FakeTime();
        var first = await StartAsync(new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml" }, context, time);
        fake.Change("/rss-plain.xml", FakeFeeds.Fixture("rss-plain-v2.xml", fake.Base));
        await first.RefreshDueAsync(CancellationToken.None, all: true);
        Assert.AreEqual(4, first.Feeds.Single().Items.Count);
        await first.DisposeAsync();

        // the fake serves http only: the https address is never read in this test, only matched
        var https = $"https{fake.Base["http".Length..]}/rss-plain.xml";
        var second = await StartAsync(new RssSettings { Feeds = https }, context, time);
        Assert.AreEqual(4, second.Feeds.Single().Items.Count, "http to https: the same feed");
        await second.DisposeAsync();

        // both the old and the new address listed: the old keeps its feed, and the new one starts empty
        var third = await Start(new RssSettings { Feeds = $"{https}\n{fake.Base}/rss-plain.xml" }, context, time);
        var rows = third.Feeds.ToDictionary(f => f.Row.Address);
        Assert.AreEqual(4, rows[https].Items.Count, "known by that address now");
        Assert.AreEqual(3, rows[$"{fake.Base}/rss-plain.xml"].Items.Count, "a new feed, read afresh at the start: the kept item stays with the other");
    }

    [TestMethod]
    public async Task ARestartServesEverythingFromTheStoreWithTheServerGone()
    {
        var fake = new FakeFeeds();
        fake.Serve("rss-plain.xml");
        var context = Context();
        var settings = new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml" };
        var first = await StartAsync(settings, context);
        var before = await ListAsync(first, "Plain Example");
        var text = await TextAsync(first, "Plain Example/2026-12-10 Second post.md");
        await first.DisposeAsync();
        await fake.DisposeAsync();

        var second = await Start(settings, context);
        var after = await ListAsync(second, "Plain Example");
        CollectionAssert.AreEqual(before.Select(e => (e.Name, e.Length)).ToArray(), after.Select(e => (e.Name, e.Length)).ToArray());
        Assert.AreEqual(text, await TextAsync(second, "Plain Example/2026-12-10 Second post.md"));
    }

    [TestMethod]
    public async Task AFeedTakenOutOfTheSettingsIsForgottenThirtyDaysLater()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        fake.Serve("atom-plain.xml");
        var context = Context();
        var time = new FakeTime();
        var both = new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml\n{fake.Base}/atom-plain.xml" };
        var one = new RssSettings { Feeds = $"{fake.Base}/rss-plain.xml" };
        await (await StartAsync(both, context, time)).DisposeAsync();
        await (await StartAsync(one, context, time)).DisposeAsync();
        time.Advance(TimeSpan.FromDays(10));
        await (await StartAsync(both, context, time)).DisposeAsync();
        Assert.AreEqual(3, ItemsOf(context, $"{fake.Base}/atom-plain.xml"), "put back within 30 days: its items are there");

        await (await StartAsync(one, context, time)).DisposeAsync();
        time.Advance(TimeSpan.FromDays(31));
        await (await StartAsync(one, context, time)).DisposeAsync();
        Assert.AreEqual(0, ItemsOf(context, $"{fake.Base}/atom-plain.xml"));
    }

    private static int ItemsOf(TestSourceContext context, string address)
    {
        using var store = new FeedStore(Path.Combine(context.StateDirectory, "feeds.db"));
        return store.Items().Count(i => i.Feed == address);
    }

    // --- addresses that move or fail ---------------------------------------------------------------------------------

    [TestMethod]
    public async Task APermanentRedirectIsRememberedAndATemporaryOneIsNot()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        fake.Redirect("/old.xml", "/rss-plain.xml", 301);
        fake.Redirect("/for-now.xml", "/rss-plain.xml", 302);
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/old.xml Moved\n{fake.Base}/for-now.xml Temporary" });
        var rows = source.Feeds.ToDictionary(f => f.Line.Name!, f => f.Row);
        Assert.AreEqual($"{fake.Base}/rss-plain.xml", rows["Moved"].Current);
        Assert.IsNull(rows["Temporary"].Current);
        StringAssert.Contains(await TextAsync(source, "Moved/feed.md"), $"**Moved:** permanently to {fake.Base}/rss-plain.xml; update the address in the source's settings");

        await source.RefreshDueAsync(CancellationToken.None, all: true);
        Assert.AreEqual(1, fake.Count("/old.xml"), "read at its new address");
        Assert.AreEqual(2, fake.Count("/for-now.xml"));
    }

    [TestMethod]
    public async Task ALoopOfRedirectsGoneFeedsPagesAndBotChecksAreSaidInFeedMd()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        fake.Redirect("/a.xml", "/b.xml");
        fake.Redirect("/b.xml", "/a.xml");
        fake.Status("/gone.xml", 410);
        fake.Serve("page-one-feed.html", "/blog/", "text/html");
        fake.Serve("page-bot-check.html", "/wiki", "text/html");
        fake.Serve("rdf.xml");
        var source = await Start(new RssSettings
        {
            Feeds = $"{fake.Base}/a.xml Loop\n{fake.Base}/gone.xml Gone\n{fake.Base}/blog/ Page\n{fake.Base}/wiki Bot\n{fake.Base}/rdf.xml RDF",
        });
        StringAssert.Contains(await TextAsync(source, "Loop/feed.md"), "go round in a loop");
        StringAssert.Contains(await TextAsync(source, "Gone/feed.md"), "the feed is gone (HTTP 410)");
        StringAssert.Contains(await TextAsync(source, "Bot/feed.md"), "the site answered with a bot check instead of the feed");
        StringAssert.Contains(await TextAsync(source, "RDF/feed.md"), "RSS 1.0");
        var page = await TextAsync(source, "Page/feed.md");
        StringAssert.Contains(page, $"**Found at:** {fake.Base}/rss-plain.xml (the address given is a web page");
        Assert.AreEqual(4, (await ListAsync(source, "Page")).Count, "the page's feed, read");

        await source.RefreshDueAsync(CancellationToken.None, all: true);
        Assert.AreEqual(1, fake.Count("/gone.xml"), "a feed gone is not asked again");
        Assert.AreEqual(1, fake.Count("/blog/"), "the page's feed is read where it was found");
        var health = ((TestSourceContext)ContextOf(source)).HealthReports[^1];
        Assert.AreEqual(ComponentHealth.Degraded, health.Health);
        StringAssert.StartsWith(health.Detail, "4 of 5 feeds can't be read: Loop, Gone, Bot, …");
    }

    [TestMethod]
    public async Task APodcastMovedByNewFeedUrlIsReadAtItsNewAddress()
    {
        var fake = Fake();
        fake.Serve("rss-plain.xml");
        fake.Serve("rss-new-feed-url.xml");
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-new-feed-url.xml" });
        Assert.AreEqual($"{fake.Base}/rss-plain.xml", source.Feeds.Single().Row.Current);
        Assert.AreEqual(4, (await ListAsync(source, "Plain Example")).Count);
    }

    // --- episodes ----------------------------------------------------------------------------------------------------

    private static readonly byte[] Ep3 = FakeFeeds.Bytes(50_000, 3);

    internal static void ServePodcast(FakeFeeds fake)
    {
        fake.Serve("rss-podcast.xml");
        fake.Put("/media/ep3.mp3", Ep3, "audio/mpeg");
        fake.Put("/media/ep2.mp3", FakeFeeds.Bytes(30_000, 2), "audio/mpeg");
        fake.Put("/media/ep2.m4a", FakeFeeds.Bytes(10, 9), "audio/x-m4a");
        fake.Put("/media/show-notes.pdf", FakeFeeds.Bytes(2_000, 5), "application/pdf");
        fake.Put("/media/ep1.mp3", FakeFeeds.Bytes(20_000, 1), "audio/mpeg");
        fake.Put("/cover.jpg", FakeFeeds.Bytes(500, 7), "image/jpeg");
    }

    internal const string Show = "The Example Show";
    internal const string Three = "2026-12-09 Episode three_ plausible but wrong.mp3";

    [TestMethod]
    public async Task EpisodesAreFilesSizedByTheProbeWithTheCoverAsFolderJpg()
    {
        var fake = Fake();
        ServePodcast(fake);
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-podcast.xml" });

        var before = (await ListAsync(source, Show)).ToDictionary(e => e.Name, e => e.Length);
        Assert.AreEqual(40_000, before[Three], "the feed's length until the probe answers");
        Assert.IsFalse(before.Keys.Any(n => n.StartsWith("2026-11-25", StringComparison.Ordinal) && n.EndsWith(".mp3", StringComparison.Ordinal)), "no length yet: not listed");
        Assert.IsFalse(before.ContainsKey("folder.jpg"));

        await source.ProbePendingAsync(CancellationToken.None);
        var after = (await ListAsync(source, Show)).ToDictionary(e => e.Name, e => e.Length);
        CollectionAssert.AreEqual(new[]
        {
            "feed.md", "folder.jpg",
            "2026-12-09 Episode three_ plausible but wrong.md", Three,
            "2026-12-02 Episode two_ two formats and notes.md", "2026-12-02 Episode two_ two formats and notes.mp3", "2026-12-02 Episode two_ two formats and notes - show-notes.pdf",
            "2026-11-25 Episode one.md", "2026-11-25 Episode one.mp3",
            "2026-11-18 Episode zero_ gone.md",
        }, after.Keys.ToArray(), "the other format (m4a) is no file; the episode the publisher no longer has is left out");
        Assert.AreEqual(50_000, after[Three], "the probe's length, not the feed's");
        Assert.AreEqual(30_000, after["2026-12-02 Episode two_ two formats and notes.mp3"]);
        Assert.AreEqual(500, after["folder.jpg"]);
        Assert.IsTrue(fake.Requests.Where(r => r.Path.StartsWith("/media/", StringComparison.Ordinal)).All(r => r.Range == "bytes=0-0"), "a probe asks for one byte");
        Assert.IsFalse(fake.Requests.Any(r => r.Path == "/media/ep2.m4a"), "another format is not probed");

        CollectionAssert.AreEqual(Ep3, await ReadAsync(source, $"{Show}/{Three}"));
        CollectionAssert.AreEqual(FakeFeeds.Bytes(500, 7), await ReadAsync(source, $"{Show}/folder.jpg"));
        var two = await TextAsync(source, $"{Show}/2026-12-02 Episode two_ two formats and notes.md");
        StringAssert.Contains(two, "**Episode:** [2026-12-02 Episode two_ two formats and notes.mp3](2026-12-02%20Episode%20two_%20two%20formats%20and%20notes.mp3) (audio/mpeg, 30 KB, 1:02:03)");
        StringAssert.Contains(two, $"**Also as:** {fake.Base}/media/ep2.m4a (audio/x-m4a)");
        StringAssert.Contains(await TextAsync(source, $"{Show}/feed.md"), "**Format:** RSS 2.0 (podcast)");

        var probes = fake.Requests.Count;
        await source.ProbePendingAsync(CancellationToken.None);
        Assert.AreEqual(probes, fake.Requests.Count, "each length is asked once");
    }

    [TestMethod]
    public void AFailedProbeIsAskedAgainAfterAnHourDoubledForEachFailureAWeekAtTheMost()
    {
        Assert.AreEqual(TimeSpan.FromHours(1), RssSource.ProbeAgain(1));
        Assert.AreEqual(TimeSpan.FromHours(2), RssSource.ProbeAgain(2));
        Assert.AreEqual(TimeSpan.FromHours(64), RssSource.ProbeAgain(7));
        Assert.AreEqual(TimeSpan.FromDays(7), RssSource.ProbeAgain(9));
        Assert.AreEqual(TimeSpan.FromDays(7), RssSource.ProbeAgain(int.MaxValue));
    }

    [TestMethod]
    public async Task AnEpisodeNotOnTheServerYetAppearsWhenItIsAndFailuresBackOff()
    {
        var fake = Fake();
        var feed = Podcast("Late Show", ("Early bird", "Wed, 09 Dec 2026", $"{fake.Base}/media/late.mp3", 1000));
        fake.Put("/late.xml", feed, "application/xml");
        var time = new FakeTime();
        var context = Context();
        var source = await StartAsync(new RssSettings { Feeds = $"{fake.Base}/late.xml" }, context, time);
        const string Episode = "2026-12-09 Early bird.mp3";

        // not there yet (404): hidden, and asked again an hour on, then two hours on
        Assert.AreEqual(1, await source.ProbePendingAsync(CancellationToken.None));
        Assert.IsTrue(source.Lengths[$"{fake.Base}/media/late.mp3"].Dead);
        CollectionAssert.DoesNotContain(Names(await ListAsync(source, "Late Show")), Episode);
        time.Advance(TimeSpan.FromMinutes(59));
        Assert.AreEqual(0, await source.ProbePendingAsync(CancellationToken.None), "not before its hour");
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, await source.ProbePendingAsync(CancellationToken.None));
        Assert.AreEqual(2, source.Lengths[$"{fake.Base}/media/late.mp3"].Failures);
        time.Advance(TimeSpan.FromHours(1));
        Assert.AreEqual(0, await source.ProbePendingAsync(CancellationToken.None), "doubled: two hours now");

        // a restart asks a file found not there again straight away
        await source.DisposeAsync();
        source = await Start(new RssSettings { Feeds = $"{fake.Base}/late.xml" }, context, time);
        Assert.AreEqual(1, await source.ProbePendingAsync(CancellationToken.None), "asked again after a restart");
        Assert.AreEqual(3, source.Lengths[$"{fake.Base}/media/late.mp3"].Failures);

        // it reaches the server: the next probe after the backoff finds it, and the file appears
        fake.Put("/media/late.mp3", FakeFeeds.Bytes(1234), "audio/mpeg");
        time.Advance(RssSource.ProbeAgain(3));
        Assert.AreEqual(1, await source.ProbePendingAsync(CancellationToken.None));
        var entry = (await ListAsync(source, "Late Show")).Single(e => e.Name == Episode);
        Assert.AreEqual(1234, entry.Length);
        Assert.AreEqual(0, source.Lengths[$"{fake.Base}/media/late.mp3"].Failures);
    }

    [TestMethod]
    public async Task AFailedProbeIsAskedAgainAtOnceWhenTheFeedChangesTheEnclosure()
    {
        var fake = Fake();
        var url = $"{fake.Base}/media/late.mp3";
        fake.Put("/late.xml", Podcast("Late Show", ("Early bird", "Wed, 09 Dec 2026", url, 1000)), "application/xml");
        var time = new FakeTime();
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/late.xml" }, time: time);
        await source.ProbePendingAsync(CancellationToken.None);
        Assert.IsTrue(source.Lengths[url].Dead);

        fake.Put("/media/late.mp3", FakeFeeds.Bytes(1234), "audio/mpeg");
        fake.Change("/late.xml", Podcast("Late Show", ("Early bird", "Wed, 09 Dec 2026", url, 1234)));
        time.Advance(TimeSpan.FromMinutes(1));
        await source.RefreshDueAsync(CancellationToken.None, all: true);
        Assert.AreEqual(1, await source.ProbePendingAsync(CancellationToken.None), "the feed's new length: asked again before the hour");
        Assert.AreEqual(1234, source.Lengths[url].Length);
    }

    [TestMethod]
    public async Task FeedsAreReadOnScheduleWhileSizeProbesWaitOnAHostThatNeverAnswers()
    {
        var fake = Fake();
        var episodes = Enumerable.Range(1, 12).Select(i => ($"Episode {i}", "Wed, 09 Dec 2026", $"{fake.Base}/media/{i}.mp3", (long?)1000)).ToArray();
        fake.Put("/hung.xml", Podcast("Hung Show", episodes), "application/xml");
        for (var i = 1; i <= 12; i++)
        {
            fake.Put($"/media/{i}.mp3", FakeFeeds.Bytes(1000), "audio/mpeg").Hangs = true;
        }

        fake.Serve("rss-plain.xml");
        var time = new FakeTime();
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/hung.xml\n{fake.Base}/rss-plain.xml", CheckMinutes = 60 }, time: time);

        // a probe pass, as the probe loop runs it, on the same host as both feeds: it hangs
        using var stop = new CancellationTokenSource();
        var probing = source.ProbePendingAsync(stop.Token);
        var stopwatch = Stopwatch.StartNew();
        while (!fake.Requests.Any(r => r.Path.StartsWith("/media/", StringComparison.Ordinal)) && stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
        }

        Assert.IsTrue(fake.Requests.Any(r => r.Path.StartsWith("/media/", StringComparison.Ordinal)), "the probes have started, and hang");

        // both feeds due: read, though the probes hold that host's every probe slot
        var reads = (Plain: fake.Count("/rss-plain.xml"), Hung: fake.Count("/hung.xml"));
        time.Advance(TimeSpan.FromHours(3));
        var refresh = source.RefreshDueAsync(CancellationToken.None);
        Assert.AreSame(refresh, await Task.WhenAny(refresh, Task.Delay(TimeSpan.FromSeconds(10))), "the reads do not wait on the probes");
        Assert.AreEqual(2, await refresh);
        Assert.AreEqual(reads.Plain + 1, fake.Count("/rss-plain.xml"));
        Assert.AreEqual(reads.Hung + 1, fake.Count("/hung.xml"));
        Assert.IsFalse(probing.IsCompleted, "the probes are still waiting");

        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => probing);
    }

    [TestMethod]
    public void AStoreOfTheFirstSchemaGainsTheProbesFailureCount()
    {
        var path = Path.Combine(Context().StateDirectory, "feeds.db");
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO meta VALUES ('schema', '1');
                CREATE TABLE lengths (url TEXT PRIMARY KEY, length INTEGER, dead INTEGER NOT NULL DEFAULT 0, probed INTEGER, failed INTEGER);
                INSERT INTO lengths VALUES ('https://a.test/ok.mp3', 10, 0, 1, NULL), ('https://a.test/dead.mp3', NULL, 1, 1, NULL), ('https://a.test/failed.mp3', NULL, 0, NULL, 1);
                """;
            command.ExecuteNonQuery();
        }

        using var store = new FeedStore(path);
        var lengths = store.Lengths().ToDictionary(l => l.Url[(l.Url.LastIndexOf('/') + 1)..], l => l.Failures);
        Assert.AreEqual(0, lengths["ok.mp3"]);
        Assert.AreEqual(1, lengths["dead.mp3"]);
        Assert.AreEqual(1, lengths["failed.mp3"]);
        store.SaveLength(new LengthRow("https://a.test/failed.mp3", null, false, null, DateTimeOffset.UnixEpoch, 2));
        Assert.AreEqual(2, store.Lengths().Single(l => l.Url.EndsWith("failed.mp3", StringComparison.Ordinal)).Failures);
    }

    [TestMethod]
    public async Task ACoverReplacedAtItsAddressIsCorrectedWhenReadAndAskedAgainAfterAWeek()
    {
        var fake = Fake();
        ServePodcast(fake);
        var time = new FakeTime();
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-podcast.xml" }, time: time);
        await source.ProbePendingAsync(CancellationToken.None);
        var cover = $"{fake.Base}/cover.jpg";
        Assert.AreEqual(500, source.Lengths[cover].Length);

        // replaced before its first read: that read is at the length listed, and the length is corrected for the next
        var bigger = FakeFeeds.Bytes(800, 3);
        fake.Change("/cover.jpg", bigger);
        CollectionAssert.AreEqual(bigger[..500], await ReadAsync(source, $"{Show}/folder.jpg"), "the length the reader was told");
        Assert.AreEqual(800, source.Lengths[cover].Length);
        Assert.AreEqual(800, (await ListAsync(source, Show)).Single(e => e.Name == "folder.jpg").Length);
        CollectionAssert.AreEqual(bigger, await ReadAsync(source, $"{Show}/folder.jpg"), "the next open: the new cover whole");

        // replaced again once it is in the cache: a week on, the probe asks its length again
        fake.Change("/cover.jpg", FakeFeeds.Bytes(900, 4));
        var asked = fake.Count("/cover.jpg");
        await source.ProbePendingAsync(CancellationToken.None);
        Assert.AreEqual(asked, fake.Count("/cover.jpg"), "not before a week");
        time.Advance(RssSource.CoverAgainAfter);
        await source.ProbePendingAsync(CancellationToken.None);
        Assert.AreEqual(asked + 1, fake.Count("/cover.jpg"));
        Assert.AreEqual(900, source.Lengths[cover].Length);
        CollectionAssert.AreEqual(FakeFeeds.Bytes(900, 4), await ReadAsync(source, $"{Show}/folder.jpg"));

        // a cover asked again that fails keeps the length it had
        fake.Status("/cover.jpg", 503);
        asked = fake.Count("/cover.jpg");
        time.Advance(RssSource.CoverAgainAfter);
        await source.ProbePendingAsync(CancellationToken.None);
        Assert.AreEqual(asked + 1, fake.Count("/cover.jpg"));
        Assert.AreEqual(900, source.Lengths[cover].Length);
        CollectionAssert.Contains(Names(await ListAsync(source, Show)), "folder.jpg");
    }

    [TestMethod]
    public async Task AStartLetsGoOfTheLengthsOfAddressesNoItemRefersToAnyMore()
    {
        var fake = Fake();
        fake.Put("/rotating.xml", Podcast("Rotating Show", ("Episode", "Wed, 09 Dec 2026", $"{fake.Base}/media/a.mp3?token=1", 1000)), "application/xml");
        fake.Put("/media/a.mp3", FakeFeeds.Bytes(1000), "audio/mpeg");
        var context = Context();
        var time = new FakeTime();
        var settings = new RssSettings { Feeds = $"{fake.Base}/rotating.xml", KeepHistory = false };
        var first = await StartAsync(settings, context, time);
        await first.ProbePendingAsync(CancellationToken.None);

        // the signed address rotates
        fake.Change("/rotating.xml", Podcast("Rotating Show", ("Episode", "Wed, 09 Dec 2026", $"{fake.Base}/media/a.mp3?token=2", 1000)));
        await first.RefreshDueAsync(CancellationToken.None, all: true);
        await first.ProbePendingAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "token=1", "token=2" }, first.Lengths.Keys.Select(k => k[(k.IndexOf('?') + 1)..]).ToArray());
        await first.DisposeAsync();

        var second = await Start(settings, context, time);
        Assert.AreEqual($"{fake.Base}/media/a.mp3?token=2", second.Lengths.Keys.Single(), "only the address an item still has");
        await second.DisposeAsync();
        _cleanup.Remove(second);
        using var store = new FeedStore(Path.Combine(context.StateDirectory, "feeds.db"));
        Assert.AreEqual($"{fake.Base}/media/a.mp3?token=2", store.Lengths().Single().Url, "and the store's row gone too");
    }

    [TestMethod]
    public async Task ASeekReadsOnlyFromWhereThePlayerAsks()
    {
        var fake = Fake();
        ServePodcast(fake);
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/rss-podcast.xml" });
        await source.ProbePendingAsync(CancellationToken.None);

        await using var file = await source.OpenAsync($"{Show}/{Three}", VfsOpenMode.Read, CancellationToken.None);
        Assert.AreEqual(Ep3.Length, file.Length);
        var buffer = new byte[1000];
        Assert.AreEqual(1000, await file.ReadFullyAsync(30_000, buffer, CancellationToken.None));
        CollectionAssert.AreEqual(Ep3[30_000..31_000], buffer);
        Assert.AreEqual(1000, await file.ReadFullyAsync(5_000, buffer, CancellationToken.None));
        CollectionAssert.AreEqual(Ep3[5_000..6_000], buffer);
        Assert.AreEqual(0, await file.ReadAsync(Ep3.Length, buffer, CancellationToken.None));
        var reads = fake.Requests.Where(r => r.Path == "/media/ep3.mp3" && r.Range != "bytes=0-0").Select(r => r.Range).ToList();
        CollectionAssert.Contains(reads, "bytes=30000-");
        CollectionAssert.Contains(reads, "bytes=5000-");
        Assert.IsFalse(reads.Contains("bytes=0-"), "nothing before the seek was asked for");
    }

    [TestMethod]
    public async Task AnAdInsertedEpisodeStaysOnOneVariantUntilItsAddressLapses()
    {
        var fake = Fake();
        var time = new FakeTime();
        time.Advance(TimeSpan.FromDays(60));
        fake.Now = time.GetUtcNow;
        fake.VariantLasts = TimeSpan.FromHours(6);
        var first = FakeFeeds.Bytes(60_000, 11);
        var second = FakeFeeds.Bytes(64_000, 22);
        fake.Variants.AddRange([first, second]);
        fake.Put("/ad/ep.mp3", [], "audio/mpeg").AdInsertion = true;
        fake.Put("/ads.xml", Podcast("Ad Show", ("Ad episode", "Thu, 10 Dec 2026", $"{fake.Base}/ad/ep.mp3", 59_000)), "application/rss+xml");
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/ads.xml" }, time: time);
        await source.ProbePendingAsync(CancellationToken.None);

        const string Episode = "Ad Show/2026-12-10 Ad episode.mp3";
        Assert.AreEqual(60_000, (await source.StatAsync(Episode, CancellationToken.None))!.Length, "the probe's variant's length");
        await using (var file = await source.OpenAsync(Episode, VfsOpenMode.Read, CancellationToken.None))
        {
            foreach (var offset in new[] { 0, 30_000, 59_000, 10_000 })
            {
                var buffer = new byte[1000];
                await file.ReadFullyAsync(offset, buffer, CancellationToken.None);
                CollectionAssert.AreEqual(first[offset..(offset + 1000)], buffer, $"at {offset}: the variant the probe found, every stream");
            }
        }

        Assert.AreEqual(1, fake.Count("/ad/ep.mp3"), "the probe's redirect only: the opens read the address it ended at");

        time.Advance(TimeSpan.FromHours(7));
        var again = await ReadAsync(source, Episode, 0, 1000);
        CollectionAssert.AreEqual(second[..1000], again, "the address lapsed: the next variant");
        Assert.AreEqual(2, fake.Count("/ad/ep.mp3"));
        Assert.AreEqual(64_000, (await source.StatAsync(Episode, CancellationToken.None))!.Length, "and the listing has its length now");
    }

    [TestMethod]
    public async Task AServerThatIgnoresRangesHasItsFilesCopiedToTheCacheOnce()
    {
        var fake = Fake();
        var bytes = FakeFeeds.Bytes(40_000, 4);
        fake.Put("/whole/ep.mp3", bytes, "audio/mpeg").Ranges = false;
        fake.Put("/whole.xml", Podcast("Whole Show", ("Whole", "Thu, 10 Dec 2026", $"{fake.Base}/whole/ep.mp3", null)), "application/rss+xml");
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/whole.xml" });
        await source.ProbePendingAsync(CancellationToken.None);

        const string Episode = "Whole Show/2026-12-10 Whole.mp3";
        CollectionAssert.AreEqual(bytes[20_000..21_000], await ReadAsync(source, Episode, 20_000, 1000));
        CollectionAssert.AreEqual(bytes[5_000..6_000], await ReadAsync(source, Episode, 5_000, 1000));
        Assert.AreEqual(2, fake.Count("/whole/ep.mp3"), "the probe, then one download into the cache for both reads");
    }

    [TestMethod]
    public async Task AnEpisodeServedThroughAnHttpMountIsReadByFfprobe()
    {
        var ffprobe = FindOnPath(OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (ffprobe is null)
        {
            Assert.Inconclusive("ffprobe is not on the path");
        }

        var fake = Fake();
        fake.Put("/media/tone.mp3", File.ReadAllBytes(Path.Combine(FakeFeeds.Fixtures, "tone.mp3")), "audio/mpeg");
        fake.Put("/tone.xml", Podcast("Tone Show", ("Tone", "Thu, 10 Dec 2026", $"{fake.Base}/media/tone.mp3", 1)), "application/rss+xml");
        var context = Context();
        var source = await Start(new RssSettings { Feeds = $"{fake.Base}/tone.xml" }, context);
        await source.ProbePendingAsync(CancellationToken.None);

        var port = FreePort();
        var provider = new HttpMountProvider();
        var info = new CollectionInfo("rss");
        var settings = (HttpMountSettings)provider.CreateDefaultSettings(info);
        settings.Port = port;
        var mount = provider.CreateMount(settings, info);
        await mount.StartAsync(new SingleSourceVfs(source, "rss", true), new TestMountContext("rss", "http"), CancellationToken.None);
        _cleanup.Add(mount);

        var url = $"http://127.0.0.1:{port}/rss/{Uri.EscapeDataString("Tone Show")}/{Uri.EscapeDataString("2026-12-10 Tone.mp3")}";
        var start = new ProcessStartInfo(ffprobe, ["-v", "error", "-show_entries", "format=duration:format_tags=title,artist", "-of", "default=noprint_wrappers=1", url])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, errors);
        StringAssert.Contains(output, "TAG:title=Tone for tests");
        var duration = double.Parse(Regex.Match(output, @"duration=([\d.]+)").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.AreEqual(4.0, duration, 0.2);
    }

    private sealed record CollectionInfo(string Name) : ICollectionInfo
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private static string? FindOnPath(string name)
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>The SDK's contract for a read-only source, on an episode the fake serves.</summary>
[TestClass]
public class RssContractTests : SourceContractTests
{
    private static FakeFeeds? _fake;
    private static readonly List<TestSourceContext> Contexts = [];

    [ClassCleanup]
    public static async Task Done()
    {
        if (_fake is not null)
        {
            await _fake.DisposeAsync();
        }

        foreach (var c in Contexts)
        {
            c.Dispose();
        }
    }

    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        if (_fake is null)
        {
            _fake = new FakeFeeds();
            RssSourceTests.ServePodcast(_fake);
        }

        var context = new TestSourceContext("Feeds");
        Contexts.Add(context);
        var source = await RssSourceTests.StartAsync(new RssSettings { Feeds = $"{_fake.Base}/rss-podcast.xml" }, context);
        await source.ProbePendingAsync(CancellationToken.None);
        return new SourceContractSetup(source, RssSourceTests.Show, $"{RssSourceTests.Show}/{RssSourceTests.Three}", FakeFeeds.Bytes(50_000, 3));
    }
}
