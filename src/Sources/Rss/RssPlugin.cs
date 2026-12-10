using System.Diagnostics.CodeAnalysis;
using AnyFS.Sdk;

namespace AnyFS.Sources.Rss;

/// <summary>
/// RSS and podcasts (type <c>rss</c>, folder <c>rss</c>, spec 7.14): web feeds (RSS 2.0, Atom 1.0, JSON Feed) as a folder
/// per feed of Markdown items, a podcast's episodes as files streamed from the publisher. Read-only, public feeds, no sign-in.
/// </summary>
public sealed class RssPlugin : ISourcePlugin, IValidatable, ITestable
{
    /// <summary>How many feeds Test reads at most.</summary>
    internal const int MostTested = 20;

    public string TypeId => "rss";

    public string DisplayName => "RSS and podcasts";

    public string Description => "Web feeds (RSS, Atom, JSON Feed) as a folder per feed of Markdown items; a podcast's episodes as files that play straight off the mount. Keeps items after the feed lets them go. Read-only.";

    public string TypeFolder => "rss";

    /// <summary>The generic feed symbol (three arcs on an orange square), a PNG (Assets/rss.png); not anyone's logo.</summary>
    public Stream? OpenIcon() => typeof(RssPlugin).Assembly.GetManifestResourceStream("rss.png");

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type SettingsType => typeof(RssSettings);

    public object CreateDefaultSettings() => new RssSettings();

    public ISource CreateSource(object settings) => new RssSource((RssSettings)settings);

    /// <summary>One feed: its host. Several: "RSS".</summary>
    public string? SuggestName(object settings)
    {
        var s = (RssSettings)settings;
        var lines = s.Lines();
        if (lines.Count == 0 && string.IsNullOrWhiteSpace(s.ImportOpml))
        {
            return null;
        }

        var name = lines.Count == 1 && string.IsNullOrWhiteSpace(s.ImportOpml) ? lines[0].Name ?? lines[0].Address.Host : "RSS";
        var safe = SafeNames.Suggested(name);
        return safe.Length == 0 ? null : safe;
    }

    /// <summary>
    /// The list tidied (each line trimmed, the podcast schemes as https, each feed once) and the OPML's feeds added to its
    /// end, the OPML box then emptied (spec 7.14.1). A file that cannot be read was refused by <see cref="Validate"/> first;
    /// should it fail here all the same, the box is kept, so nothing is lost.
    /// </summary>
    public void NormaliseSettings(object settings)
    {
        var s = (RssSettings)settings;
        var kept = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in (s.Feeds ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var text = raw.Trim();
            var line = FeedLine.Parse(text, out var problem);
            if (line is not null)
            {
                if (seen.Add(line.Key))
                {
                    kept.Add(line.ToString());
                }
            }
            else if (problem is not null || text.StartsWith('#'))
            {
                // a comment, or a line that could not be read, is kept as it is: Validate said what is wrong with it
                kept.Add(text);
            }
        }

        if (!string.IsNullOrWhiteSpace(s.ImportOpml))
        {
            try
            {
                foreach (var line in Opml.ReadFile(s.ImportOpml.Trim().Trim('"')))
                {
                    if (seen.Add(line.Key))
                    {
                        kept.Add(line.ToString());
                    }
                }

                s.ImportOpml = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                // kept: the next save tries again
            }
        }

        s.Feeds = string.Join("\n", kept);
    }

