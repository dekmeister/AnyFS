using System.Text;
using AnyFS.Sources.Rss;

namespace AnyFS.Sources.Tests.Rss;

/// <summary>The RSS source's reading of feeds (spec 7.14.8): the three formats, and the faults real feeds have, from the hand-written fixtures.</summary>
[TestClass]
public class RssParserTests
{
    private static readonly Uri Address = new("https://feeds.test/feed.xml");

    internal static FeedData Feed(string fixture, string? charset = null, string? type = null)
    {
        var read = FeedParser.Parse(FakeFeeds.Fixture(fixture), type, charset, Address);
        Assert.IsInstanceOfType<FeedRead.Feed>(read, $"{fixture}: {read}");
        return ((FeedRead.Feed)read).Data;
    }

    [TestMethod]
    public void APlainRssFeedIsReadWithItsFullestBodyAndItsFields()
    {
        var feed = Feed("rss-plain.xml");
        Assert.AreEqual("RSS 2.0", feed.Format);
        Assert.IsFalse(feed.Podcast);
        Assert.AreEqual("Plain Example", feed.Title);
        Assert.AreEqual("https://blog.example.com/", feed.Site);
        Assert.AreEqual("en-au", feed.Language);
        Assert.AreEqual(TimeSpan.FromMinutes(120), feed.Asks);
        Assert.AreEqual("ttl", feed.AsksBy);
        Assert.AreEqual(3, feed.Items.Count);

        var second = feed.Items[0];
        Assert.AreEqual("Second post", second.Title);
        Assert.AreEqual("https://blog.example.com/2026/12/second", second.Link);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.FromHours(11)), second.Published);
        Assert.AreEqual(TimeSpan.FromHours(11), second.Published!.Value.Offset, "the offset written is kept");
        Assert.AreEqual("Jane Writer", second.Author);
        CollectionAssert.AreEqual(new[] { "News", "Examples" }, second.Categories);
        StringAssert.Contains(second.Body, "<strong>full</strong>", "content:encoded wins over description");
        Assert.AreEqual("https://blog.example.com/2026/12/second#comments", second.Comments);
        Assert.AreEqual("id:old-post-1", feed.Items[2].Key);
    }

    [TestMethod]
    public void APodcastHasItsEnclosuresDurationsSeasonsAndCover()
    {
        var feed = Feed("rss-podcast.xml");
        Assert.IsTrue(feed.Podcast);
        Assert.AreEqual("https://feeds.test/cover.jpg", feed.Image);
        Assert.AreEqual("Example Media", feed.Author);
        var three = feed.Items[0];
        Assert.AreEqual(2, three.Season);
        Assert.AreEqual(3, three.Episode);
        Assert.AreEqual(new TimeSpan(1, 2, 3), three.Duration);
        Assert.AreEqual(new TimeSpan(1, 2, 3), feed.Items[1].Duration, "62:03");
        Assert.AreEqual(new TimeSpan(1, 2, 3), feed.Items[2].Duration, "3723");
        Assert.AreEqual(40_000, three.Enclosures.Single().Length);

        var two = feed.Items[1];
        Assert.AreEqual(3, two.Enclosures.Count);
        Assert.IsNull(two.Enclosures[0].Length, "a length of 0 is no length");
        Assert.IsNull(feed.Items[2].Enclosures[0].Length, "nor is a missing one");
        var (episode, alsoAs, attachments) = FeedFiles.Sort(two.Enclosures);
        Assert.AreEqual("https://feeds.test/media/ep2.mp3", episode!.Url);
        Assert.AreEqual("https://feeds.test/media/ep2.m4a", alsoAs.Single().Url);
        Assert.AreEqual("https://feeds.test/media/show-notes.pdf", attachments.Single().Url);
    }

    [TestMethod]
    public void ItemsWithoutGuidsAreKnownByTheirLinkElseByAHash()
    {
        var feed = Feed("rss-no-guids.xml");
        Assert.AreEqual("link:https://example.com/a", feed.Items[0].Key);
        StringAssert.StartsWith(feed.Items[1].Key, "hash:");
        Assert.AreEqual(feed.Items[1].Key, Feed("rss-no-guids.xml").Items[1].Key, "the same item hashes the same each read");
        Assert.AreEqual(feed.Items[2].Key, feed.Items[3].Key, "two with one guid are one item (the merge keeps the first)");
    }

    [TestMethod]
    public void DatesAreReadAsFeedsReallyWriteThem()
    {
        var items = Feed("rss-dates.xml").Items.ToDictionary(i => i.Title!, i => i.Published);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.FromHours(11)), items["d1"], "no weekday");
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.FromHours(-5)), items["d2"], "two-digit year, EST, no seconds");
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.FromHours(2)), items["d3"], "GMT+2");
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.Zero), items["d4"], "no zone is UTC");
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.FromHours(11)), items["d5"], "a comment after it");
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.FromHours(10)), items["d6"], "+10, and a weekday that does not match");
        Assert.IsNull(items["d7"], "garbage is no date");
        Assert.AreEqual(2062, items["d8"]!.Value.Year, "a date in the future is kept as written");
        Assert.AreEqual(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.FromHours(11)), items["d9"], "dc:date");
    }

    [TestMethod]
    public void AtomsTextConstructsAndXmlBaseAreRead()
    {
        var feed = Feed("atom-plain.xml");
        Assert.AreEqual("Atom 1.0", feed.Format);
        Assert.AreEqual("Atom Example", feed.Title);
        Assert.AreEqual("https://atom.example.com/", feed.Site);
        Assert.AreEqual("https://atom.example.com/blog/logo.png", feed.Image, "the logo is relative to the feed's xml:base");
        Assert.AreEqual("en", feed.Language);
        Assert.IsTrue(feed.Podcast);

        var html = feed.Items[0];
        Assert.AreEqual("HTML title & more", html.Title);
        Assert.AreEqual("https://atom.example.com/blog/posts/html", html.Link);
        CollectionAssert.AreEqual(new[] { "Label one", "t2" }, html.Categories);
        Assert.AreEqual("https://atom.example.com/blog/audio/talk.ogg", html.Enclosures.Single().Url);
        Assert.AreEqual(2048, html.Enclosures.Single().Length);
        Assert.IsFalse(html.BodyIsText);

        var xhtml = feed.Items[1];
        Assert.AreEqual("XHTML title", xhtml.Title);
        Assert.AreEqual("https://elsewhere.example.org/x/post", xhtml.Link, "an entry's own xml:base");
        StringAssert.Contains(xhtml.Body, "<a href=\"rel\">relative</a>");
        Assert.IsNull(xhtml.Published);
        Assert.IsNotNull(xhtml.Updated);

        var text = feed.Items[2];
        Assert.IsTrue(text.BodyIsText);
        Assert.AreEqual("Text <not a tag> kept as text.", text.Body);
        Assert.AreEqual("Atom Author", text.Author, "the feed's author where the entry has none");
    }

    [TestMethod]
    public void JsonFeedsOneAndOnePointOneAreRead()
    {
        var one = Feed("jsonfeed-1.0.json");
        Assert.AreEqual("JSON Feed 1.0", one.Format);
        Assert.AreEqual("Old Author", one.Items[0].Author);
        CollectionAssert.AreEqual(new[] { "a", "b" }, one.Items[0].Categories);
        Assert.AreEqual("id:2", one.Items[1].Key, "a numeric id");
        Assert.IsTrue(one.Items[1].BodyIsText);
        Assert.IsNull(one.Items[1].Title);

        var podcast = Feed("jsonfeed-1.1.json");
        Assert.AreEqual("JSON Feed 1.1", podcast.Format);
        Assert.IsTrue(podcast.Podcast);
        Assert.AreEqual("First, Second", podcast.Author);
        Assert.AreEqual("https://json.example.com/icon.png", podcast.Image);
        var attachment = podcast.Items[0].Enclosures.Single();
        Assert.AreEqual(123_456, attachment.Length);
        Assert.AreEqual("audio/x-m4a", attachment.Type);
        Assert.AreEqual(TimeSpan.FromMinutes(10), podcast.Items[0].Duration);
    }

    [TestMethod]
    public void XmlAStrictReaderRefusesIsCleanedOnceAndRead()
    {
        var ampersand = Feed("rss-bare-ampersand.xml");
        Assert.AreEqual("Tom & Jerry", ampersand.Title);
        Assert.AreEqual("Fish & Chips", ampersand.Items[0].Title);

        var entities = Feed("rss-html-entities.xml");
        Assert.AreEqual("Café News", entities.Title);
        Assert.AreEqual("Naïve — résumé …", entities.Items[0].Title);

        Assert.AreEqual("Control chars", Feed("rss-control-chars.xml").Title);
        Assert.AreEqual("BOM late", Feed("rss-bom-after-blank-lines.xml").Title);
    }

    [TestMethod]
    public void ADocumentCutOffPartWayIsReadToItsLastWholeItem()
    {
        var read = (FeedRead.Feed)FeedParser.Parse(FakeFeeds.Fixture("rss-cut-off.xml"), null, null, Address);
        CollectionAssert.AreEqual(new[] { "Whole one", "Whole two" }, read.Data.Items.Select(i => i.Title).ToArray());
        StringAssert.Contains(read.Note, "cut off");
    }

    [TestMethod]
    public void FeedsInTheWrongEncodingAreReadRight()
    {
        var latin1 = Feed("rss-utf8-served-as-latin1.xml", charset: "ISO-8859-1");
        Assert.AreEqual("Größe café — naïve", latin1.Title, "UTF-8 served as Latin-1");
        Assert.AreEqual("Ünïcödé ✓", latin1.Items[0].Title);

        var cp1252 = Feed("rss-1252-declared-utf8.xml");
        Assert.AreEqual("Café “quotes”", cp1252.Title, "Windows-1252 declared UTF-8");
        Assert.AreEqual("Résumé – dash", cp1252.Items[0].Title);

        Assert.AreEqual("Sixteen 日本", Feed("rss-utf16-bom.xml").Title);
    }

    [TestMethod]
    public void TheDecoderFollowsTheOrderAndItsTwoMends()
    {
        var latin1 = Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><x>café</x>");
        Assert.AreEqual("<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><x>café</x>", FeedText.Decode(latin1, null).Text, "real Latin-1 stays Latin-1");
        var utf8 = Encoding.UTF8.GetBytes("<x>café</x>");
        Assert.AreEqual("<x>café</x>", FeedText.Decode(utf8, "windows-1252").Text, "valid UTF-8 labelled 1252 is UTF-8");
        Assert.AreEqual("<x>café</x>", FeedText.Decode(utf8, null).Text);
    }

    [TestMethod]
    public void DoubleEncodedEntitiesAndHtmlInTitlesAreTidied()
    {
        var feed = Feed("rss-double-encoded-titles.xml");
        Assert.AreEqual("Double & trouble", feed.Title);
        Assert.AreEqual("Tom & Jerry – bold", feed.Items[0].Title);
    }

    [TestMethod]
    public void APageInsteadOfAFeedSaysWhichFeedsItLinksToOrThatItIsABotCheck()
    {
        var one = (FeedRead.Page)FeedParser.Parse(FakeFeeds.Fixture("page-one-feed.html"), "text/html", null, new Uri("https://blog.test/"));
        Assert.AreEqual("https://blog.test/rss-plain.xml", one.Feeds.Single().AbsoluteUri);
        Assert.IsFalse(one.BotCheck);

        var two = (FeedRead.Page)FeedParser.Parse(FakeFeeds.Fixture("page-two-feeds.html"), "text/html", null, new Uri("https://blog.test/"));
        Assert.AreEqual(2, two.Feeds.Count);

        var bot = (FeedRead.Page)FeedParser.Parse(FakeFeeds.Fixture("page-bot-check.html"), "text/html", null, new Uri("https://wiki.test/"));
        Assert.IsTrue(bot.BotCheck);
        Assert.AreEqual(0, bot.Feeds.Count);
    }

    [TestMethod]
    public void WhatIsNoFeedIsRefusedWithAReasonAndAnEmptyFeedIsAFeed()
    {
        StringAssert.Contains(((FeedRead.Refused)FeedParser.Parse(FakeFeeds.Fixture("rdf.xml"), null, null, Address)).Why, "RSS 1.0");
        StringAssert.Contains(((FeedRead.Refused)FeedParser.Parse("{\"a\":1}"u8.ToArray(), "application/json", null, Address)).Why, "not a JSON Feed");
        StringAssert.Contains(((FeedRead.Refused)FeedParser.Parse("<<<"u8.ToArray(), null, null, Address)).Why, "not well-formed");
        Assert.AreEqual(0, Feed("rss-empty.xml").Items.Count);
    }

    [TestMethod]
    public void AFeedsOwnWishesForHowOftenItIsReadAreRead()
    {
        var sy = Feed("rss-sy-module.xml");
        Assert.AreEqual(TimeSpan.FromHours(12), sy.Asks, "daily, twice");
        Assert.AreEqual("update period", sy.AsksBy);
        Assert.AreEqual(TimeSpan.FromMinutes(100_000), Feed("rss-long-ttl.xml").Asks);
    }

    [TestMethod]
    public void WhatXmlForbidsIsLeftOutOfTitlesAndOfFeedsOpml()
    {
        Assert.AreEqual("News Desk", FeedText.Title("News\u0007 \ud800Desk\uFFFE"));
        Assert.AreEqual("Emoji \U0001F600 kept", FeedText.Title("Emoji \U0001F600 kept"), "a surrogate pair is kept");
        Assert.AreEqual("a\tb", FeedText.XmlSafe("a\tb\u0000"));

        // a title held in feeds.db from before titles were cleaned
        var bytes = Opml.Write("Feeds\u0001", [new Opml.Entry("Group\u0002", "Bell", "Bell\u0007\udc00", "https://feeds.test/a\u0003", null)]);
        var entry = Opml.Read(Encoding.UTF8.GetString(bytes)).Single();
        Assert.AreEqual("https://feeds.test/a", entry.Address.AbsoluteUri);
    }

    [TestMethod]
    public void DurationsAreReadInEachForm()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(90), FeedParser.Duration("90"));
        Assert.AreEqual(TimeSpan.FromSeconds(90), FeedParser.Duration("1:30"));
        Assert.AreEqual(TimeSpan.FromSeconds(3690), FeedParser.Duration("01:01:30.5"));
        Assert.IsNull(FeedParser.Duration("soon"));
        Assert.IsNull(FeedParser.Duration("0"));
    }

    [TestMethod]
    public void ADurationTooLargeToBelieveIsNoDurationAndTheFeedIsStillRead()
    {
        Assert.IsNull(FeedParser.Duration("99999999999999"), "past what a TimeSpan holds");
        Assert.IsNull(FeedParser.Duration("1e400"), "infinite");
        Assert.IsNull(FeedParser.Duration("999:00:00"), "past a week");
        Assert.AreEqual(FeedParser.LongestDuration, FeedParser.Duration("168:00:00"), "a week exactly");

        var rss = (FeedRead.Feed)FeedParser.Parse(Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\"?><rss version=\"2.0\" xmlns:itunes=\"http://www.itunes.com/dtds/podcast-1.0.dtd\"><channel><title>Long</title>"
            + "<item><title>Endless</title><guid>e1</guid><enclosure url=\"https://feeds.test/e1.mp3\" type=\"audio/mpeg\"/>"
            + "<itunes:duration>99999999999999</itunes:duration></item></channel></rss>"), null, null, Address);
        Assert.IsNull(rss.Data.Items.Single().Duration);

        var json = (FeedRead.Feed)FeedParser.Parse(Encoding.UTF8.GetBytes(
            "{\"version\":\"https://jsonfeed.org/version/1.1\",\"title\":\"Long\",\"items\":[{\"id\":\"e1\",\"content_text\":\"x\","
            + "\"attachments\":[{\"url\":\"https://feeds.test/e1.mp3\",\"mime_type\":\"audio/mpeg\",\"duration_in_seconds\":1e20}]}]}"), "application/feed+json", null, Address);
        Assert.IsNull(json.Data.Items.Single().Duration);
    }
}
