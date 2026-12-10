using System.Text;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using AnyFS.Sources.Rss;

namespace AnyFS.Sources.Tests.Rss;

/// <summary>
/// The RSS source against three public feeds (spec 7.14.9): the Arch Wiki's recent changes (Atom, from MediaWiki's API, as
/// its <c>index.php</c> address is behind a bot check), a WordPress site's feed (WordPress.org News unless
/// <c>ANYFS_TEST_RSS_WORDPRESS</c> names another), and BBC In Our Time, a podcast whose host inserts ads, so its episodes'
/// lengths differ from the feed's. Skipped unless <c>ANYFS_TEST_RSS_PUBLIC=1</c>: they read the internet, and what they
/// find changes, so they assert shapes, not contents.
/// </summary>
[TestClass]
public class RssLiveTests
{
    private const string ArchWiki = "https://wiki.archlinux.org/api.php?action=feedrecentchanges&feedformat=atom";
    private const string InOurTime = "https://podcasts.files.bbci.co.uk/b006qykl.rss";

    private static string WordPress => Environment.GetEnvironmentVariable("ANYFS_TEST_RSS_WORDPRESS") is { Length: > 0 } site ? site : "https://wordpress.org/news/feed/";

    private static void Gate()
    {
        if (Environment.GetEnvironmentVariable("ANYFS_TEST_RSS_PUBLIC") != "1")
        {
            Assert.Inconclusive("set ANYFS_TEST_RSS_PUBLIC=1 to read the public feeds");
        }
    }

    private static async Task<(RssSource Source, TestSourceContext Context)> StartAsync(string feeds)
    {
        var context = new TestSourceContext("Feeds");
        var source = new RssSource(new RssSettings { Feeds = feeds }, handler: null, time: null, zone: TimeZoneInfo.Utc, background: false, jitter: false);
        await source.InitialiseAsync(context, CancellationToken.None);
        return (source, context);
    }

    [TestMethod]
    public async Task TheArchWikiAndAWordPressSiteAreReadAsFoldersOfMarkdown()
    {
        Gate();
        var (source, context) = await StartAsync($"{ArchWiki} Arch Wiki\n{WordPress} WordPress");
        await using var _ = source;
        using var __ = context;

        foreach (var row in source.Feeds.Select(f => f.Row))
        {
            Assert.IsNull(row.Problem, $"{row.Address}: {row.Problem}");
        }

        Assert.AreEqual("Atom 1.0", source.Feeds.Single(f => f.Line.Name == "Arch Wiki").Row.Data!.Format);
        Assert.AreEqual("RSS 2.0", source.Feeds.Single(f => f.Line.Name == "WordPress").Row.Data!.Format);
        foreach (var folder in new[] { "Arch Wiki", "WordPress" })
        {
            var entries = await RssSourceTests.ListAsync(source, folder);
            Assert.IsTrue(entries.Count > 1, $"{folder}: items");
            foreach (var entry in entries.Take(6))
            {
                var bytes = await RssSourceTests.ReadAsync(source, $"{folder}/{entry.Name}");
                Assert.AreEqual(entry.Length, bytes.Length, $"{folder}/{entry.Name}");
                Assert.AreEqual(SafeNames.Safe(entry.Name), entry.Name);
                StringAssert.Contains(Encoding.UTF8.GetString(bytes), "\n# ", $"{folder}/{entry.Name}: a title");
            }
        }
    }

    [TestMethod]
    public async Task InOurTimesNewestEpisodeIsAFileOfItsRealLengthThatSeeks()
    {
        Gate();
        var (source, context) = await StartAsync($"{InOurTime} In Our Time");
        await using var _ = source;
        using var __ = context;
        var feed = source.Feeds.Single();
        Assert.IsNull(feed.Row.Problem, feed.Row.Problem);
        Assert.IsTrue(feed.Row.Data!.Podcast);

        await source.ProbePendingAsync(CancellationToken.None, most: 4); // the cover and the newest episodes: all 555 take minutes
        var entries = await RssSourceTests.ListAsync(source, "In Our Time");
        CollectionAssert.Contains(entries.Select(e => e.Name).ToArray(), "folder.jpg");
        var episode = entries.First(e => e.Name.EndsWith(".mp3", StringComparison.Ordinal));
        Assert.IsTrue(episode.Length > 1_000_000, $"{episode.Name}: {episode.Length}");

        await using var file = await source.OpenAsync($"In Our Time/{episode.Name}", VfsOpenMode.Read, CancellationToken.None);
        var head = new byte[3];
        await file.ReadFullyAsync(0, head, CancellationToken.None);
        Assert.IsTrue(head is [(byte)'I', (byte)'D', (byte)'3'] or [0xFF, _, _], "an MP3 starts with ID3 or a frame");
        var middle = new byte[4096];
        Assert.AreEqual(middle.Length, await file.ReadFullyAsync(file.Length / 2, middle, CancellationToken.None), "a seek to the middle reads");
        var tail = new byte[100];
        Assert.AreEqual(100, await file.ReadFullyAsync(file.Length - 100, tail, CancellationToken.None), "the last bytes are where the length says");
    }
}
