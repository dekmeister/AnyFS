using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Html.Parser;

namespace AnyFS.Sources.Rss;

/// <summary>What a feed's address answered with, read.</summary>
internal abstract record FeedRead
{
    /// <summary>A feed, read whole or (<paramref name="Note"/>) as far as it could be.</summary>
    public sealed record Feed(FeedData Data, string? Note = null) : FeedRead;

    /// <summary>A web page: the feeds it links to, and whether it is a bot check put in front of the site.</summary>
    public sealed record Page(IReadOnlyList<Uri> Feeds, bool BotCheck) : FeedRead;

    /// <summary>Something that is no feed this source reads, and why.</summary>
    public sealed record Refused(string Why) : FeedRead;
}

/// <summary>
/// A feed's bytes read into the same model whatever their format (spec 7.14.8): RSS 2.0, Atom 1.0, JSON Feed 1.0 and
/// 1.1. XML is read without its DTD and without resolving anything (no external entities, nothing to expand); what it
/// refuses is cleaned once (<see cref="FeedText.Clean"/>) and tried again, and a document cut off part way is read up to its
/// last whole item. An HTML page answers with the feeds it links to.
/// </summary>
internal static class FeedParser
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Itunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";
    private static readonly XNamespace Sy = "http://purl.org/rss/1.0/modules/syndication/";
    private static readonly XNamespace Media = "http://search.yahoo.com/mrss/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

    /// <summary>The longest duration believed: past it a feed's figure is a mistake, and no duration is shown.</summary>
    internal static readonly TimeSpan LongestDuration = TimeSpan.FromDays(7);

    public static FeedRead Parse(byte[] bytes, string? mediaType, string? charset, Uri address)
    {
        var (text, _) = FeedText.Decode(bytes, charset);
        var start = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (start.StartsWith('{') || mediaType is not null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) && !start.StartsWith('<'))
        {
            return Json(start, address);
        }

        if (LooksLikeHtml(start))
        {
            return Page(start, address);
        }

        string? note = null;
        XDocument? doc = Load(FeedText.WithoutDeclaredEncoding(start));
        if (doc is null)
        {
            var clean = FeedText.Clean(start);
            doc = Load(FeedText.WithoutDeclaredEncoding(clean));
            if (doc is null && FeedText.CloseAfterLastItem(clean) is { } closed)
            {
                doc = Load(FeedText.WithoutDeclaredEncoding(closed));
                note = doc is null ? null : "the feed was cut off part way; it is read up to its last whole item";
            }
        }

        if (doc?.Root is not { } root)
        {
            return new FeedRead.Refused("it is not well-formed XML, even after cleaning");
        }

        var data = root.Name.LocalName switch
        {
            "rss" => Rss(root, address),
            "feed" when root.Name.Namespace == Atom => AtomFeed(root, address),
            _ => null,
        };
        if (data is not null)
        {
            return new FeedRead.Feed(data, note);
        }

        if (root.Name == Rdf + "RDF")
        {
            return new FeedRead.Refused("it is RSS 1.0 (RDF), which this source does not read yet");
        }

        return root.Name.LocalName.Equals("html", StringComparison.OrdinalIgnoreCase)
            ? Page(start, address)
            : new FeedRead.Refused($"it is XML, but not RSS 2.0 or Atom (its root is <{root.Name.LocalName}>)");
    }

    private static XDocument? Load(string text)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                CheckCharacters = false,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersFromEntities = 1024,
            });
            return XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static bool LooksLikeHtml(string text)
    {
        var head = text.Length > 512 ? text[..512] : text;
        return head.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || (!head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<html", StringComparison.OrdinalIgnoreCase));
    }

    // --- a page ------------------------------------------------------------------------------------------------------

    private static FeedRead Page(string html, Uri address)
    {
        var document = new HtmlParser().ParseDocument(html);
        var feeds = new List<Uri>();
        foreach (var link in document.QuerySelectorAll("link[rel~=alternate][href]"))
        {
            var type = (link.GetAttribute("type") ?? "").Trim().ToLowerInvariant();
            if (type is "application/rss+xml" or "application/atom+xml" or "application/feed+json" or "application/json"
                && Uri.TryCreate(address, link.GetAttribute("href")!.Trim(), out var feed) && feed.Scheme is "http" or "https" && !feeds.Contains(feed))
            {
                feeds.Add(feed);
            }
        }

        var title = document.Title ?? "";
        var botCheck = feeds.Count == 0 && (title.Contains("not a bot", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Just a moment...", StringComparison.OrdinalIgnoreCase)
            || html.Contains("/.within.website/", StringComparison.Ordinal)
            || html.Contains("cf-challenge", StringComparison.Ordinal)
            || html.Contains("challenge-platform", StringComparison.Ordinal));
        return new FeedRead.Page(feeds, botCheck);
    }

    // --- RSS 2.0 -----------------------------------------------------------------------------------------------------

    private static FeedData? Rss(XElement root, Uri address)
    {
        var channel = root.Element("channel");
        if (channel is null)
        {
            return null;
        }

        var site = Text(channel.Element("link"));
        var items = new List<FeedItem>();
        foreach (var item in channel.Elements("item"))
        {
            items.Add(RssItem(item, address));
        }

        TimeSpan? asks = null;
        string? asksBy = null;
        if (int.TryParse(Text(channel.Element("ttl")), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ttl) && ttl > 0)
        {
            asks = TimeSpan.FromMinutes(ttl);
            asksBy = "ttl";
        }

        if (SyPeriod(channel) is { } period && (asks is null || period > asks))
        {
            asks = period;
            asksBy = "update period";
        }

        var image = channel.Element(Itunes + "image")?.Attribute("href")?.Value ?? Text(channel.Element("image")?.Element("url"));
        var podcast = channel.Elements().Any(e => e.Name.Namespace == Itunes) || items.Any(i => i.Enclosures.Any(e => FeedFiles.IsMedia(e)));
        return new FeedData
        {
            Format = "RSS 2.0",
            Podcast = podcast,
            Title = FeedText.Title(Text(channel.Element("title"))),
            Site = Absolute(site, address),
            Description = Text(channel.Element("description")) ?? Text(channel.Element(Itunes + "summary")),
            Author = Text(channel.Element(Itunes + "author")) ?? Text(channel.Element("managingEditor")) ?? Text(channel.Element(Dc + "creator")),
            Language = Text(channel.Element("language")),
            Updated = FeedDates.Parse(Text(channel.Element("lastBuildDate")) ?? Text(channel.Element("pubDate"))),
            Image = Absolute(image, address),
            Asks = asks,
            AsksBy = asksBy,
            NewFeedUrl = Absolute(Text(channel.Element(Itunes + "new-feed-url")), address),
            Items = items,
        };
    }

    private static FeedItem RssItem(XElement item, Uri address)
    {
        var link = Absolute(Text(item.Element("link")), address);
        var guid = item.Element("guid");
        var guidText = Text(guid);
        if (link is null && guidText is not null && !string.Equals(guid?.Attribute("isPermaLink")?.Value, "false", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(guidText, UriKind.Absolute, out var permalink) && permalink.Scheme is "http" or "https")
        {
            link = permalink.AbsoluteUri;
        }

        var encoded = Text(item.Element(Content + "encoded"));
        var description = Text(item.Element("description")) ?? Text(item.Element(Itunes + "summary"));
        var enclosures = item.Elements("enclosure")
            .Select(e => Enclosure(e.Attribute("url")?.Value, e.Attribute("type")?.Value, e.Attribute("length")?.Value, address))
            .OfType<FeedEnclosure>().ToList();
        if (enclosures.Count == 0)
        {
            enclosures = MediaContent(item, address);
        }

        var categories = item.Elements("category").Select(Text).Concat(item.Elements(Dc + "subject").Select(Text)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new FeedItem
        {
            Id = guidText,
            Title = FeedText.Title(Text(item.Element("title")) ?? Text(item.Element(Itunes + "title"))),
            Link = link,
            Published = FeedDates.Parse(Text(item.Element("pubDate")) ?? Text(item.Element(Dc + "date"))),
            Author = Text(item.Element(Itunes + "author")) ?? Text(item.Element(Dc + "creator")) ?? Text(item.Element("author")),
            Categories = categories,
            Body = encoded ?? description,
            BaseUrl = BaseOf(item, link ?? address.AbsoluteUri, address),
            Comments = Absolute(Text(item.Element("comments")), address),
            Season = Number(Text(item.Element(Itunes + "season"))),
            Episode = Number(Text(item.Element(Itunes + "episode"))),
            Duration = Duration(Text(item.Element(Itunes + "duration"))),
            Enclosures = enclosures,
        };
    }

    /// <summary>Media RSS's audio and video, for an item with no enclosure (its images are thumbnails, not files of the item).</summary>
    private static List<FeedEnclosure> MediaContent(XElement item, Uri address)
        => item.Descendants(Media + "content")
            .Where(c => (c.Attribute("medium")?.Value is "audio" or "video") || (c.Attribute("type")?.Value ?? "").StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || (c.Attribute("type")?.Value ?? "").StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            .Select(c => Enclosure(c.Attribute("url")?.Value, c.Attribute("type")?.Value, c.Attribute("fileSize")?.Value, address))
            .OfType<FeedEnclosure>().ToList();

    private static TimeSpan? SyPeriod(XElement channel)
    {
        var period = Text(channel.Element(Sy + "updatePeriod"))?.ToLowerInvariant();
        if (period is null)
        {
            return null;
        }

        var span = period switch
        {
            "hourly" => TimeSpan.FromHours(1),
            "daily" => TimeSpan.FromDays(1),
            "weekly" => TimeSpan.FromDays(7),
            "monthly" => TimeSpan.FromDays(30),
            "yearly" => TimeSpan.FromDays(365),
            _ => (TimeSpan?)null,
        };
        var frequency = Number(Text(channel.Element(Sy + "updateFrequency"))) is { } f and > 0 ? f : 1;
        return span / frequency;
    }

    // --- Atom 1.0 ----------------------------------------------------------------------------------------------------

    private static FeedData AtomFeed(XElement root, Uri address)
    {
        var feedBase = BaseOf(root, address.AbsoluteUri, address);
        var items = root.Elements(Atom + "entry").Select(e => AtomEntry(e, root, address)).ToList();
        var (description, descriptionIsText) = AtomText(root.Element(Atom + "subtitle"));
        return new FeedData
        {
            Format = "Atom 1.0",
            Podcast = items.Any(i => i.Enclosures.Any(e => FeedFiles.IsMedia(e))),
            Title = FeedText.Title(AtomText(root.Element(Atom + "title")).Text),
            Site = Link(root, "alternate", feedBase),
            Description = description,
            DescriptionIsText = descriptionIsText,
            Author = Text(root.Element(Atom + "author")?.Element(Atom + "name")),
            Language = root.Attribute(XNamespace.Xml + "lang")?.Value,
            Updated = FeedDates.Parse(Text(root.Element(Atom + "updated"))),
            Image = Absolute(Text(root.Element(Atom + "logo")) ?? Text(root.Element(Atom + "icon")), new Uri(feedBase)),
            Items = items,
        };
    }

    private static FeedItem AtomEntry(XElement entry, XElement feed, Uri address)
    {
        var entryBase = BaseOf(entry, address.AbsoluteUri, address);
        var link = Link(entry, "alternate", entryBase);
        var content = entry.Element(Atom + "content");
        var (body, isText) = content?.Attribute("src") is null ? AtomText(content) : (null, false);
        if (string.IsNullOrWhiteSpace(body))
        {
            (body, isText) = AtomText(entry.Element(Atom + "summary"));
        }

        var enclosures = entry.Elements(Atom + "link")
            .Where(l => string.Equals(l.Attribute("rel")?.Value, "enclosure", StringComparison.OrdinalIgnoreCase))
            .Select(l => Enclosure(l.Attribute("href")?.Value, l.Attribute("type")?.Value, l.Attribute("length")?.Value, new Uri(entryBase)))
            .OfType<FeedEnclosure>().ToList();
        var author = Text(entry.Element(Atom + "author")?.Element(Atom + "name")) ?? Text(feed.Element(Atom + "author")?.Element(Atom + "name"));
        var categories = entry.Elements(Atom + "category").Select(c => c.Attribute("label")?.Value ?? c.Attribute("term")?.Value)
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new FeedItem
        {
            Id = Text(entry.Element(Atom + "id")),
            Title = FeedText.Title(AtomText(entry.Element(Atom + "title")).Text),
            Link = link,
            Published = FeedDates.Parse(Text(entry.Element(Atom + "published"))),
            Updated = FeedDates.Parse(Text(entry.Element(Atom + "updated"))),
            Author = author,
            Categories = categories,
            Body = body,
            BodyIsText = isText,
            BaseUrl = content is not null ? BaseOf(content, link ?? entryBase, address) : link ?? entryBase,
            Comments = Link(entry, "replies", entryBase),
            Enclosures = enclosures,
        };
    }

    /// <summary>An Atom text construct: <c>text</c> as text, <c>html</c> as the HTML it escapes, <c>xhtml</c> as the markup inside its div.</summary>
    private static (string? Text, bool IsText) AtomText(XElement? element)
    {
        if (element is null)
        {
            return (null, false);
        }

        var type = (element.Attribute("type")?.Value ?? "text").ToLowerInvariant();
        if (type is "xhtml" || type.EndsWith("xhtml+xml", StringComparison.Ordinal))
        {
            var div = element.Elements().FirstOrDefault();
            var inner = div is null ? element.Nodes() : div.Nodes();
            return (string.Concat(inner.Select(n => n.ToString(SaveOptions.DisableFormatting))).Replace(" xmlns=\"http://www.w3.org/1999/xhtml\"", ""), false);
        }

        return (Text(element), type is "text" || type.StartsWith("text/plain", StringComparison.Ordinal));
    }

    private static string? Link(XElement element, string rel, string baseUrl)
    {
        var link = element.Elements(Atom + "link").FirstOrDefault(l => string.Equals(l.Attribute("rel")?.Value ?? "alternate", rel, StringComparison.OrdinalIgnoreCase)
            && (rel != "alternate" || l.Attribute("type")?.Value is null or "text/html" or "application/xhtml+xml"));
        return Absolute(link?.Attribute("href")?.Value, new Uri(baseUrl));
    }

    // --- JSON Feed ---------------------------------------------------------------------------------------------------

    private static FeedRead Json(string text, Uri address)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            var version = root.ValueKind == JsonValueKind.Object ? Str(root, "version") : null;
            if (version is null || !version.Contains("jsonfeed.org/version/", StringComparison.OrdinalIgnoreCase))
            {
                return new FeedRead.Refused("it is JSON, but not a JSON Feed (it has no jsonfeed.org version)");
            }

            var items = new List<FeedItem>();
            if (root.TryGetProperty("items", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
                {
                    items.Add(JsonItem(item, address, JsonAuthor(root)));
                }
            }

            return new FeedRead.Feed(new FeedData
            {
                Format = version.EndsWith("/1", StringComparison.Ordinal) ? "JSON Feed 1.0" : "JSON Feed " + version[(version.LastIndexOf('/') + 1)..],
                Podcast = items.Any(i => i.Enclosures.Any(e => FeedFiles.IsMedia(e))),
                Title = FeedText.Title(Str(root, "title")),
                Site = Absolute(Str(root, "home_page_url"), address),
                Description = Str(root, "description"),
                DescriptionIsText = true,
                Author = JsonAuthor(root),
                Language = Str(root, "language"),
                Image = Absolute(Str(root, "icon") ?? Str(root, "favicon"), address),
                Items = items,
            });
        }
        catch (JsonException ex)
        {
            return new FeedRead.Refused($"it is not valid JSON ({ex.Message})");
        }
    }

    private static FeedItem JsonItem(JsonElement item, Uri address, string? feedAuthor)
    {
        var html = Str(item, "content_html");
        var text = Str(item, "content_text") ?? Str(item, "summary");
        var link = Absolute(Str(item, "url"), address);
        var enclosures = new List<FeedEnclosure>();
        TimeSpan? duration = null;
        if (item.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in attachments.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object))
            {
                var size = a.TryGetProperty("size_in_bytes", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n.ToString(CultureInfo.InvariantCulture) : null;
                if (Enclosure(Str(a, "url"), Str(a, "mime_type"), size, address) is { } enclosure)
                {
                    enclosures.Add(enclosure);
                }

                if (duration is null && a.TryGetProperty("duration_in_seconds", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out var seconds))
                {
                    duration = Seconds(Math.Round(seconds));
                }
            }
        }

        var tags = item.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array
            ? t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => StringOf(x).Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [];
        var id = item.TryGetProperty("id", out var idElement) ? idElement.ValueKind switch
        {
            JsonValueKind.String => StringOf(idElement),
            JsonValueKind.Number => idElement.GetRawText(),
            _ => null,
        } : null;
        return new FeedItem
        {
            Id = id,
            Title = FeedText.Title(Str(item, "title")),
            Link = link,
            Published = FeedDates.Parse(Str(item, "date_published")),
            Updated = FeedDates.Parse(Str(item, "date_modified")),
            Author = JsonAuthor(item) ?? feedAuthor,
            Categories = tags,
            Body = html ?? text,
            BodyIsText = html is null,
            BaseUrl = link ?? address.AbsoluteUri,
            Enclosures = enclosures,
            Duration = duration,
        };
    }

    /// <summary>JSON Feed 1.1's <c>authors</c> (names joined), else 1.0's <c>author</c>.</summary>
    private static string? JsonAuthor(JsonElement element)
    {
        if (element.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
        {
            var names = authors.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object).Select(a => Str(a, "name")).OfType<string>().ToList();
            if (names.Count > 0)
            {
                return string.Join(", ", names);
            }
        }

        return element.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object ? Str(author, "name") : null;
    }

    private static string? Str(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && StringOf(value) is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    /// <summary>A JSON string's value; an escaped surrogate without its pair (<c>"\ud800"</c>), which the reader refuses, left out.</summary>
    private static string StringOf(JsonElement value)
    {
        try
        {
            return value.GetString() ?? "";
        }
        catch (InvalidOperationException)
        {
            using var mended = JsonDocument.Parse(WithoutLoneSurrogates(value.GetRawText()));
            return mended.RootElement.GetString() ?? "";
        }
    }

    /// <summary>A JSON string literal without its <c>\uXXXX</c> escapes of surrogates that have no pair.</summary>
    private static string WithoutLoneSurrogates(string raw)
    {
        static int Escaped(string s, int at)
            => at + 6 <= s.Length && s[at] == '\\' && s[at + 1] == 'u'
                && int.TryParse(s.AsSpan(at + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code) ? code : -1;

        var sb = new System.Text.StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\' || i + 1 >= raw.Length)
            {
                sb.Append(raw[i]);
                continue;
            }

            var code = Escaped(raw, i);
            if (code < 0)
            {
                sb.Append(raw, i, 2); // another escape, \\ among them: kept whole
                i++;
                continue;
            }

            if (char.IsHighSurrogate((char)code) && char.IsLowSurrogate((char)Math.Max(0, Escaped(raw, i + 6))))
            {
                sb.Append(raw, i, 12);
                i += 11;
            }
            else if (!char.IsSurrogate((char)code))
            {
                sb.Append(raw, i, 6);
                i += 5;
            }
            else
            {
                i += 5; // a surrogate alone: left out
            }
        }

        return sb.ToString();
    }

    // --- shared ------------------------------------------------------------------------------------------------------

    private static string? Text(XElement? element)
    {
        var value = element?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>An absolute http(s) address from what may be relative to <paramref name="against"/>; null for anything else.</summary>
    private static string? Absolute(string? value, Uri against)
        => !string.IsNullOrWhiteSpace(value) && Uri.TryCreate(against, value.Trim(), out var uri) && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;

    /// <summary>What a relative address in this element is resolved against: the xml:base attributes above it, resolved in turn, else <paramref name="fallback"/>.</summary>
    private static string BaseOf(XElement element, string fallback, Uri address)
    {
        var bases = element.AncestorsAndSelf().Select(e => e.Attribute(XNamespace.Xml + "base")?.Value).Where(b => !string.IsNullOrWhiteSpace(b)).Reverse().ToList();
        if (bases.Count == 0)
        {
            return fallback;
        }

        var at = address;
        foreach (var b in bases)
        {
            if (Uri.TryCreate(at, b!.Trim(), out var next) && next.Scheme is "http" or "https")
            {
                at = next;
            }
        }

        return at.AbsoluteUri;
    }

    private static FeedEnclosure? Enclosure(string? url, string? type, string? length, Uri against)
    {
        if (Absolute(url, against) is not { } absolute)
        {
            return null;
        }

        long? bytes = long.TryParse(length?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
        return new FeedEnclosure(absolute, string.IsNullOrWhiteSpace(type) ? null : type.Trim().ToLowerInvariant(), bytes);
    }

    private static int? Number(string? text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : null;

    /// <summary>itunes:duration: seconds, m:ss, h:mm:ss (a fraction of a second let go).</summary>
    internal static TimeSpan? Duration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Trim().Split(':');
        if (parts.Length > 3)
        {
            return null;
        }

        double seconds = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0)
            {
                return null;
            }

            seconds = seconds * 60 + n;
        }

        return Seconds(Math.Floor(seconds));
    }

    /// <summary>A duration of so many seconds, where that is more than none and no more than <see cref="LongestDuration"/>.</summary>
    private static TimeSpan? Seconds(double seconds)
        => double.IsFinite(seconds) && seconds > 0 && seconds <= LongestDuration.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
}
