using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using AnyFS.Sdk;

namespace AnyFS.Sources.Rss;

/// <summary>An answer after its redirects: the response, where it came from in the end, and how it got there.</summary>
internal sealed record Followed(HttpResponseMessage Response, Uri Final, bool Permanent, bool Downgraded) : IDisposable
{
    public void Dispose() => Response.Dispose();
}

/// <summary>How a feed's read went (spec 7.14.7, 7.14.8).</summary>
internal abstract record Fetched
{
    /// <summary>304, or a body the same as the last one.</summary>
    public sealed record Unchanged(string? ETag, string? LastModified, TimeSpan? MaxAge, Uri Final, bool Permanent, bool Downgraded) : Fetched;

    public sealed record Read(FeedRead What, string Hash, string? ETag, string? LastModified, TimeSpan? MaxAge, Uri Final, bool Permanent, bool Downgraded) : Fetched;

    /// <summary>410: the publisher says the feed is gone for good.</summary>
    public sealed record Gone : Fetched;

    public sealed record Failed(string Problem, TimeSpan? RetryAfter) : Fetched;
}

/// <summary>What the size probe found (spec 7.14.6).</summary>
internal sealed record Probed(long? Length, bool Dead, bool RangeIgnored, string? Problem);

/// <summary>
/// The source's requests (spec 7.14.7): one client, its redirects followed here rather than by the handler, so a permanent
/// move can be told from a temporary one and an enclosure's last address kept; the Operations tab told of every exchange;
/// the User-Agent naming AnyFS and nothing of the person. Work in the background (reads of feeds, size probes) goes at most
/// so many at once, two to a host (feeds and size probes each within their own limits); a person's reads of an episode wait for neither.
/// </summary>
internal sealed class RssHttp : IDisposable
{
    public const int MostRedirects = 10;
    public const long MostFeedBytes = 50L * 1024 * 1024;
    public static readonly TimeSpan HeadersWithin = TimeSpan.FromSeconds(30);
    public const int PerHost = 2;

    private readonly HttpClient _client;
    private readonly Pool _feeds;
    private readonly Pool _probes;

    public RssHttp(HttpMessageHandler? inner, IUpstreamWatcher? watcher, int atATime)
    {
        inner ??= new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            UseCookies = false,
        };
        _client = new HttpClient(UpstreamRequestsHandler.Around(inner, watcher), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _feeds = new Pool(atATime);
        _probes = new Pool(atATime);
    }

    /// <summary>What background work is for: reading feeds, or asking files' lengths. Each has its own limits, so neither waits on the other.</summary>
    public enum Lane
    {
        Feeds,
        Probes,
    }

    /// <summary>A lane's limits: so many at once, two to a host.</summary>
    private sealed class Pool(int atATime) : IDisposable
    {
        public SemaphoreSlim All { get; } = new(atATime, atATime);

        public ConcurrentDictionary<string, SemaphoreSlim> Hosts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Dispose()
        {
            All.Dispose();
            foreach (var host in Hosts.Values)
            {
                host.Dispose();
            }
        }
    }

    /// <summary>The User-Agent: AnyFS, its version and where to read of it; nothing of the person or the machine.</summary>
    public static string UserAgent { get; } = $"AnyFS/{typeof(RssHttp).Assembly.GetName().Version?.ToString(3) ?? "0"} (+https://github.com/fiddyschmitt/AnyFS)";

