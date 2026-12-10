using AnyFS.Sdk;

namespace AnyFS.Sources.Rss;

/// <summary>
/// One feed as a line of the settings names it (spec 7.14.1): its address, and the folder it goes in where the line gives
/// one, a group above it where that holds a <c>/</c>.
/// </summary>
internal sealed record FeedLine(Uri Address, string? Group, string? Name)
{
    /// <summary>The address as the store and the list compare it: no fragment, the scheme and host in lower case.</summary>
    public string Key => Normalised(Address);

    public static string Normalised(Uri address) => new UriBuilder(address) { Fragment = "" }.Uri.AbsoluteUri;

    /// <summary>
    /// A line of the list read: <c>https://example.com/feed.xml</c>, or <c>https://example.com/feed.xml Group/Name</c>.
    /// Null for a blank line or a comment; <paramref name="problem"/> says why a line that is neither cannot be read.
    /// </summary>
    public static FeedLine? Parse(string line, out string? problem)
    {
        problem = null;
        var text = line.Trim();
        if (text.Length == 0 || text.StartsWith('#'))
        {
            return null;
        }

        var space = text.IndexOfAny([' ', '\t']);
        var address = space < 0 ? text : text[..space];
        var name = space < 0 ? null : text[(space + 1)..].Trim();
        if (ParseAddress(address) is not { } uri)
        {
            problem = $"'{address}' is not an http or https address.";
            return null;
        }

        if (string.IsNullOrEmpty(name))
        {
            return new FeedLine(uri, null, null);
        }

        var parts = name.Split('/');
        if (parts.Length > 2 || parts.Any(p => p.Trim().Length == 0))
        {
            problem = $"'{name}': a folder name holds at most one '/', with a name on either side of it (Group/Name).";
            return null;
        }

        return parts.Length == 2 ? new FeedLine(uri, parts[0].Trim(), parts[1].Trim()) : new FeedLine(uri, null, parts[0].Trim());
    }

    /// <summary>An address of a feed: http or https, the podcast schemes (<c>feed:</c>, <c>itpc:</c>, <c>pcast:</c>) as https.</summary>
    public static Uri? ParseAddress(string text)
    {
        text = text.Trim();
        foreach (var scheme in new[] { "feed://", "itpc://", "pcast://" })
        {
            if (text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                text = "https://" + text[scheme.Length..];
                break;
            }
        }

        // feed:https://… is the other way feed: is written
        if (text.StartsWith("feed:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[5..];
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 ? uri : null;
    }

    /// <summary>The line as the list writes it.</summary>
    public override string ToString()
        => Name is null ? Address.AbsoluteUri : $"{Address.AbsoluteUri} {(Group is null ? "" : Group + "/")}{Name}";
}

public sealed class RssSettings
{
    [Setting("Feeds (one per line)", Primary = true, Order = 0, Kind = SettingKind.Multiline,
        Placeholder = "https://example.com/feed.xml\nhttps://podcasts.example.net/show.rss Podcasts/The Show",
        Hint = "A feed's address on each line: RSS, Atom or JSON Feed. A name after the address, separated by a space, names its folder; a '/' in the name puts it in a group folder (Linux/Arch Wiki). Lines starting with # are skipped.")]
    public string Feeds { get; set; } = "";

    [Setting("Import OPML", Order = 1, Kind = SettingKind.FilePath, Placeholder = "subscriptions.opml",
        Hint = "A feed reader's export. When the source is saved, its feeds are added to the list above (each in a group folder named by its category) and this box is emptied. Importing again only adds feeds.")]
    public string? ImportOpml { get; set; }

    [Setting("Episodes and attachments", Order = 2,
        Hint = "Each podcast episode and other attachment as a file beside its item's Markdown, read from the publisher only when opened (so a player can seek), and each podcast's cover as folder.jpg.")]
    public bool Enclosures { get; set; } = true;

    [Setting("Keep items that leave the feed", Order = 3,
        Hint = "A feed carries only its latest items. On: AnyFS keeps every item it has seen, on this computer, so nothing disappears as the feed moves on. Off: only what each feed holds now.")]
    public bool KeepHistory { get; set; } = true;

    [Setting("Forget kept items after (days)", Advanced = true, Order = 4,
        Hint = "An item no longer in its feed is forgotten this many days after it was published (or first seen, where it gives no date). 0 keeps them for ever.")]
    public int ForgetDays { get; set; }

    [Setting("Most items kept per feed", Advanced = true, Order = 5,
        Hint = "Past this many, the oldest items no longer in the feed are forgotten first. An item still in the feed is always shown. 0 is no limit.")]
    public int MaxItemsPerFeed { get; set; }

    [Setting("Check feeds every (minutes)", Advanced = true, Order = 6,
        Hint = "How often each feed is asked whether it has changed; 15 at the least. A feed that asks to be read less often (its ttl, or its update period) is read less often, a day at the most.")]
    public int CheckMinutes { get; set; } = 60;

    [Setting("Feeds at a time", Advanced = true, Order = 7, Hint = "How many requests AnyFS has open at once in the background, never more than 2 to one server.")]
    public int FeedsAtATime { get; set; } = 4;

    /// <summary>The least time between two reads of a feed (spec 7.14.7).</summary>
    internal static readonly TimeSpan LeastInterval = TimeSpan.FromMinutes(15);

    /// <summary>The longest a feed's own wishes put off its next read.</summary>
    internal static readonly TimeSpan LongestInterval = TimeSpan.FromDays(1);

    /// <summary>The feeds the list names, each once, in its order; lines that cannot be read left out (<see cref="Problems"/> says which).</summary>
    internal IReadOnlyList<FeedLine> Lines()
    {
        var lines = new List<FeedLine>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in (Feeds ?? "").Split('\n'))
        {
            if (FeedLine.Parse(raw, out _) is { } line && seen.Add(line.Key))
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    /// <summary>What is wrong with each line of the list that cannot be read.</summary>
    internal IEnumerable<string> Problems()
    {
        var n = 0;
        foreach (var raw in (Feeds ?? "").Split('\n'))
        {
            n++;
            FeedLine.Parse(raw, out var problem);
            if (problem is not null)
            {
                yield return $"Line {n}: {problem}";
            }
        }
    }

    internal TimeSpan Interval => TimeSpan.FromMinutes(Math.Max(CheckMinutes, (int)LeastInterval.TotalMinutes));

    internal int AtATime => Math.Clamp(FeedsAtATime, 1, 16);

    /// <summary>The most "Forget kept items after" takes: a hundred years (0 already keeps them for ever).</summary>
    internal const int MostForgetDays = 36_500;

    /// <summary>How long a kept item is kept: none where it is kept for ever, and no more than <see cref="MostForgetDays"/>, whatever the settings file says.</summary>
    internal TimeSpan? ForgetAfter => ForgetDays > 0 ? TimeSpan.FromDays(Math.Min(ForgetDays, MostForgetDays)) : null;
}
