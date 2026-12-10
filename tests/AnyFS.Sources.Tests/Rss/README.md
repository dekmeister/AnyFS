# The RSS source's fixtures

Hand-written feeds for the RSS and podcasts source's tests (spec 7.14.9). Each copies one fault seen in real feeds and
is named after it, so a failing test points at the cause; no real feed's text is in them. `{{base}}` in a feed is the
address of the fake server serving it (`FakeFeeds`); the parser's tests put `https://feeds.test` there.
`fixtures/.gitattributes` keeps their bytes as they are, line ends and all.

| Fixture | What it copies |
|---|---|
| `rss-plain.xml`, `rss-plain-v2.xml` | A plain RSS 2.0 blog, then the same feed a read later: an item gone, one edited and retitled, one new, the feed renamed |
| `rss-podcast.xml` | A podcast: iTunes tags, season and episode, the three ways a duration is written, a cover; enclosure lengths plausible but wrong, 0, 1 and missing; an item with two audio formats and a PDF; an episode the publisher no longer has |
| `rss-no-guids.xml` | Items known by their link alone, by nothing at all, and two with the same guid |
| `rss-sy-module.xml`, `rss-long-ttl.xml` | A feed that asks to be read twice a day (`sy:`), and one whose ttl is 69 days |
| `rss-dates.xml` | RFC 822 as feeds write it: no weekday, two-digit years, named zones, `GMT+2`, no zone, a comment, `+10`, a weekday that does not match, garbage, `dc:date`, a date in 2062 |
| `rss-names.xml` | Titles Windows refuses, a device name, 306 characters, emoji, titles alike but for case, the same title twice on a day, no title, no date, a trailing dot, a dot that is no extension |
| `atom-plain.xml` | Atom with html, xhtml and text constructs, `xml:base` at the feed and at an entry, an enclosure, an entry with only `updated` |
| `jsonfeed-1.0.json`, `jsonfeed-1.1.json` | JSON Feed 1.0 (`author`, a numeric id, text only) and 1.1 (`authors`, an attachment with size and duration) |
| `rss-bare-ampersand.xml`, `rss-html-entities.xml`, `rss-control-chars.xml`, `rss-bom-after-blank-lines.xml`, `rss-cut-off.xml` | XML a strict reader refuses: a bare `&`, HTML's entities (and one no one knows), control characters, a byte order mark after blank lines, a document that stops part way |
| `rss-utf8-served-as-latin1.xml`, `rss-1252-declared-utf8.xml`, `rss-utf16-bom.xml` | UTF-8 served with an ISO-8859-1 charset, Windows-1252 bytes declared UTF-8, UTF-16 with a byte order mark |
| `rss-double-encoded-titles.xml` | `&amp;amp;` and HTML in titles |
| `page-one-feed.html`, `page-two-feeds.html`, `page-bot-check.html` | A site's page given instead of its feed (linking to one feed, to two), and a bot check shaped as Anubis's (the Arch Wiki's `index.php` feed answered with one) |
| `rss-empty.xml`, `rdf.xml`, `rss-new-feed-url.xml` | A feed with no items, RSS 1.0 (not read yet), a podcast moved by `itunes:new-feed-url` |
| `opml-1.0.opml`, `opml-2.0-nested.opml`, `not-opml.xml` | Readers' exports: flat, nested two deep with a feed twice, `itpc:`, a relative and a `file:` address, an outline with no address; and a file that is no OPML |
| `tone.mp3` | Four seconds of 440 Hz with ID3 tags, for ffprobe to read through a mount (below) |

`tone.mp3` was made with:

```
ffmpeg -f lavfi -i "sine=frequency=440:duration=4" -ac 1 -ar 22050 -b:a 32k -id3v2_version 3 \
  -metadata title="Tone for tests" -metadata artist="AnyFS" -metadata album="The Example Show" tone.mp3
```
