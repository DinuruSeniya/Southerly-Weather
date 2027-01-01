using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Southerly;

/// <summary>BOM answered, but turned the request away instead of serving data.</summary>
internal sealed class BomRefusedException(HttpStatusCode status) : Exception($"BOM refused the request ({(int)status})");

/// <summary>
/// The API behind bom.gov.au. Every request goes through <see cref="Get"/>, which shares answers between
/// widgets, keeps them for as long as BOM says they are good for, and then asks only whether they changed.
/// </summary>
internal static class Bom
{
    private const string Api = "https://api.bom.gov.au/apikey/v1";

    // What Chrome on Windows sends from bom.gov.au. When raising the version, copy sec-ch-ua from a real
    // Chrome: the order and the made-up third brand change with each release.
    private static readonly (string Name, string Value)[] Headers =
    [
        ("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/160.0.0.0 Safari/537.36"),
        ("sec-ch-ua", "\"Chromium\";v=\"160\", \"Google Chrome\";v=\"160\", \"Not)A;Brand\";v=\"99\""),
        ("sec-ch-ua-mobile", "?0"),
        ("sec-ch-ua-platform", "\"Windows\""),
        ("Accept", "*/*"),
        ("Accept-Language", "en-AU,en;q=0.9"),
        ("Origin", "https://www.bom.gov.au"),
        ("Referer", "https://www.bom.gov.au/"),
        ("Sec-Fetch-Site", "same-site"),
        ("Sec-Fetch-Mode", "cors"),
        ("Sec-Fetch-Dest", "empty"),
    ];

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(1);

    private sealed record Answer(object Value, string? ETag, DateTimeOffset FreshUntil);

    private static readonly HttpClient Http = CreateClient();
    private static readonly ConcurrentDictionary<string, Answer> Answers = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<object>>> InFlight = new();

    // ── Endpoints ─────────────────────────────────────────────────────────

    /// <summary>Places matching a name or postcode, best first.</summary>
    public static async Task<Place[]> Search(string text, CancellationToken cancel)
    {
        try
        {
            var found = await Get($"/locations/places/autocomplete?name={Uri.EscapeDataString(text)}&limit=20&website-sort=true&include-states=true",
                BomJson.Default.PlaceSearch, cancel).ConfigureAwait(false);
            return [.. (found.Candidates ?? []).Where(p => p.Type == "place")];
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return []; }   // no matches
    }