    public IEnumerable<ValidationMessage> Validate(object settings)
    {
        var s = (RssSettings)settings;
        foreach (var problem in s.Problems())
        {
            yield return new ValidationMessage(problem, nameof(RssSettings.Feeds));
        }

        var hasOpml = !string.IsNullOrWhiteSpace(s.ImportOpml);
        if (hasOpml)
        {
            string? why = null;
            try
            {
                if (Opml.ReadFile(s.ImportOpml!.Trim().Trim('"')).Count == 0)
                {
                    why = "it lists no feeds";
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                why = "there is no such file";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                why = ex.Message;
            }

            if (why is not null)
            {
                yield return new ValidationMessage($"The OPML file can't be imported: {why}.", nameof(RssSettings.ImportOpml));
            }
        }

        if (s.Lines().Count == 0 && !hasOpml)
        {
            yield return new ValidationMessage("Add at least one feed's address, or an OPML file to import.", nameof(RssSettings.Feeds));
        }

        if (s.CheckMinutes is < 15 or > 1440)
        {
            yield return new ValidationMessage("Check feeds every must be between 15 and 1440 minutes (a day).", nameof(RssSettings.CheckMinutes));
        }

        if (s.FeedsAtATime is < 1 or > 16)
        {
            yield return new ValidationMessage("Feeds at a time must be between 1 and 16.", nameof(RssSettings.FeedsAtATime));
        }

        if (s.ForgetDays is < 0 or > RssSettings.MostForgetDays)
        {
            yield return new ValidationMessage($"Forget kept items after must be between 0 and {RssSettings.MostForgetDays} days; 0 keeps them for ever.", nameof(RssSettings.ForgetDays));
        }

        if (s.MaxItemsPerFeed < 0)
        {
            yield return new ValidationMessage("Most items kept per feed must be 0 (no limit) or more.", nameof(RssSettings.MaxItemsPerFeed));
        }
    }

    public Task<TestResult> TestAsync(object settings, IProgress<string> progress, CancellationToken ct) => TestAsync((RssSettings)settings, progress, handler: null, ct);

    /// <summary>Reads each feed (up to <see cref="MostTested"/>) as the source would, and says what it found in each, or why it failed.</summary>
    internal static async Task<TestResult> TestAsync(RssSettings s, IProgress<string> progress, HttpMessageHandler? handler, CancellationToken ct)
    {
        var lines = s.Lines().Take(MostTested).ToList();
        if (lines.Count == 0)
        {
            return new TestResult(false, "There are no feeds to read.");
        }

        using var http = new RssHttp(handler, null, s.AtATime);
        var results = new string[lines.Count];
        var ok = 0;
        var done = 0;
        await Task.WhenAll(lines.Select(async (line, i) =>
        {
            var (good, text) = await http.InBackgroundAsync(line.Address, () => TestOneAsync(http, line.Address, ct), ct).ConfigureAwait(false);
            results[i] = text;
            if (good)
            {
                Interlocked.Increment(ref ok);
            }

            progress.Report($"Read {Interlocked.Increment(ref done)} of {lines.Count} feeds");
        })).ConfigureAwait(false);

        var more = s.Lines().Count > MostTested ? $"\n(the first {MostTested} feeds of {s.Lines().Count} were read)" : "";
        return new TestResult(ok == lines.Count, string.Join("\n", results) + more);
    }

    private static async Task<(bool Good, string Text)> TestOneAsync(RssHttp http, Uri address, CancellationToken ct)
    {
        try
        {
            var fetched = await http.FetchFeedAsync(address, null, null, null, ct).ConfigureAwait(false);

            // a page linking to one feed: the source reads that feed, so the test does too
            if (fetched is Fetched.Read { What: FeedRead.Page { Feeds: [var only], BotCheck: false } })
            {
                var (good, text) = Said(only, await http.FetchFeedAsync(only, null, null, null, ct).ConfigureAwait(false));
                return (good, $"{address} is a web page; it links to the feed {only.AbsoluteUri}, which is read instead. "
                    + (good ? "Putting that address in the settings saves a request each time. " : "") + text);
            }

            return Said(address, fetched);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            return (false, $"{address}: reading it went wrong ({ex.Message}).");
        }
    }

    private static (bool Good, string Text) Said(Uri address, Fetched fetched)
        => fetched switch
        {
            Fetched.Read { What: FeedRead.Feed { Data: var data } } => (true, $"{address.Host}: {data.Title ?? "(untitled)"}, {data.Format}{(data.Podcast ? " podcast" : "")}, {data.Items.Count} items."),
            Fetched.Read { What: FeedRead.Page { BotCheck: true } } => (false, $"{address}: the site answered with a bot check instead of a feed."),
            Fetched.Read { What: FeedRead.Page page } when page.Feeds.Count > 0 => (false, $"{address} is a web page. The feeds it links to: {string.Join(", ", page.Feeds.Select(f => f.AbsoluteUri))}"),
            Fetched.Read { What: FeedRead.Page } => (false, $"{address} is a web page that links to no feed."),
            Fetched.Read { What: FeedRead.Refused refused } => (false, $"{address}: not a feed this source reads ({refused.Why})."),
            Fetched.Gone => (false, $"{address}: the feed is gone (HTTP 410)."),
            Fetched.Failed failed => (false, $"{address}: {failed.Problem}."),
            _ => (true, $"{address}: unchanged."),
        };
}
