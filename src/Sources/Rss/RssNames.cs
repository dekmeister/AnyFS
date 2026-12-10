using System.Globalization;
using AnyFS.Sdk;

namespace AnyFS.Sources.Rss;

/// <summary>
/// The names a feed's things show as (spec 7.14.3), by the SDK's <see cref="SafeNames"/>: a feed's folder by its title, an
/// item by its day in the feed's own offset and its title (<c>2026-12-10 Episode title</c>, the stem its Markdown and its
/// files share), <c>undated …</c> where it gives no date. A title is cut at 100 characters with an ellipsis; a character
/// Windows refuses becomes an underscore.
/// </summary>
internal static class RssNames
{
    public const int MaxTitle = 100;

    /// <summary>The longest stretch of an untitled item's text that names it.</summary>
    public const int MaxUntitled = 60;

    public const string FeedMarkdown = "feed.md";
    public const string Cover = "folder.jpg";
    public const string Opml = "feeds.opml";
    public const string Untitled = "(untitled)";
    public const string Undated = "undated";

    /// <summary>A folder's name from a title or a name the settings give.</summary>
    public static string Folder(string name) => SafeNames.Safe(SafeNames.Title(name, MaxTitle), trim: true);

    /// <summary>The stem of an item's names, before any number that tells two apart.</summary>
    public static string Stem(FeedItem item)
    {
        var day = item.Published ?? item.Updated;
        var when = day is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Undated;
        return SafeNames.Safe($"{when} {SafeNames.Title(TitleOf(item), MaxTitle)}", trim: true);
    }

    /// <summary>An item's title; the first words of its text where it has none; "(untitled)" where it has neither.</summary>
    public static string TitleOf(FeedItem item)
    {
        if (item.Title is { Length: > 0 } title)
        {
            return title;
        }

        var text = item.Body is null ? "" : item.BodyIsText ? SafeNames.OneLine(item.Body) : FeedText.PlainText(item.Body);
        if (text.Length == 0)
        {
            return Untitled;
        }

        if (text.Length <= MaxUntitled)
        {
            return text;
        }

        // at a word's end where one comes late enough, else at the length
        var cut = SafeNames.Cut(text, MaxUntitled);
        var space = cut.LastIndexOf(' ');
        return (space > MaxUntitled / 2 ? cut[..space] : cut).TrimEnd() + "…";
    }

    /// <summary>A stem told apart from another: "stem (2)". Not <see cref="SafeNames.Numbered"/>, which would take "v1.2" for an extension.</summary>
    public static string Numbered(string stem, int n) => $"{stem} ({n})";

    /// <summary>The first of <c>stem</c>, <c>stem (2)</c>, … that is not in <paramref name="taken"/> (compared in either case), added to it.</summary>
    public static string Unique(string stem, HashSet<string> taken)
    {
        var name = stem;
        for (var n = 2; !taken.Add(name); n++)
        {
            name = Numbered(stem, n);
        }

        return name;
    }
}

/// <summary>
/// An item's enclosures as files (spec 7.14.6): the first audio or video one is the episode (<c>stem.mp3</c>); further audio
/// or video ones are the same episode in another format, named in the Markdown and not shown; any other is an attachment
/// (<c>stem - notes.pdf</c>).
/// </summary>
internal static class FeedFiles
{
    private static readonly Dictionary<string, string> ByType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/mpeg"] = ".mp3", ["audio/mp3"] = ".mp3", ["audio/mpeg3"] = ".mp3", ["audio/x-mpeg"] = ".mp3",
        ["audio/mp4"] = ".m4a", ["audio/x-m4a"] = ".m4a", ["audio/m4a"] = ".m4a", ["audio/aac"] = ".aac", ["audio/aacp"] = ".aac",
        ["audio/ogg"] = ".ogg", ["audio/vorbis"] = ".ogg", ["audio/opus"] = ".opus", ["audio/flac"] = ".flac", ["audio/x-flac"] = ".flac",
        ["audio/wav"] = ".wav", ["audio/x-wav"] = ".wav", ["audio/webm"] = ".weba",
        ["video/mp4"] = ".mp4", ["video/x-m4v"] = ".m4v", ["video/quicktime"] = ".mov", ["video/webm"] = ".webm", ["video/x-matroska"] = ".mkv",
        ["video/ogg"] = ".ogv", ["video/mpeg"] = ".mpg",
        ["application/pdf"] = ".pdf", ["image/jpeg"] = ".jpg", ["image/png"] = ".png", ["image/gif"] = ".gif", ["image/webp"] = ".webp",
        ["text/plain"] = ".txt", ["text/html"] = ".html", ["text/vtt"] = ".vtt", ["application/x-subrip"] = ".srt", ["application/srt"] = ".srt",
        ["application/json"] = ".json", ["application/zip"] = ".zip", ["application/epub+zip"] = ".epub",
    };

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".m4b", ".aac", ".ogg", ".oga", ".opus", ".flac", ".wav", ".weba",
        ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".ogv", ".mpg", ".mpeg", ".avi",
    };

    private static readonly HashSet<string> OtherExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".txt", ".html", ".vtt", ".srt", ".json", ".zip", ".epub", ".doc", ".docx",
    };

    /// <summary>Whether an enclosure is audio or video, by its type, else by its address's extension.</summary>
    public static bool IsMedia(FeedEnclosure enclosure)
        => enclosure.Type is { } type
            ? type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            : MediaExtensions.Contains(PathExtension(enclosure.Url));

    /// <summary>The episode, the other formats of it, and the attachments, each in the order the item gives them.</summary>
    public static (FeedEnclosure? Episode, IReadOnlyList<FeedEnclosure> AlsoAs, IReadOnlyList<FeedEnclosure> Attachments) Sort(IReadOnlyList<FeedEnclosure> enclosures)
    {
        var media = enclosures.Where(IsMedia).ToList();
        return (media.FirstOrDefault(), media.Skip(1).ToList(), enclosures.Where(e => !IsMedia(e)).ToList());
    }

    /// <summary>The extension a file of the enclosure gets: its address's where it is a known one, else its type's, else ".bin".</summary>
    public static string Extension(FeedEnclosure enclosure)
    {
        var fromPath = PathExtension(enclosure.Url);
        if (MediaExtensions.Contains(fromPath) || OtherExtensions.Contains(fromPath))
        {
            return fromPath.ToLowerInvariant();
        }

        var type = enclosure.Type?.Split(';')[0].Trim();
        return type is not null && ByType.TryGetValue(type, out var ext) ? ext : ".bin";
    }

    /// <summary>An attachment's own name: its address's last segment, an extension added where it has none known.</summary>
    public static string OwnName(FeedEnclosure enclosure)
    {
        var segment = Uri.TryCreate(enclosure.Url, UriKind.Absolute, out var uri) ? Uri.UnescapeDataString(uri.Segments.LastOrDefault()?.Trim('/') ?? "") : "";
        if (segment.Length == 0)
        {
            segment = "attachment";
        }

        var extension = Path.GetExtension(segment);
        if (!(MediaExtensions.Contains(extension) || OtherExtensions.Contains(extension)))
        {
            segment += Extension(enclosure);
        }

        return SafeNames.Safe(SafeNames.Title(segment, RssNames.MaxTitle), trim: true);
    }

    private static string PathExtension(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Path.GetExtension(uri.AbsolutePath) : "";
}
