using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace AnyFS.Sources.Rss;

/// <summary>
/// A feed's bytes as text (spec 7.14.8): by its byte order mark, else what its XML declaration says, else the HTTP charset,
/// else UTF-8, with the two mends real feeds need: UTF-8 labelled Latin-1 (or not labelled) is read as UTF-8, and what is
/// labelled UTF-8 but is not is read as Windows-1252. Latin-1 labels are read as Windows-1252, as browsers read them.
/// Also the cleaning that XML refused once is given before it is tried again.
/// </summary>
internal static partial class FeedText
{
    static FeedText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>The text, and what it was read as (for the log).</summary>
    public static (string Text, string ReadAs) Decode(ReadOnlySpan<byte> bytes, string? httpCharset)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return (Utf8(bytes[3..]), "UTF-8 (byte order mark)");
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return (Encoding.Unicode.GetString(bytes[2..]), "UTF-16 (byte order mark)");
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return (Encoding.BigEndianUnicode.GetString(bytes[2..]), "UTF-16BE (byte order mark)");
        }

        var declared = Declared(bytes);
        var label = declared ?? (string.IsNullOrWhiteSpace(httpCharset) ? null : httpCharset.Trim().Trim('"'));
        var encoding = label is null ? null : Named(label);
        var validUtf8 = System.Text.Unicode.Utf8.IsValid(bytes);
        if (encoding is null || encoding.CodePage == Encoding.UTF8.CodePage)
        {
            return validUtf8 ? (Utf8(bytes), "UTF-8") : (Named("windows-1252")!.GetString(bytes), "Windows-1252 (not valid UTF-8)");
        }

        // the commonest fault: UTF-8 served as text/xml with a Latin-1 charset. Latin-1 text with any letter outside
        // ASCII is almost never valid UTF-8 by chance, so valid UTF-8 with such letters is UTF-8
        if (encoding.CodePage is 1252 or 28591 or 20127 && validUtf8 && HasNonAscii(bytes))
        {
            return (Utf8(bytes), $"UTF-8 (labelled {label})");
        }

        return (encoding.GetString(bytes), encoding.WebName);
    }

    private static string Utf8(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);

    private static bool HasNonAscii(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (b >= 0x80)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>An encoding by its label; Latin-1 and ASCII as Windows-1252 (what browsers do); null for a label not known.</summary>
    public static Encoding? Named(string label)
    {
        var name = label.Trim().ToLowerInvariant();
        if (name is "iso-8859-1" or "iso8859-1" or "latin1" or "latin-1" or "us-ascii" or "ascii" or "l1" or "cp1252")
        {
            name = "windows-1252";
        }

        if (name is "utf8")
        {
            name = "utf-8";
        }

        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The encoding an XML declaration at the start names, read as ASCII.</summary>
    private static string? Declared(ReadOnlySpan<byte> bytes)
    {
        var head = Encoding.ASCII.GetString(bytes[..Math.Min(bytes.Length, 400)]);
        var match = DeclarationEncoding().Match(head);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>The text without its XML declaration's encoding (the text is decoded already; a reader would argue with it).</summary>
    public static string WithoutDeclaredEncoding(string text) => DeclarationEncodingInText().Replace(text, "$1", 1);

    /// <summary>
    /// XML that was refused, mended as far as the usual faults go: anything before the first element or declaration (a
    /// byte order mark after blank lines, white space, a stray line), control characters XML forbids, a bare <c>&amp;</c>,
    /// and HTML's named entities, which XML does not know without a DTD that is never read.
    /// </summary>
    public static string Clean(string text)
    {
        var start = text.IndexOf('<');
        if (start > 0)
        {
            text = text[start..];
        }

        text = text.Replace("﻿", "");
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\t' or '\n' or '\r' || c >= ' ' && c != '￾' && c != '￿')
            {
                sb.Append(c);
            }
        }

        text = sb.ToString();
        text = Entity().Replace(text, m =>
        {
            var name = m.Groups[1].Value;
            if (name.Length == 0)
            {
                return "&amp;";
            }

            if (name is "amp" or "lt" or "gt" or "quot" or "apos" || name.StartsWith('#'))
            {
                return m.Value;
            }

            var decoded = WebUtility.HtmlDecode(m.Value);
            return decoded == m.Value ? "&amp;" + name + ";" : string.Concat(decoded.EnumerateRunes().Select(r => $"&#{r.Value};"));
        });
        return text;
    }

    /// <summary>
    /// A document cut off part way, closed after the last whole item where one came before the cut (null where none did):
    /// what was sent is read as far as it goes.
    /// </summary>
    public static string? CloseAfterLastItem(string text)
    {
        foreach (var (end, closers) in new[] { ("</item>", "</channel></rss>"), ("</entry>", "</feed>") })
        {
            var at = text.LastIndexOf(end, StringComparison.Ordinal);
            if (at > 0)
            {
                return text[..(at + end.Length)] + closers;
            }
        }

        return null;
    }

    /// <summary>A title as a name and a heading want it: tags taken out, entities decoded (also the doubled ones, <c>&amp;amp;</c>), on one line.</summary>
    public static string? Title(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (text.Contains('<'))
        {
            text = Tags().Replace(text, "");
        }

        // twice at most: a doubled entity is decoded twice, and anything else is the same the second time
        for (var i = 0; i < 2 && text.Contains('&'); i++)
        {
            text = WebUtility.HtmlDecode(text);
        }

        text = string.Join(' ', XmlSafe(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// Text without the characters XML 1.0 forbids (control characters but tab, line feed and carriage return; a surrogate
    /// without its pair; U+FFFE and U+FFFF), which a feed read leniently can carry and an XmlWriter refuses.
    /// </summary>
    public static string XmlSafe(string text)
    {
        var first = FirstUnsafe(text);
        if (first < 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        sb.Append(text, 0, first);
        for (var i = first; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                sb.Append(c).Append(text[++i]);
            }
            else if (XmlConvert.IsXmlChar(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static int FirstUnsafe(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (!XmlConvert.IsXmlChar(c))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The text of some HTML: tags out, entities decoded, on one line.</summary>
    public static string PlainText(string html) => string.Join(' ', WebUtility.HtmlDecode(Tags().Replace(html, " ")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex("""^\s*<\?xml[^>]*?encoding\s*=\s*["']([A-Za-z0-9._:-]+)["']""")]
    private static partial Regex DeclarationEncoding();

    [GeneratedRegex("""^(\s*<\?xml[^>]*?)\s+encoding\s*=\s*["'][^"']*["']""")]
    private static partial Regex DeclarationEncodingInText();

    // an ampersand and the entity's name or character reference after it, up to its semicolon; an ampersand that starts
    // no such thing matches with the group empty
    [GeneratedRegex("&(?:(#[0-9]{1,7}|#x[0-9A-Fa-f]{1,6}|[A-Za-z][A-Za-z0-9]{0,31});)?")]
    private static partial Regex Entity();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();
}
