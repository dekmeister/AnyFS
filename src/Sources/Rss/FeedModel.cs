using System.Text.Json.Serialization;

namespace AnyFS.Sources.Rss;

/// <summary>A file an item carries (spec 7.14.6): RSS's enclosure, Atom's <c>rel="enclosure"</c> link, a JSON Feed attachment.</summary>
/// <param name="Length">The length the feed gives, where it gives one; not to be trusted (the size probe's is).</param>
internal sealed record FeedEnclosure(string Url, string? Type, long? Length);

/// <summary>One item of a feed as it was read, the same for all three formats; what the store keeps of it.</summary>
internal sealed record FeedItem
{
    /// <summary>The feed's own id for it (RSS guid, Atom id, JSON id), where it gives one.</summary>
    public string? Id { get; init; }

    public string? Title { get; init; }

    public string? Link { get; init; }

    /// <summary>When published, in the offset the feed wrote it in (the day its name is from).</summary>
    public DateTimeOffset? Published { get; init; }

    public DateTimeOffset? Updated { get; init; }

    public string? Author { get; init; }

    public List<string> Categories { get; init; } = [];

    /// <summary>The fullest body the item gives, HTML unless <see cref="BodyIsText"/>.</summary>
    public string? Body { get; init; }

    public bool BodyIsText { get; init; }

    /// <summary>What relative links in the body are resolved against (xml:base, else the item's link, else the feed's address).</summary>
    public string? BaseUrl { get; init; }

    public string? Comments { get; init; }

    public int? Season { get; init; }

    public int? Episode { get; init; }

    public TimeSpan? Duration { get; init; }

    public List<FeedEnclosure> Enclosures { get; init; } = [];

    /// <summary>What the store knows the item by: its id, else its link, else a hash of its title, first enclosure and date.</summary>
    [JsonIgnore]
    public string Key
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Id))
            {
                return "id:" + Id.Trim();
            }

            if (!string.IsNullOrWhiteSpace(Link))
            {
                return "link:" + Link.Trim();
            }

            var text = $"{Title}\n{Enclosures.FirstOrDefault()?.Url}\n{Published?.UtcTicks}";
            return "hash:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..32];
        }
    }

    /// <summary>The time it sorts by: updated, else published.</summary>
    [JsonIgnore]
    public DateTimeOffset? Changed => Updated ?? Published;
}

/// <summary>A feed as it was read: its own fields and its items, in the order the feed gives them.</summary>
internal sealed record FeedData
{
    /// <summary>"RSS 2.0", "Atom 1.0", "JSON Feed 1.1".</summary>
    public string Format { get; init; } = "";

    public bool Podcast { get; init; }

    public string? Title { get; init; }

    public string? Site { get; init; }

    public string? Description { get; init; }

    public bool DescriptionIsText { get; init; }

    public string? Author { get; init; }

    public string? Language { get; init; }

    public DateTimeOffset? Updated { get; init; }

    /// <summary>The cover's address: itunes:image, the channel's image, Atom's logo, JSON's icon.</summary>
    public string? Image { get; init; }

    /// <summary>The longest the feed asks to be left between reads (ttl, or the syndication module's period), where it asks.</summary>
    public TimeSpan? Asks { get; init; }

    /// <summary>What the feed asks for, as feed.md says it ("ttl", "update period").</summary>
    public string? AsksBy { get; init; }

    /// <summary>itunes:new-feed-url: where the publisher says the feed has moved.</summary>
    public string? NewFeedUrl { get; init; }

    [JsonIgnore]
    public List<FeedItem> Items { get; init; } = [];
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FeedItem))]
[JsonSerializable(typeof(FeedData))]
internal sealed partial class FeedJson : JsonSerializerContext;