    /// <summary>The place closest to a point, or null outside Australia.</summary>
    public static async Task<Place?> Nearest(double latitude, double longitude, CancellationToken cancel)
    {
        var point = string.Create(CultureInfo.InvariantCulture, $"{longitude:0.000},{latitude:0.000}");
        try
        {
            return (await Get($"/locations/places/search?coordinate=%22{point}%22&filter=type:place,nearby_type:bom_stn&radius=100000&website-sort=true",
                BomJson.Default.PlaceDetails, cancel).ConfigureAwait(false)).Place;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    /// <summary>A place with its time zone, forecast cell, districts and the stations within 100 km and 300 m of its height.</summary>
    public static async Task<Place> Details(string placeId, CancellationToken cancel) =>
        (await Get($"/locations/places/details/place/{Uri.EscapeDataString(placeId)}?filter=nearby_type:bom_stn,elevation:300,capability:SENSOR_TEMPERATURE_DB,match_coastal_status:true&radius=100000&nearby_limit=10",
            BomJson.Default.PlaceDetails, cancel).ConfigureAwait(false)).Place ?? throw new JsonException($"No details for {placeId}");

    public static Task<DailyForecast> Daily(GridCell cell, string timezone, CancellationToken cancel) =>
        Get($"/forecasts/daily/{cell.X}/{cell.Y}?timezone={Uri.EscapeDataString(timezone)}", BomJson.Default.DailyForecast, cancel);

    /// <summary>Temperature, wind and humidity for each hour.</summary>
    public static Task<HourlyForecast> Hourly(GridCell cell, string timezone, CancellationToken cancel) =>
        Get($"/forecasts/1hourly/{cell.X}/{cell.Y}?timezone={Uri.EscapeDataString(timezone)}", BomJson.Default.HourlyForecast, cancel);

    /// <summary>Icon and rain chance for each 3-hour block.</summary>
    public static Task<HourlyForecast> ThreeHourly(GridCell cell, string timezone, CancellationToken cancel) =>
        Get($"/forecasts/3hourly/{cell.X}/{cell.Y}?timezone={Uri.EscapeDataString(timezone)}", BomJson.Default.HourlyForecast, cancel);

    /// <summary>Each day's short text and fire danger for the given areas.</summary>
    public static Task<DailyForecast> Texts(IEnumerable<string> areas, string timezone, CancellationToken cancel) =>
        Get($"/forecasts/texts?{string.Join('&', areas.Select(a => $"aac={a}"))}&timezone={Uri.EscapeDataString(timezone)}", BomJson.Default.DailyForecast, cancel);

    public static Task<DailyForecast> SunTimes(Coordinate at, CancellationToken cancel) =>
        Get(string.Create(CultureInfo.InvariantCulture, $"/forecasts/astro/{at.Longitude}/{at.Latitude}"), BomJson.Default.DailyForecast, cancel);

    public static Task<ObservationList> Observations(IEnumerable<string> stationIds, CancellationToken cancel) =>
        Get($"/observations/latest-list/atm/surf_air?{string.Join('&', stationIds.Select(id => $"bom_stn_num={id}"))}&include_qc_results=false",
            BomJson.Default.ObservationList, cancel);

    /// <summary>Warnings covering a point. BOM's site asks with two decimals, cut rather than rounded.</summary>
    public static Task<WarningList> WarningsAt(Coordinate at, CancellationToken cancel) =>
        Get(string.Create(CultureInfo.InvariantCulture,
            $"/warnings/list?area_type=coordinate&area_code={Math.Truncate(at.Longitude * 100) / 100:0.00},{Math.Truncate(at.Latitude * 100) / 100:0.00}"),
            BomJson.Default.WarningList, cancel);

    /// <summary>Warnings touching an area such as VIC_FA001 (all of Victoria).</summary>
    public static Task<WarningList> WarningsIn(string area, CancellationToken cancel) =>
        Get($"/warnings/list?area_type=aac&area_code={area}", BomJson.Default.WarningList, cancel);

    // ── Requests ──────────────────────────────────────────────────────────

    private static async Task<T> Get<T>(string path, JsonTypeInfo<T> type, CancellationToken cancel) where T : class
    {
        if (Answers.TryGetValue(path, out var known) && known.FreshUntil > DateTimeOffset.UtcNow) return (T)known.Value;

        // Callers asking for the same thing share one request, so one of them giving up must not cancel it.
        var request = InFlight.GetOrAdd(path, p => new(() => Download(p, type)));
        return (T)await request.Value.WaitAsync(cancel).ConfigureAwait(false);
    }

    private static async Task<object> Download<T>(string path, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            using var timeout = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, Api + path)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            Answers.TryGetValue(path, out var old);
            if (old?.ETag is { } tag) request.Headers.TryAddWithoutValidation("If-None-Match", tag);

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var freshUntil = DateTimeOffset.UtcNow + (response.Headers.CacheControl?.MaxAge ?? DefaultMaxAge);
            if (response.StatusCode == HttpStatusCode.NotModified && old != null)
            {
                Answers[path] = old with { FreshUntil = freshUntil };
                return old.Value;
            }

            // The API's own errors are JSON; a web page means the block in front of it answered.
            if (response.StatusCode == HttpStatusCode.Forbidden || response.Content.Headers.ContentType?.MediaType == "text/html")
                throw new BomRefusedException(response.StatusCode);
            response.EnsureSuccessStatusCode();

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var value = await JsonSerializer.DeserializeAsync(body, type, timeout.Token).ConfigureAwait(false)
                        ?? throw new JsonException($"Empty answer from {path}");
            Answers[path] = new Answer(value, response.Headers.ETag?.ToString(), freshUntil);
            return value;
        }
        finally { InFlight.TryRemove(path, out _); }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15)   // picks up DNS changes
        })
        { Timeout = Timeout.InfiniteTimeSpan };                   // Download sets its own, covering the body too
        foreach (var (name, value) in Headers) client.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
        return client;
    }
}