    /// <summary>
    /// Background work on a host: within the source's limit, and two to a host, for its lane. Size probes have their own
    /// lane, so a host that is slow to answer them, or a long list of them, never holds up a feed's read.
    /// </summary>
    public async Task<T> InBackgroundAsync<T>(Uri address, Func<Task<T>> work, CancellationToken ct, Lane lane = Lane.Feeds)
    {
        var pool = lane == Lane.Probes ? _probes : _feeds;
        var host = pool.Hosts.GetOrAdd(address.Host, _ => new SemaphoreSlim(PerHost, PerHost));
        await pool.All.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await host.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                host.Release();
            }
        }
        finally
        {
            pool.All.Release();
        }
    }

    /// <summary>
    /// A GET of <paramref name="address"/> and its redirects (at most ten; a loop or more is an <see cref="HttpRequestException"/>),
    /// each request made by <paramref name="prepare"/> too. Permanent only where every hop was (301, 308); downgraded where
    /// any hop went from https to http.
    /// </summary>
    public async Task<Followed> GetAsync(Uri address, Action<HttpRequestMessage>? prepare, CancellationToken ct)
    {
        var at = address;
        var permanent = true;
        var downgraded = false;
        var moved = false;
        var seen = new HashSet<string>(StringComparer.Ordinal) { at.AbsoluteUri };
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, at);
            prepare?.Invoke(request);
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headers.CancelAfter(HeadersWithin);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException($"{at.Host} sent no answer within {HeadersWithin.TotalSeconds:0} seconds");
            }

            var status = (int)response.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
            {
                return new Followed(response, at, moved && permanent, downgraded);
            }

            response.Dispose();
            if (hop >= MostRedirects)
            {
                throw new HttpRequestException($"more than {MostRedirects} redirects, from {address}");
            }

            var next = location.IsAbsoluteUri ? location : new Uri(at, location);
            if (next.Scheme is not ("http" or "https"))
            {
                throw new HttpRequestException($"a redirect to {next.Scheme}:, which is not followed");
            }

            if (!seen.Add(next.AbsoluteUri))
            {
                throw new HttpRequestException($"the redirects from {address} go round in a loop");
            }

            moved = true;
            permanent &= status is 301 or 308;
            downgraded |= at.Scheme == "https" && next.Scheme == "http";
            at = next;
        }
    }

    /// <summary>A feed's read, with the validators of the last one (spec 7.14.7): unchanged, read, gone, or failed and why.</summary>
    public async Task<Fetched> FetchFeedAsync(Uri address, string? etag, string? lastModified, string? lastHash, CancellationToken ct)
    {
        try
        {
            using var followed = await GetAsync(address, request =>
            {
                request.Headers.Accept.ParseAdd("application/rss+xml, application/atom+xml, application/feed+json, application/xml;q=0.9, text/xml;q=0.9, */*;q=0.8");
                if (etag is not null)
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                }

                if (lastModified is not null)
                {
                    request.Headers.TryAddWithoutValidation("If-Modified-Since", lastModified);
                }
            }, ct).ConfigureAwait(false);
            var response = followed.Response;
            var status = (int)response.StatusCode;
            var maxAge = response.Headers.CacheControl?.MaxAge;
            if (status == 304)
            {
                return new Fetched.Unchanged(etag, lastModified, maxAge, followed.Final, followed.Permanent, followed.Downgraded);
            }

            if (status == 410)
            {
                return new Fetched.Gone();
            }

            if (status is 429 or 503)
            {
                return new Fetched.Failed($"HTTP {status} ({(status == 429 ? "too many requests" : "unavailable for now")})", RetryAfter(response));
            }

            if (!response.IsSuccessStatusCode)
            {
                return new Fetched.Failed($"HTTP {status}{(response.ReasonPhrase is { Length: > 0 } reason ? $" ({reason})" : "")}", null);
            }

            var bytes = await ReadCappedAsync(response, MostFeedBytes, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                return new Fetched.Failed($"the feed is larger than {MostFeedBytes / (1024 * 1024)} MB, so it was not read", null);
            }

            var newTag = response.Headers.ETag?.ToString();
            var newModified = response.Content.Headers.LastModified?.ToString("r", CultureInfo.InvariantCulture);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            if (hash == lastHash)
            {
                return new Fetched.Unchanged(newTag, newModified, maxAge, followed.Final, followed.Permanent, followed.Downgraded);
            }

            var read = FeedParser.Parse(bytes, response.Content.Headers.ContentType?.MediaType, response.Content.Headers.ContentType?.CharSet, followed.Final);
            return new Fetched.Read(read, hash, newTag, newModified, maxAge, followed.Final, followed.Permanent, followed.Downgraded);
        }
        catch (HttpRequestException ex)
        {
            return new Fetched.Failed(Plain(ex), null);
        }
        catch (InvalidDataException ex)
        {
            // gzip, deflate or brotli that will not decompress
            return new Fetched.Failed($"the answer could not be decompressed ({ex.Message})", null);
        }
        catch (IOException ex)
        {
            return new Fetched.Failed($"the answer broke off ({ex.Message})", null);
        }
    }

    /// <summary>
    /// An enclosure's length from a request for its first byte (spec 7.14.6), its redirects followed: <c>Content-Range</c>'s
    /// total, or where the range was ignored the whole answer's length (its body not read). Not found or gone: dead.
    /// </summary>
    public async Task<(Probed Probed, Uri? Final)> ProbeAsync(Uri address, CancellationToken ct)
    {
        try
        {
            using var followed = await GetAsync(address, request => request.Headers.Range = new RangeHeaderValue(0, 0), ct).ConfigureAwait(false);
            var response = followed.Response;
            var status = (int)response.StatusCode;
            if (status is 404 or 410)
            {
                return (new Probed(null, true, false, $"HTTP {status}"), null);
            }

            if (status == 206 && response.Content.Headers.ContentRange?.Length is { } total)
            {
                return (new Probed(total, false, false, null), followed.Final);
            }

            if (status == 200 && response.Content.Headers.ContentLength is { } whole)
            {
                return (new Probed(whole, false, true, null), followed.Final);
            }

            return (new Probed(null, false, false, $"HTTP {status}, no length"), null);
        }
        catch (HttpRequestException ex)
        {
            return (new Probed(null, false, false, Plain(ex)), null);
        }
    }

    /// <summary>A ranged GET of an enclosure from <paramref name="offset"/> on (to its end), its redirects followed.</summary>
    public Task<Followed> RangeAsync(Uri address, long offset, CancellationToken ct)
        => GetAsync(address, request => request.Headers.Range = new RangeHeaderValue(offset, null), ct);

    /// <summary>A whole GET (a cover, a spooled enclosure).</summary>
    public Task<Followed> WholeAsync(Uri address, CancellationToken ct) => GetAsync(address, null, ct);

    private static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, long cap, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > cap)
        {
            return null;
        }

        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + n > cap)
            {
                return null;
            }

            buffer.Write(chunk, 0, n);
        }

        return buffer.ToArray();
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
        => response.Headers.RetryAfter is { } retry ? retry.Delta ?? (retry.Date is { } date ? date - DateTimeOffset.UtcNow : null) : null;

    /// <summary>What a failed request says, plainly: its message, the socket's or TLS's beneath where that says more.</summary>
    private static string Plain(HttpRequestException ex)
        => ex.InnerException is { } inner && inner.Message.Length > 0 && !ex.Message.Contains(inner.Message, StringComparison.Ordinal) ? $"{ex.Message} ({inner.Message})" : ex.Message;

    /// <summary>
    /// How long an address a redirect led to may be used again: until its <c>Expires=</c> (a signed address's, as seconds
    /// since 1970) where it has one in the future, else an hour.
    /// </summary>
    public static DateTimeOffset UsableUntil(Uri final, DateTimeOffset now)
    {
        foreach (var pair in final.Query.TrimStart('?').Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq].Equals("Expires", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(pair[(eq + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            {
                var at = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds, 0, 253_402_300_799));
                // a minute's margin, so a read does not start on an address about to lapse
                return at - TimeSpan.FromMinutes(1) > now ? at - TimeSpan.FromMinutes(1) : now;
            }
        }

        return now + TimeSpan.FromHours(1);
    }

    public void Dispose()
    {
        _client.Dispose();
        _feeds.Dispose();
        _probes.Dispose();
    }
}
