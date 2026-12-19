using System.Net;
using System.Net.Http;

namespace PhotoConsolidator.Core;

/// <summary>A free map service that needs no account.</summary>
public sealed record TileSource(string Key, string Url, int MaxZoom, string Credit, string CreditUrl)
{
    public static readonly TileSource Streets = new("streets", "https://tile.openstreetmap.org/{z}/{x}/{y}.png", 19, "© OpenStreetMap contributors", "https://www.openstreetmap.org/copyright");
    /// <summary>Detailed for the United States only.</summary>
    public static readonly TileSource Aerial = new("aerial", "https://basemap.nationalmap.gov/arcgis/rest/services/USGSImageryOnly/MapServer/tile/{z}/{y}/{x}", 16, "USDA, USGS The National Map: Orthoimagery", "https://www.usgs.gov/programs/national-geospatial-program/national-map");
}

/// <summary>
/// Downloads the map pictures that are on screen and keeps them on disk. Follows the OpenStreetMap tile policy:
/// an identifying user agent, the server's own expiry times, conditional requests, and never fetching anything not being looked at.
/// </summary>
public sealed class TileStore : IDisposable
{
    readonly string _folder;
    readonly long _limit;
    readonly HttpClient _http;
    readonly SemaphoreSlim _lanes = new(4);

    public TileStore(string folder, HttpMessageHandler? handler = null, long limit = 200_000_000)
    {
        (_folder, _limit) = (folder, limit);
        _http = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(8) }) { Timeout = TimeSpan.FromSeconds(20), DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DesktopPhotoMap/1.0 (personal use)");
    }

    /// <summary>The picture; empty when the service has none for this spot; null when it could not be reached.</summary>
    public async Task<byte[]?> Get(TileSource s, int z, int x, int y, CancellationToken ct = default)
    {
        var file = Path.Combine(_folder, s.Key, $"{z}", $"{x}", $"{y}.tile");
        var tag = file + ".etag";
        byte[]? old = null;
        try
        {
            // The file's modified time holds the moment it expires.
            if (File.Exists(file))
            {
                old = await File.ReadAllBytesAsync(file, ct);
                if (File.GetLastWriteTimeUtc(file) > DateTime.UtcNow) return old;
            }
            await _lanes.WaitAsync(ct);
            try
            {
                using var ask = new HttpRequestMessage(HttpMethod.Get, s.Url.Replace("{z}", $"{z}").Replace("{x}", $"{x}").Replace("{y}", $"{y}"));
                if (old is not null && File.Exists(tag)) ask.Headers.TryAddWithoutValidation("If-None-Match", await File.ReadAllTextAsync(tag, ct));
                using var answer = await _http.SendAsync(ask, ct);
                var expires = DateTime.UtcNow + (answer.Headers.CacheControl?.MaxAge is { } age && age > TimeSpan.Zero ? age : TimeSpan.FromDays(7));
                if (answer.StatusCode == HttpStatusCode.NotModified && old is not null) { File.SetLastWriteTimeUtc(file, expires); return old; }
                if (answer.StatusCode == HttpStatusCode.NotFound) return [];
                if (!answer.IsSuccessStatusCode || answer.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) != true || answer.Content.Headers.ContentLength > 4_000_000) return old;
                var bytes = await answer.Content.ReadAsByteArrayAsync(ct);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    var temp = file + "." + Guid.NewGuid().ToString("N")[..8];
                    await File.WriteAllBytesAsync(temp, bytes, ct);
                    File.Move(temp, file, true);
                    File.SetLastWriteTimeUtc(file, expires);
                    if (answer.Headers.ETag is { } e) await File.WriteAllTextAsync(tag, e.ToString(), ct); else File.Delete(tag);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // shown anyway, only not remembered
                return bytes;
            }
            finally { _lanes.Release(); }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException && !ct.IsCancellationRequested) { return old; }
    }

    /// <summary>Keeps the cache under its limit; what expires first goes first.</summary>
    public void Trim()
    {
        if (!Directory.Exists(_folder)) return;
        try
        {
            var files = new DirectoryInfo(_folder).GetFiles("*", SearchOption.AllDirectories);
            long total = files.Sum(f => f.Length);
            if (total <= _limit) return;
            foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc)) { if (total <= _limit * 4 / 5) break; total -= f.Length; f.Delete(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => _http.Dispose();
}
