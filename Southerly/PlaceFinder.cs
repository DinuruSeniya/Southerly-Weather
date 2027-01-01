using System.Text.RegularExpressions;
using Windows.Devices.Geolocation;

namespace Southerly;

/// <summary>Turns what someone typed, where they are, or an old saved location into BOM places.</summary>
internal static partial class PlaceFinder
{
    private const int MaxMatches = 6;
    private const double SamePlaceKm = 10;
    private static readonly string[] States = ["VIC", "NSW", "QLD", "SA", "WA", "TAS", "NT", "ACT"];

    /// <summary>
    /// Finds "Burwood", "Burwood NSW", "Scoresby, VIC" or "2134". A trailing state or postcode is split off and
    /// used as a filter, and exact names win ("Burwood" gives Burwood VIC and NSW, not Burwood East).
    /// </summary>
    public static async Task<Place[]> SearchAsync(string query, CancellationToken cancel)
    {
        var words = query.Replace(',', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        string? state = null, postcode = null;
        for (; words.Count > 0; words.RemoveAt(words.Count - 1))
        {
            var w = words[^1];
            if (state == null && States.Contains(w, StringComparer.OrdinalIgnoreCase)) state = w.ToUpperInvariant();
            else if (postcode == null && w.Length == 4 && w.All(char.IsAsciiDigit)) postcode = w;
            else break;
        }

        var name = string.Join(' ', words);
        if (name == "" && postcode == null) return [];

        var found = (await Bom.Search(name == "" ? postcode! : $"{name} {state}".Trim(), cancel).ConfigureAwait(false))
            .Where(p => (state == null || state.Equals(p.State, StringComparison.OrdinalIgnoreCase))
                     && (postcode == null || p.Postcode?.Name == postcode))
            .ToArray();
        var exact = found.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return [.. (exact.Length > 0 ? exact : found).Take(MaxMatches)];
    }

    /// <summary>The place this PC is in, or nothing if Windows won't say or it isn't in Australia.</summary>
    public static async Task<Place[]> LocateAsync(CancellationToken cancel)
    {
        BasicGeoposition here;
        try
        {
            if (await Geolocator.RequestAccessAsync().AsTask(cancel).ConfigureAwait(false) != GeolocationAccessStatus.Allowed) return [];
            var fix = await new Geolocator { DesiredAccuracyInMeters = 5000 }
                .GetGeopositionAsync(TimeSpan.FromHours(1), TimeSpan.FromSeconds(10)).AsTask(cancel).ConfigureAwait(false);
            here = fix.Coordinate.Point.Position;
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            Console.WriteLine($"Location: {ex.Message}");
            return [];
        }
        return await Bom.Nearest(here.Latitude, here.Longitude, cancel).ConfigureAwait(false) is { } place ? [place] : [];
    }

    // ── Locations saved before BOM replaced its API ───────────────────────

    /// <summary>Southerly 2.0 and earlier saved a geohash; every Australian one starts with q or r, and no place id does.</summary>
    public static bool IsGeohash(string saved) => OldGeohash().IsMatch(saved);

    /// <summary>The place a geohash was saved for: the one with its name if that is close by, otherwise the closest.</summary>
    public static async Task<Place> FromGeohashAsync(string geohash, string suburb, CancellationToken cancel)
    {
        var (lat, lon) = Decode(geohash);
        double Km(Place p)
        {
            var (north, east) = ((p.Coordinate.Latitude - lat) * 111.2, (p.Coordinate.Longitude - lon) * 111.2 * Math.Cos(lat * Math.PI / 180));
            return Math.Sqrt(north * north + east * east);
        }
        return (await SearchAsync(suburb, cancel).ConfigureAwait(false)).Where(p => Km(p) < SamePlaceKm).MinBy(Km)
            ?? await Bom.Nearest(lat, lon, cancel).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No BOM place near {geohash}");
    }

    private static (double Lat, double Lon) Decode(string geohash)
    {
        double[] lat = [-90, 90], lon = [-180, 180];
        for (var bit = 0; bit < geohash.Length * 5; bit++)
        {
            var range = bit % 2 == 0 ? lon : lat;
            var upper = ("0123456789bcdefghjkmnpqrstuvwxyz".IndexOf(geohash[bit / 5]) >> (4 - bit % 5) & 1) == 1;
            range[upper ? 0 : 1] = (range[0] + range[1]) / 2;
        }
        return ((lat[0] + lat[1]) / 2, (lon[0] + lon[1]) / 2);
    }

    [GeneratedRegex("^[qr][0-9b-hjkmnp-z]{5,6}$")]
    private static partial Regex OldGeohash();
}
