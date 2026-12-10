using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using AnyFS.Sdk;

namespace AnyFS.Sources.Rss;

/// <summary>A file of an item as its Markdown names it: the enclosure, the file it shows as (null where it is not shown) and its size where known.</summary>
internal sealed record ItemFile(FeedEnclosure Enclosure, string? FileName, long? Length);

/// <summary>What an item's Markdown is made from, beyond the item itself.</summary>
internal sealed record ItemContext(
    string FeedTitle,
    ItemFile? Episode,
    IReadOnlyList<FeedEnclosure> AlsoAs,
    IReadOnlyList<ItemFile> Attachments,
    DateTimeOffset FirstSeen,
    DateTimeOffset? NotInFeedSince);

/// <summary>What feed.md says of a feed beyond what it read of it.</summary>
internal sealed record FeedContext(
    string Address,
    string? Title,
    DateTimeOffset? Checked,
    string? CheckResult,
    TimeSpan Interval,
    string? IntervalWhy,
    int InFeed,
    int Kept,
    string? MovedTo,
    string? FoundAt,
    string? Problem,
    IReadOnlyList<string> ItemNames);

/// <summary>
/// The Markdown the source writes (spec 7.14.4), in the shape the other sources' is: an address on the first line, a title,
/// <c>**Label:** value</c> lines, a rule, then the body converted from HTML by <see cref="HtmlMarkdown"/> (as the other
/// sources convert theirs), its relative links made absolute first. UTF-8 without a byte order mark, <c>\n</c> line ends.
/// Times are shown in the zone given (this computer's, in the source).
/// </summary>
internal static partial class RssDocuments
{
    /// <summary>
    /// Bumped when what the files hold changes: the sizes worked out under another are not the files' any more, and are worked
    /// out again (the store keeps each item's Markdown length under this and a signature of what it was made from).
    /// </summary>
    public const int Format = 1;

    public static byte[] Item(FeedItem item, ItemContext context, TimeZoneInfo zone)
    {
        var sb = new StringBuilder();
        var address = item.Link ?? (Uri.TryCreate(item.Id, UriKind.Absolute, out var id) && id.Scheme is "http" or "https" ? id.AbsoluteUri : null)
            ?? context.Episode?.Enclosure.Url;
        if (address is not null)
        {
            sb.Append(address).Append("\n\n");
        }

        sb.Append("# ").Append(SafeNames.OneLine(RssNames.TitleOf(item))).Append("\n\n");
        Line(sb, "Feed", context.FeedTitle);
        Line(sb, "Published", item.Published is { } published ? Date(published, zone)
            : item.Updated is null ? $"not given (first seen {Date(context.FirstSeen, zone)})" : null);
        Line(sb, "Updated", item.Updated is { } updated && updated != item.Published ? Date(updated, zone) : null);
        Line(sb, "Author", item.Author);
        Line(sb, "Categories", item.Categories.Count == 0 ? null : string.Join(", ", item.Categories));
        if (context.Episode is { } episode)
        {
            Line(sb, "Episode", FileLine(episode, item.Duration));
        }

        foreach (var other in context.AlsoAs)
        {
            Line(sb, "Also as", other.Type is null ? other.Url : $"{other.Url} ({other.Type})");
        }

        foreach (var attachment in context.Attachments)
        {
            Line(sb, "Attachment", FileLine(attachment, null));
        }

        Line(sb, "Season", item.Season is { } season ? item.Episode is { } number ? $"{season}, episode {number}" : $"{season}" : item.Episode is { } alone ? $"episode {alone}" : null);
        Line(sb, "Comments", item.Comments);
        Line(sb, "Not in the feed since", context.NotInFeedSince is { } since ? Day(since, zone) : null);
        sb.Append("\n---\n\n");
        var body = Body(item.Body, item.BodyIsText, item.BaseUrl);
        if (body.Length > 0)
        {
            sb.Append(body).Append('\n');
        }

        return Bytes(sb);
    }

    public static byte[] Feed(FeedData? data, FeedContext context, TimeZoneInfo zone)
    {
        var sb = new StringBuilder();
        sb.Append(context.Address).Append("\n\n");
        sb.Append("# ").Append(SafeNames.OneLine(data?.Title ?? context.Title ?? context.Address)).Append("\n\n");
        Line(sb, "Site", data?.Site);
        Line(sb, "Format", data is null ? null : data.Podcast ? $"{data.Format} (podcast)" : data.Format);
        Line(sb, "Author", data?.Author);
        Line(sb, "Language", data?.Language);
        Line(sb, "Last changed", data?.Updated is { } updated ? Date(updated, zone) : null);
        Line(sb, "Last checked", context.Checked is { } at ? $"{Date(at, zone)}{(context.CheckResult is { } result ? ", " + result : "")}" : "not yet");
        Line(sb, "Checked every", $"{Minutes(context.Interval)}{(context.IntervalWhy is { } why ? $" ({why})" : "")}");
        Line(sb, "Items", context.Kept > 0 ? $"{context.InFeed:N0} in the feed now, {context.Kept:N0} kept from before" : $"{context.InFeed:N0} in the feed now");
        Line(sb, "Found at", context.FoundAt is { } found ? $"{found} (the address given is a web page; put this one in the source's settings)" : null);
        Line(sb, "Moved", context.MovedTo is { } moved ? $"permanently to {moved}; update the address in the source's settings" : null);
        Line(sb, "Problem", context.Problem);
        sb.Append("\n---\n\n");
        var description = Body(data?.Description, data?.DescriptionIsText ?? true, data?.Site ?? context.Address);
        if (description.Length > 0)
        {
            sb.Append(description).Append("\n\n");
        }

        if (context.ItemNames.Count > 0)
        {
            sb.Append("## Items\n\n");
            foreach (var name in context.ItemNames)
            {
                sb.Append("- [").Append(EscapeLinkText(name)).Append("](").Append(Uri.EscapeDataString(name + ".md")).Append(")\n");
            }
        }

        return Bytes(sb);
    }

