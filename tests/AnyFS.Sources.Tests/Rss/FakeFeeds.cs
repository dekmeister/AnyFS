using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AnyFS.Sources.Tests.Rss;

/// <summary>
/// A feed server on 127.0.0.1 for the RSS source's tests (spec 7.14.9), an <see cref="HttpListener"/> as
/// <c>FakeSharePoint</c> is: it serves the fixtures (<c>{{base}}</c> in them its own address) and files of any bytes, with
/// what real servers do and fail to do on demand: validators and 304, ranges or none, redirects (chains, loops), 404,
/// 410, 429 with Retry-After, a host that never answers, a charset that is wrong, and an ad-inserting podcast host whose every new redirect leads to
/// another variant of another length behind a signed address that expires. It records every request.
/// </summary>
internal sealed class FakeFeeds : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, Resource> _resources = new(StringComparer.Ordinal);
    private int _variants;

    public FakeFeeds()
    {
        var port = FreePort();
        Base = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add($"{Base}/");
        _listener.Start();
        _ = ServeAsync();
    }

    /// <summary>The server's address, no slash at its end.</summary>
    public string Base { get; }

    /// <summary>Every request, in the order they came.</summary>
    public ConcurrentQueue<Seen> Requests { get; } = new();

    /// <summary>What it is asked for when the ad-inserting path is asked for its next variant: the variants' bytes, in turn.</summary>
    public List<byte[]> Variants { get; } = [];

    /// <summary>How long an ad variant's signed address lasts, from when the redirect gives it.</summary>
    public TimeSpan VariantLasts { get; set; } = TimeSpan.FromHours(6);

    /// <summary>The clock the signed addresses are made by (the source's, in the tests that move it).</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    public sealed record Seen(string Method, string Path, string? Range, string? IfNoneMatch, string? IfModifiedSince, string? UserAgent);

    public sealed class Resource
    {
        public byte[] Body { get; set; } = [];

        public string ContentType { get; set; } = "application/xml";

        public string? ETag { get; set; }

        public DateTimeOffset? LastModified { get; set; }

        public bool Ranges { get; set; } = true;

        public int Status { get; set; } = 200;

        public string? Location { get; set; }

        public int? RetryAfterSeconds { get; set; }

        public int? MaxAgeSeconds { get; set; }

        /// <summary>Each request to it redirects to the next ad variant (<see cref="Variants"/>).</summary>
        public bool AdInsertion { get; set; }

        /// <summary>It never answers: a request waits until the server stops (or the client gives up).</summary>
        public bool Hangs { get; set; }
    }

    /// <summary>The fixtures' folder in the test's output.</summary>
    public static string Fixtures => Path.Combine(AppContext.BaseDirectory, "fixtures", "rss");

    /// <summary>A fixture's bytes, <c>{{base}}</c> in it as <paramref name="baseUrl"/>.</summary>
    public static byte[] Fixture(string name, string baseUrl = "https://feeds.test")
    {
        var bytes = File.ReadAllBytes(Path.Combine(Fixtures, name));
        var marker = "{{base}}"u8.ToArray();
        if (bytes.AsSpan().IndexOf(marker) < 0)
        {
            return bytes;
        }

        return Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("{{base}}", baseUrl, StringComparison.Ordinal));
    }

    /// <summary>Serves a fixture at <c>/name</c> (or <paramref name="path"/>), with validators.</summary>
    public Resource Serve(string fixture, string? path = null, string contentType = "application/xml")
        => Put(path ?? "/" + fixture, Fixture(fixture, Base), contentType);

    public Resource Put(string path, byte[] body, string contentType = "application/octet-stream")
    {
        var resource = new Resource
        {
            Body = body,
            ContentType = contentType,
            ETag = $"\"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body))[..16]}\"",
            LastModified = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
        };
        _resources[path] = resource;
        return resource;
    }

    /// <summary>Changes what a path serves (and its validators with it).</summary>
    public void Change(string path, byte[] body)
    {
        var resource = _resources[path];
        resource.Body = body;
        resource.ETag = $"\"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body))[..16]}\"";
        resource.LastModified = resource.LastModified?.AddHours(1);
    }

    public Resource Redirect(string path, string to, int status = 302)
        => _resources[path] = new Resource { Status = status, Location = to.StartsWith('/') ? Base + to : to };

    public Resource Status(string path, int status, int? retryAfterSeconds = null)
        => _resources[path] = new Resource { Status = status, RetryAfterSeconds = retryAfterSeconds, Body = Encoding.UTF8.GetBytes($"status {status}"), ContentType = "text/plain" };

    public Resource this[string path] => _resources[path];

    /// <summary>How many requests were made of a path (the query left out).</summary>
    public int Count(string path) => Requests.Count(r => r.Path == path);

    /// <summary>Bytes that say where they are: byte i is (i * 7 + seed) mod 251.</summary>
    public static byte[] Bytes(int length, int seed = 0)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)((i * 7 + seed) % 251);
        }

        return bytes;
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => ServeOneAsync(context));
        }
    }

    private async Task ServeOneAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            var raw = request.RawUrl ?? "/";
            var path = raw.Split('?')[0];
            var range = request.Headers["Range"];
            Requests.Enqueue(new Seen(request.HttpMethod, path, range, request.Headers["If-None-Match"], request.Headers["If-Modified-Since"], request.Headers["User-Agent"]));

            if (path.StartsWith("/variant/", StringComparison.Ordinal))
            {
                await VariantAsync(response, path, raw, range).ConfigureAwait(false);
                return;
            }

            if (!_resources.TryGetValue(path, out var resource))
            {
                response.StatusCode = 404;
                response.Close();
                return;
            }

            if (resource.Hangs)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }

                response.Abort();
                return;
            }

            if (resource.AdInsertion)
            {
                var n = Interlocked.Increment(ref _variants) - 1;
                var expires = (Now() + VariantLasts).ToUnixTimeSeconds();
                response.StatusCode = 302;
                response.RedirectLocation = $"{Base}/variant/{n % Math.Max(1, Variants.Count)}?Expires={expires}&n={n}";
                response.Close();
                return;
            }

            if (resource.Status is 301 or 302 or 303 or 307 or 308)
            {
                response.StatusCode = resource.Status;
                response.RedirectLocation = resource.Location;
                response.Close();
                return;
            }

            if (resource.Status != 200)
            {
                response.StatusCode = resource.Status;
                if (resource.RetryAfterSeconds is { } retry)
                {
                    response.AddHeader("Retry-After", retry.ToString(CultureInfo.InvariantCulture));
                }

                await WriteAsync(response, resource.Body, resource.ContentType).ConfigureAwait(false);
                return;
            }

            if (resource.ETag is { } tag && request.Headers["If-None-Match"] == tag
                || resource.LastModified is { } modified && request.Headers["If-None-Match"] is null
                    && DateTimeOffset.TryParse(request.Headers["If-Modified-Since"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var since) && modified <= since)
            {
                response.StatusCode = 304;
                response.Close();
                return;
            }

            if (resource.ETag is { } etag)
            {
                response.AddHeader("ETag", etag);
            }

            if (resource.LastModified is { } lastModified)
            {
                response.AddHeader("Last-Modified", lastModified.ToString("r", CultureInfo.InvariantCulture));
            }

            if (resource.MaxAgeSeconds is { } maxAge)
            {
                response.AddHeader("Cache-Control", $"max-age={maxAge}");
            }

            await BodyAsync(response, resource.Body, resource.ContentType, resource.Ranges ? range : null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task VariantAsync(HttpListenerResponse response, string path, string raw, string? range)
    {
        var n = int.Parse(path["/variant/".Length..], CultureInfo.InvariantCulture);
        var query = raw.Contains('?') ? raw[(raw.IndexOf('?') + 1)..] : "";
        var expires = query.Split('&').Select(p => p.Split('=')).FirstOrDefault(p => p[0] == "Expires") is [_, var e] ? long.Parse(e, CultureInfo.InvariantCulture) : long.MaxValue;
        if (DateTimeOffset.FromUnixTimeSeconds(expires) < Now())
        {
            response.StatusCode = 403;
            response.Close();
            return;
        }

        await BodyAsync(response, Variants[n], "audio/mpeg", range).ConfigureAwait(false);
    }

    private static async Task BodyAsync(HttpListenerResponse response, byte[] body, string contentType, string? range)
    {
        response.AddHeader("Accept-Ranges", range is null ? "none" : "bytes");
        if (range is not null && range.StartsWith("bytes=", StringComparison.Ordinal))
        {
            var parts = range["bytes=".Length..].Split('-');
            var from = long.Parse(parts[0], CultureInfo.InvariantCulture);
            var to = parts.Length > 1 && parts[1].Length > 0 ? Math.Min(long.Parse(parts[1], CultureInfo.InvariantCulture), body.Length - 1) : body.Length - 1;
            if (from >= body.Length)
            {
                response.StatusCode = 416;
                response.AddHeader("Content-Range", $"bytes */{body.Length}");
                response.Close();
                return;
            }

            response.StatusCode = 206;
            response.AddHeader("Content-Range", $"bytes {from}-{to}/{body.Length}");
            await WriteAsync(response, body.AsMemory((int)from, (int)(to - from + 1)).ToArray(), contentType).ConfigureAwait(false);
            return;
        }

        response.StatusCode = 200;
        await WriteAsync(response, body, contentType).ConfigureAwait(false);
    }

    private static async Task WriteAsync(HttpListenerResponse response, byte[] body, string contentType)
    {
        response.ContentType = contentType;
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body).ConfigureAwait(false);
        response.Close();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Close();
        _stop.Dispose();
    }
}
