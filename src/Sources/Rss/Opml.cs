using System.Text;
using System.Xml;
using System.Xml.Linq;
using AnyFS.Sdk;

namespace AnyFS.Sources.Rss;

/// <summary>
/// OPML, the list of feeds readers export (spec 7.14.1, 7.14.2): read to bring a reader's feeds into the settings, each in
/// a group named by the category outlines above it (nested ones joined into one name, so there is one level of groups);
/// written as feeds.opml, the source's own list, which reads back to the same lines.
/// </summary>
internal static class Opml
{
    /// <summary>The feeds an OPML lists, in its order, each once; a file that is no OPML throws <see cref="FormatException"/>.</summary>
    public static IReadOnlyList<FeedLine> Read(string text)
    {
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(new StringReader(FeedText.WithoutDeclaredEncoding(text.TrimStart('﻿', ' ', '\r', '\n', '\t'))),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true });
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new FormatException($"it is not well-formed XML ({ex.Message})", ex);
        }

        if (doc.Root is not { Name.LocalName: "opml" } root || root.Element("body") is not { } body)
        {
            throw new FormatException("it is not OPML (no <opml> with a <body>)");
        }

        var lines = new List<FeedLine>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Walk(body, [], lines, seen);
        return lines;
    }

    public static IReadOnlyList<FeedLine> ReadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Read(FeedText.Decode(bytes, null).Text);
    }

    private static void Walk(XElement parent, List<string> categories, List<FeedLine> lines, HashSet<string> seen)
    {
        foreach (var outline in parent.Elements("outline"))
        {
            var text = Attribute(outline, "text") ?? Attribute(outline, "title");
            if (Attribute(outline, "xmlUrl") is { } xmlUrl)
            {
                // a feed: an address that is no http(s) one (a relative one, a file:) is left out
                if (FeedLine.ParseAddress(xmlUrl) is { } address)
                {
                    var line = new FeedLine(address, categories.Count == 0 ? null : Part(string.Join(" - ", categories)), text is null ? null : Part(text));
                    if (line.Name is null && line.Group is not null)
                    {
                        // a group needs a name below it: the feed's host stands in until the feed is read
                        line = line with { Name = Part(address.Host) };
                    }

                    if (seen.Add(line.Key))
                    {
                        lines.Add(line);
                    }
                }

                continue;
            }

            // a category: its feeds below it
            var below = text is null ? categories : [.. categories, text];
            Walk(outline, below, lines, seen);
        }
    }

    /// <summary>A part of a feed's name as a line holds it: no '/' (the line's group separator), on one line.</summary>
    private static string Part(string text) => SafeNames.OneLine(text.Replace('/', '-'));

    private static string? Attribute(XElement element, string name)
        => element.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    /// <summary>One feed in feeds.opml: its group, the folder name it shows as, its title, its address and its site.</summary>
    public sealed record Entry(string? Group, string Text, string? Title, string XmlUrl, string? HtmlUrl);

    /// <summary>
    /// feeds.opml: OPML 2.0, UTF-8 without a byte order mark, each group a category outline holding its feeds. What XML
    /// forbids is left out of every value (a title in feeds.db from before titles were cleaned can still carry it), so one
    /// feed's title cannot make the file, and the listing that gives its size, fail.
    /// </summary>
    public static byte[] Write(string title, IReadOnlyList<Entry> entries)
    {
        var body = new XElement("body");
        var groups = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        title = FeedText.XmlSafe(title);
        foreach (var unsafeEntry in entries)
        {
            var entry = new Entry(
                unsafeEntry.Group is { } g ? FeedText.XmlSafe(g) : null,
                FeedText.XmlSafe(unsafeEntry.Text),
                unsafeEntry.Title is { } t ? FeedText.XmlSafe(t) : null,
                FeedText.XmlSafe(unsafeEntry.XmlUrl),
                unsafeEntry.HtmlUrl is { } h ? FeedText.XmlSafe(h) : null);
            var outline = new XElement("outline",
                new XAttribute("type", "rss"),
                new XAttribute("text", entry.Text),
                new XAttribute("title", entry.Title ?? entry.Text),
                new XAttribute("xmlUrl", entry.XmlUrl));
            if (entry.HtmlUrl is { } html)
            {
                outline.Add(new XAttribute("htmlUrl", html));
            }

            if (entry.Group is { } group)
            {
                if (!groups.TryGetValue(group, out var category))
                {
                    category = new XElement("outline", new XAttribute("text", group), new XAttribute("title", group));
                    groups[group] = category;
                    body.Add(category);
                }

                category.Add(outline);
            }
            else
            {
                body.Add(outline);
            }
        }

        var doc = new XDocument(new XElement("opml", new XAttribute("version", "2.0"), new XElement("head", new XElement("title", title)), body));
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true, NewLineChars = "\n" }))
        {
            doc.Save(writer);
        }

        return stream.ToArray();
    }
}
