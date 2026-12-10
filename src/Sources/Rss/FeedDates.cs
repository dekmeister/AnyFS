using System.Globalization;
using System.Text.RegularExpressions;

namespace AnyFS.Sources.Rss;

/// <summary>
/// Dates as feeds write them (spec 7.14.8). RFC 822 as it is really written: with or without the weekday (one that does
/// not match is let be), two-digit years, seconds or none, a numeric offset with or without minutes or a colon, named
/// zones (UT, GMT, Z, the American ones and a few others), military letters (as UTC: RFC 2822 says their sign cannot be
/// trusted), a comment in parentheses, and no zone at all (UTC). ISO 8601 for Atom, dc:date and JSON Feed. The offset
/// written is kept: an item's name is by its day there. Null for what cannot be read.
/// </summary>
internal static partial class FeedDates
{
    private static readonly Dictionary<string, int> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UT"] = 0, ["UTC"] = 0, ["GMT"] = 0, ["Z"] = 0, ["WET"] = 0,
        ["EST"] = -5, ["EDT"] = -4, ["CST"] = -6, ["CDT"] = -5, ["MST"] = -7, ["MDT"] = -6, ["PST"] = -8, ["PDT"] = -7,
        ["AKST"] = -9, ["AKDT"] = -8, ["HST"] = -10,
        ["BST"] = 1, ["CET"] = 1, ["CEST"] = 2, ["EET"] = 2, ["EEST"] = 3, ["MSK"] = 3,
        ["JST"] = 9, ["KST"] = 9, ["AWST"] = 8, ["ACST"] = 9, ["AEST"] = 10, ["AEDT"] = 11, ["NZST"] = 12, ["NZDT"] = 13,
    };

    private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    public static DateTimeOffset? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = Comment().Replace(text, " ").Trim();
        return Rfc822(s) ?? Iso(s);
    }

    private static DateTimeOffset? Rfc822(string s)
    {
        var m = Rfc822Pattern().Match(s);
        if (!m.Success)
        {
            return null;
        }

        var day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
        var monthName = m.Groups["mon"].Value[..3].ToLowerInvariant();
        var month = Array.IndexOf(Months, monthName) + 1;
        if (month == 0)
        {
            return null;
        }

        var year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
        if (m.Groups["y"].Value.Length == 2)
        {
            year += year < 50 ? 2000 : 1900;
        }

        var hour = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minute = int.Parse(m.Groups["min"].Value, CultureInfo.InvariantCulture);
        var second = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) : 0;
        if (Offset(m.Groups["z"].Value.Trim()) is not { } offset)
        {
            return null;
        }

        try
        {
            // 24:00 is written for midnight now and then
            var extra = hour == 24 ? TimeSpan.FromDays(1) : TimeSpan.Zero;
            return new DateTimeOffset(year, month, day, hour % 24, minute, Math.Min(second, 59), offset) + extra;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>An offset as written after an RFC 822 time; zero for none; null for what is no offset.</summary>
    private static TimeSpan? Offset(string zone)
    {
        if (zone.Length == 0)
        {
            return TimeSpan.Zero;
        }

        if (Zones.TryGetValue(zone, out var hours))
        {
            return TimeSpan.FromHours(hours);
        }

        // military letters (RFC 2822: their sign cannot be trusted, so read as UTC)
        if (zone.Length == 1 && char.IsAsciiLetter(zone[0]))
        {
            return TimeSpan.Zero;
        }

        // GMT+2, UTC-0500
        var numeric = zone.StartsWith("GMT", StringComparison.OrdinalIgnoreCase) || zone.StartsWith("UTC", StringComparison.OrdinalIgnoreCase) ? zone[3..] : zone;
        var m = NumericOffset().Match(numeric);
        if (!m.Success)
        {
            return null;
        }

        var h = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
        var mm = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        if (h > 14 || mm > 59)
        {
            return null;
        }

        var span = new TimeSpan(h, mm, 0);
        return m.Groups["sign"].Value == "-" ? -span : span;
    }

    private static DateTimeOffset? Iso(string s)
        => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var date) ? date : null;

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex Comment();

    // [Weekday[,]] d Mon[.] yy[yy] h:mm[:ss] [zone]
    [GeneratedRegex(@"^(?:[A-Za-z]{2,9}\.?,?\s+)?(?<d>\d{1,2})[\s-]+(?<mon>[A-Za-z]{3,9})\.?[\s-]+(?<y>\d{4}|\d{2})\s+(?<h>\d{1,2}):(?<min>\d{2})(?::(?<s>\d{2})(?:\.\d+)?)?\s*(?<z>.*)$")]
    private static partial Regex Rfc822Pattern();

    [GeneratedRegex(@"^(?<sign>[+-])(?<h>\d{1,2})(?::?(?<m>\d{2}))?$")]
    private static partial Regex NumericOffset();
}
