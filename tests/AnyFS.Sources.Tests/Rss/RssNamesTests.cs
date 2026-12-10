using System.Text;
using AnyFS.Sdk;
using AnyFS.Sources.Rss;

namespace AnyFS.Sources.Tests.Rss;

/// <summary>Names (spec 7.14.3), enclosures as files (7.14.6), the Markdown (7.14.4), OPML and the settings' lines (7.14.1).</summary>
[TestClass]
public class RssNamesTests
{
    [TestMethod]
    public void ItemsAreNamedByTheirDayAndTitleSafeForWindowsAndToldApart()
    {
        var items = RssParserTests.Feed("rss-names.xml").Items;
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = items.Select(i => RssNames.Unique(RssNames.Stem(i), taken)).ToList();

        Assert.AreEqual("2026-12-10 Q&A_ Why_ _ _it_ _is_", names[0], "refused characters as underscores (and <Because>, escaped HTML, taken for a tag)");
        Assert.AreEqual("2026-12-10 CON", names[1], "a device name is no name alone, and here it is not alone");
        Assert.IsTrue(names[2].EndsWith('…') && names[2].Length == "2026-12-10 ".Length + RssNames.MaxTitle + 1, names[2]);
        Assert.AreEqual("2026-12-10 Emoji 🎙️ episode", names[3]);
        Assert.AreEqual("2026-12-10 Update", names[4]);
        Assert.AreEqual("2026-12-10 UPDATE (2)", names[5], "names alike but for case are told apart");
        Assert.AreEqual("2026-12-10 Update (3)", names[6]);
        StringAssert.StartsWith(names[7], "2026-12-10 An item with no title but a body");
        StringAssert.EndsWith(names[7], "…");
        Assert.AreEqual("2026-12-10 (untitled)", names[8]);
        Assert.AreEqual("undated No date", names[9]);
        Assert.AreEqual("2026-12-10 Ends with a dot._", names[10], "no name ends in a dot");
        Assert.AreEqual("2026-12-10 Version 1.2 (2)", names[12], "the number goes at the end, not before what looks like an extension");
        foreach (var name in names)
        {
            Assert.AreEqual(SafeNames.Safe(name), name, $"'{name}' is a name Windows takes");
        }
    }

    [TestMethod]
    public void AFeedsFolderIsItsTitleMadeSafe()
    {
        Assert.AreEqual("Names_ a feed _ with _quotes__", RssNames.Folder(RssParserTests.Feed("rss-names.xml").Title!));
    }

    [TestMethod]
    public void EnclosuresTakeTheirExtensionFromTheirAddressElseTheirType()
    {
        Assert.AreEqual(".mp3", FeedFiles.Extension(new FeedEnclosure("https://x.test/a/ep.mp3?token=1", "audio/mpeg", null)));
        Assert.AreEqual(".m4a", FeedFiles.Extension(new FeedEnclosure("https://x.test/redirect/12345", "audio/x-m4a", null)));
        Assert.AreEqual(".mp4", FeedFiles.Extension(new FeedEnclosure("https://x.test/v", "video/mp4; codecs=avc1", null)));
        Assert.AreEqual(".bin", FeedFiles.Extension(new FeedEnclosure("https://x.test/x", "application/x-unknown", null)));
        Assert.IsTrue(FeedFiles.IsMedia(new FeedEnclosure("https://x.test/a.ogg", null, null)), "by extension where there is no type");
        Assert.IsFalse(FeedFiles.IsMedia(new FeedEnclosure("https://x.test/a.pdf", "application/pdf", null)));
        Assert.AreEqual("show notes.pdf", FeedFiles.OwnName(new FeedEnclosure("https://x.test/files/show%20notes.pdf", "application/pdf", null)));
        Assert.AreEqual("transcript.vtt", FeedFiles.OwnName(new FeedEnclosure("https://x.test/transcript", "text/vtt", null)));
    }