    private static string FileLine(ItemFile file, TimeSpan? duration)
    {
        var details = new List<string>();
        if (file.Enclosure.Type is { } type)
        {
            details.Add(type);
        }

        if (file.Length is { } length and > 0)
        {
            details.Add(Size(length));
        }

        if (duration is { } d)
        {
            details.Add(Duration(d));
        }

        var link = file.FileName is { } name ? $"[{EscapeLinkText(name)}]({Uri.EscapeDataString(name)})" : file.Enclosure.Url;
        return details.Count == 0 ? link : $"{link} ({string.Join(", ", details)})";
    }

    private static string EscapeLinkText(string text) => text.Replace("[", "\\[").Replace("]", "\\]");

    /// <summary>A size as a person reads it: <c>48.2 MB</c> (powers of a thousand, as podcast apps show them).</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1_000 => $"{bytes} bytes",
        < 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e3:0.#} KB"),
        < 1_000_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e9:0.##} GB"),
    };

    /// <summary>A duration: <c>1:02:13</c>, or <c>51:46</c> under an hour.</summary>
    public static string Duration(TimeSpan d)
        => d.TotalHours >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}") : string.Create(CultureInfo.InvariantCulture, $"{d.Minutes}:{d.Seconds:00}");

    private static string Minutes(TimeSpan span)
    {
        var minutes = (long)Math.Round(span.TotalMinutes);
        return minutes % 1440 == 0 && minutes >= 1440 ? $"{minutes / 1440} day{(minutes == 1440 ? "" : "s")}" : $"{minutes} minutes";
    }

    /// <summary>A time as the documents write it, in <paramref name="zone"/>: <c>Fri 30 Oct 2026 14:02 (UTC+10:00)</c>, as the other sources'.</summary>
    public static string Date(DateTimeOffset time, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTime(time, zone).ToString("ddd d MMM yyyy HH:mm (UTCzzz)", CultureInfo.InvariantCulture);

    public static string Day(DateTimeOffset time, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTime(time, zone).ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture);

    private static void Line(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            sb.Append("**").Append(label).Append(":** ").Append(SafeNames.OneLine(value)).Append("  \n");
        }
    }

    private static byte[] Bytes(StringBuilder sb) => Encoding.UTF8.GetBytes(sb.ToString().TrimEnd('\n', ' ') + "\n");

    /// <summary>A body as Markdown: text as it is (its line ends tidied), HTML converted after its links are made absolute.</summary>
    public static string Body(string? body, bool isText, string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "";
        }

        if (isText)
        {
            return Tidy(body);
        }

        Uri.TryCreate(baseUrl, UriKind.Absolute, out var against);
        return HtmlMarkdown.Deep(() => FromHtml(body, against));
    }

    // on the thread HTML is converted on, which goes as deep as the HTML nests (HtmlMarkdown): its parsing here too
    private static string FromHtml(string html, Uri? against)
    {
        var document = new HtmlParser().ParseDocument("<!DOCTYPE html><html><body>" + html + "</body></html>");
        var body = document.Body!;
        foreach (var element in body.QuerySelectorAll("script, style, noscript, iframe").ToList())
        {
            element.Remove();
        }

        foreach (var (selector, attribute) in new[] { ("a[href]", "href"), ("img[src]", "src") })
        {
            foreach (var element in body.QuerySelectorAll(selector))
            {
                Absolute(element, attribute, against);
            }
        }

        return Tidy(HtmlMarkdown.Convert(body.InnerHtml));
    }

    private static void Absolute(IElement element, string attribute, Uri? against)
    {
        var value = element.GetAttribute(attribute)?.Trim();
        if (string.IsNullOrEmpty(value) || value.StartsWith('#') || value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if ((against is null ? Uri.TryCreate(value, UriKind.Absolute, out var absolute) : Uri.TryCreate(against, value, out absolute)) && absolute.Scheme is "http" or "https")
        {
            element.SetAttribute(attribute, absolute.AbsoluteUri);
        }
    }

    private static string Tidy(string markdown) => BlankLines().Replace(markdown.Replace("\r\n", "\n").Replace('\r', '\n'), "\n\n").Trim();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLines();
}