    [TestMethod]
    public void AnItemsMarkdownHasItsAddressTitleLabelsRuleAndBody()
    {
        var item = RssParserTests.Feed("rss-plain.xml").Items[0];
        var markdown = Encoding.UTF8.GetString(RssDocuments.Item(item, new ItemContext("Plain Example", null, [], [], DateTimeOffset.UnixEpoch, null), TimeZoneInfo.Utc));
        var expected = "https://blog.example.com/2026/12/second\n\n# Second post\n\n"
            + "**Feed:** Plain Example  \n"
            + "**Published:** Wed 9 Dec 2026 18:00 (UTC+00:00)  \n"
            + "**Author:** Jane Writer  \n"
            + "**Categories:** News, Examples  \n"
            + "**Comments:** https://blog.example.com/2026/12/second#comments  \n"
            + "\n---\n\n";
        StringAssert.StartsWith(markdown, expected);
        StringAssert.Contains(markdown, "**full**");
        StringAssert.Contains(markdown, "(https://blog.example.com/about)", "a relative link made absolute against the item's link");
        StringAssert.Contains(markdown, "https://blog.example.com/2026/12/images/pic.png");
        Assert.IsFalse(markdown.Contains("alert", StringComparison.Ordinal), "scripts are dropped");
        Assert.IsTrue(markdown.EndsWith('\n') && !markdown.EndsWith("\n\n", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AnEpisodesMarkdownNamesItsFileOtherFormatsAndAttachments()
    {
        var item = RssParserTests.Feed("rss-podcast.xml").Items[1];
        var (episode, alsoAs, attachments) = FeedFiles.Sort(item.Enclosures);
        var context = new ItemContext("The Example Show", new ItemFile(episode!, "2026-12-03 Episode two.mp3", 48_200_000), alsoAs,
            [new ItemFile(attachments[0], "2026-12-03 Episode two - show-notes.pdf", 210_000)], DateTimeOffset.UnixEpoch, new DateTimeOffset(2027, 1, 9, 0, 0, 0, TimeSpan.Zero));
        var markdown = Encoding.UTF8.GetString(RssDocuments.Item(item, context, TimeZoneInfo.Utc));
        StringAssert.Contains(markdown, "**Episode:** [2026-12-03 Episode two.mp3](2026-12-03%20Episode%20two.mp3) (audio/mpeg, 48.2 MB, 1:02:03)  \n");
        StringAssert.Contains(markdown, "**Also as:** https://feeds.test/media/ep2.m4a (audio/x-m4a)  \n");
        StringAssert.Contains(markdown, "**Attachment:** [2026-12-03 Episode two - show-notes.pdf](2026-12-03%20Episode%20two%20-%20show-notes.pdf) (application/pdf, 210 KB)  \n");
        StringAssert.Contains(markdown, "**Not in the feed since:** Sat 9 Jan 2027  \n");
    }

    [TestMethod]
    public void AnUndatedItemsMarkdownSaysWhenItWasFirstSeen()
    {
        var item = new FeedItem { Title = "No date" };
        var markdown = Encoding.UTF8.GetString(RssDocuments.Item(item, new ItemContext("F", null, [], [], new DateTimeOffset(2026, 12, 10, 1, 2, 0, TimeSpan.Zero), null), TimeZoneInfo.Utc));
        StringAssert.Contains(markdown, "**Published:** not given (first seen Thu 10 Dec 2026 01:02 (UTC+00:00))");
    }

    [TestMethod]
    public void TheSettingsLinesGiveAnAddressAndANameWithOneGroup()
    {
        var line = FeedLine.Parse("  https://example.com/feed.xml   Linux/Arch Wiki ", out var problem)!;
        Assert.IsNull(problem);
        Assert.AreEqual("Linux", line.Group);
        Assert.AreEqual("Arch Wiki", line.Name);
        Assert.AreEqual("https://example.com/feed.xml Linux/Arch Wiki", line.ToString());
        Assert.AreEqual("https://podcasts.example.com/x.rss", FeedLine.Parse("itpc://podcasts.example.com/x.rss", out _)!.Address.AbsoluteUri);
        Assert.AreEqual("https://example.com/f", FeedLine.Parse("feed:https://example.com/f", out _)!.Address.AbsoluteUri);
        Assert.IsNull(FeedLine.Parse("# a comment", out problem));
        Assert.IsNull(problem);
        Assert.IsNull(FeedLine.Parse("ftp://example.com/x", out problem));
        Assert.IsNotNull(problem);
        Assert.IsNull(FeedLine.Parse("https://example.com/x a/b/c", out problem));
        StringAssert.Contains(problem, "at most one '/'");
    }

    [TestMethod]
    public void AReadersOpmlGivesItsFeedsInGroupsNamedByTheirCategories()
    {
        var flat = Opml.ReadFile(Path.Combine(FakeFeeds.Fixtures, "opml-1.0.opml"));
        Assert.AreEqual("https://blog.example.com/feed.xml Plain Example", flat[0].ToString());
        Assert.AreEqual("https://two.example.com/rss Only a title", flat[1].ToString());

        var nested = Opml.ReadFile(Path.Combine(FakeFeeds.Fixtures, "opml-2.0-nested.opml")).Select(l => l.ToString()).ToList();
        CollectionAssert.AreEqual(new[]
        {
            "https://wiki.archlinux.org/api.php?action=feedrecentchanges&feedformat=atom Linux/Arch Wiki",
            "https://www.debian.org/News/news Linux - Distros/Debian - News",
            "https://podcasts.files.bbci.co.uk/b006qykl.rss Podcasts/In Our Time",
            "https://top.example.com/feed Top level",
        }, nested, "nested categories are one group; a feed twice is once; relative and file: addresses are left out");

        Assert.ThrowsExactly<FormatException>(() => Opml.ReadFile(Path.Combine(FakeFeeds.Fixtures, "not-opml.xml")));
    }

    [TestMethod]
    public void TheOpmlTheSourceWritesReadsBackToTheSameLines()
    {
        var bytes = Opml.Write("Mine", [new Opml.Entry("Linux", "Arch Wiki", "ArchWiki - Recent changes", "https://wiki.test/feed", "https://wiki.test/"), new Opml.Entry(null, "Blog", null, "https://blog.test/rss", null)]);
        var lines = Opml.Read(Encoding.UTF8.GetString(bytes)).Select(l => l.ToString()).ToList();
        CollectionAssert.AreEqual(new[] { "https://wiki.test/feed Linux/Arch Wiki", "https://blog.test/rss Blog" }, lines);
    }

    [TestMethod]
    public void SavingTheSettingsImportsTheOpmlOnceAndTidiesTheList()
    {
        var plugin = new RssPlugin();
        var settings = new RssSettings
        {
            Feeds = "  https://top.example.com/feed  \n# mine\nitpc://podcasts.files.bbci.co.uk/b006qykl.rss Podcasts/In Our Time\n\nhttps://top.example.com/feed",
            ImportOpml = Path.Combine(FakeFeeds.Fixtures, "opml-2.0-nested.opml"),
        };
        Assert.AreEqual(0, plugin.Validate(settings).Count());
        plugin.NormaliseSettings(settings);
        Assert.IsNull(settings.ImportOpml, "the box is emptied once imported");
        CollectionAssert.AreEqual(new[]
        {
            "https://top.example.com/feed",
            "# mine",
            "https://podcasts.files.bbci.co.uk/b006qykl.rss Podcasts/In Our Time",
            "https://wiki.archlinux.org/api.php?action=feedrecentchanges&feedformat=atom Linux/Arch Wiki",
            "https://www.debian.org/News/news Linux - Distros/Debian - News",
        }, settings.Feeds.Split('\n'));
        Assert.AreEqual("RSS", plugin.SuggestName(settings));
        Assert.AreEqual("example.com", plugin.SuggestName(new RssSettings { Feeds = "https://example.com/feed" }));
    }

    [TestMethod]
    public void ValidationSaysWhatIsWrong()
    {
        var plugin = new RssPlugin();
        var messages = plugin.Validate(new RssSettings { Feeds = "not a url\nhttps://ok.test/", CheckMinutes = 5, FeedsAtATime = 0, ImportOpml = "/no/such/file.opml" }).Select(m => m.Message).ToList();
        Assert.IsTrue(messages.Any(m => m.StartsWith("Line 1:", StringComparison.Ordinal)), string.Join("\n", messages));
        Assert.IsTrue(messages.Any(m => m.Contains("15 and 1440", StringComparison.Ordinal)));
        Assert.IsTrue(messages.Any(m => m.Contains("between 1 and 16", StringComparison.Ordinal)));
        Assert.IsTrue(messages.Any(m => m.Contains("no such file", StringComparison.Ordinal)));
        StringAssert.Contains(plugin.Validate(new RssSettings()).Single().Message, "at least one feed");

        var forget = plugin.Validate(new RssSettings { Feeds = "https://ok.test/", ForgetDays = 99_999_999 }).Single();
        Assert.AreEqual(nameof(RssSettings.ForgetDays), forget.Property);
        StringAssert.Contains(forget.Message, "0 keeps them for ever");
        Assert.AreEqual(0, plugin.Validate(new RssSettings { Feeds = "https://ok.test/", ForgetDays = RssSettings.MostForgetDays }).Count());
    }
}
