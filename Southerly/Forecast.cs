using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Southerly;

/// <summary>Fetches a place's weather from BOM and lays it out for the card.</summary>
internal static partial class Forecast
{
    // The nearest station can have different weather, such as one on the coast. When BOM forecasts the station's
    // spot this much warmer or cooler than the place on average, "now" comes from the place's hourly forecast
    // instead. Like stations differ by under 1°, unlike ones by 2.5°+.
    private const double UnlikeStationDegrees = 1.5;
    // Without the station's forecast, fall back to distance.
    private const double EstimateBeyondMetres = 5000;
    private const int StationsToTry = 4;
    private static readonly TimeSpan OldestReading = TimeSpan.FromHours(1);

    // BOM icon code -> icon file in Assets/Icons (unlisted codes are "cloudy").
    private static readonly Dictionary<int, string> Icons = new()
    {
        [1] = "sunny", [2] = "clear", [3] = "partly", [4] = "cloudy", [6] = "haze", [8] = "shower", [9] = "wind",
        [10] = "fog", [11] = "shower", [12] = "rain", [13] = "dust", [14] = "frost", [15] = "snow", [16] = "storm",
        [17] = "shower", [18] = "rain", [19] = "wind",
    };

    // Icon -> background photo in Assets/Backgrounds (others use "cloudy").
    private static readonly Dictionary<string, string> Photos = new()
    {
        ["sunny"] = "sunny", ["partly"] = "partly_cloudy", ["clear"] = "night", ["partly_night"] = "night",
        ["shower"] = "rain", ["rain"] = "rain", ["storm"] = "storm", ["snow"] = "snow", ["frost"] = "snow", ["fog"] = "fog",
    };

    // BOM warning type -> its page on bom.gov.au, and whether it is always minor.
    private static readonly Dictionary<string, (string Page, bool Minor)> WarningTypes = new()
    {
        ["WST"] = ("severe-thunderstorm-warning", false), ["WSW"] = ("severe-weather-warning", false),
        ["WTC"] = ("tropical-cyclone-warning", false), ["WTW"] = ("tsunami-warning", false),
        ["WFW"] = ("fire-weather-warning", false), ["WHW"] = ("heatwave-warning", false),
        ["WFL"] = ("flood-warning", false), ["WFT"] = ("flood-watch", true), ["WCH"] = ("coastal-hazard-warning", false),
        ["WHS"] = ("hazardous-surf-warning", false), ["WMS"] = ("marine-wind-warning", true), ["WOW"] = ("ocean-wind-warning", true),
        ["WFR"] = ("frost-warning", true), ["WSG"] = ("sheep-graziers-warning", true), ["WRW"] = ("road-weather-alert", true),
        ["WBU"] = ("bushwalkers-weather-alert", true),
    };
    // Flood, marine and surf warnings are for particular rivers and coasts, so only the place's own count.
    private static readonly string[] LocalOnly = ["WFL", "WFT", "WMS", "WOW", "WHS", "WCH"];

    /// <summary>
    /// Everything about a place in two round trips: the place itself (remembered for the day), then the rest at
    /// once. The daily forecast is required; anything else BOM is slow with or failing at is left blank.
    /// </summary>
    public static async Task<Card> LoadAsync(string placeId, string suburb, CancellationToken cancel)
    {
        var place = await Bom.Details(placeId, cancel).ConfigureAwait(false);
        var areas = place.LocationHierarchy;
        var timezone = place.Timezone ?? "Australia/Sydney";
        var region = areas?.Region?.Select(r => r.Aac).FirstOrDefault(a => a is { Length: > 0 } && !a.StartsWith("AUS")) ?? "";
        string[] textAreas = [.. new[] { areas?.PrecisFcst?.Aac, areas?.FireDistrict?.Aac, areas?.PublicDistrict?.Aac }.OfType<string>().Where(a => a != "")];

        var dailyTask = Bom.Daily(place.Cell, timezone, cancel);
        var hourlyTask = Optional(Bom.Hourly(place.Cell, timezone, cancel), cancel);
        var blocksTask = Optional(Bom.ThreeHourly(place.Cell, timezone, cancel), cancel);
        var textsTask = textAreas.Length > 0 ? Optional(Bom.Texts(textAreas, timezone, cancel), cancel) : Task.FromResult<DailyForecast?>(null);
        var sunTask = Optional(Bom.SunTimes(place.Coordinate, cancel), cancel);
        var localTask = Optional(Bom.WarningsAt(place.Coordinate, cancel), cancel);
        var regionTask = region != "" ? Optional(Bom.WarningsIn(region, cancel), cancel) : Task.FromResult<WarningList?>(null);
        var stationTask = ReadStationAsync(place, timezone, cancel);

        var daily = (await dailyTask.ConfigureAwait(false)).Fcst?.Daily ?? [];
        var hours = Hours(await hourlyTask.ConfigureAwait(false));
        var blocks = (await blocksTask.ConfigureAwait(false))?.Fcst?.SelectMany(d => d.Blocks ?? []).ToArray() ?? [];
        var texts = (await textsTask.ConfigureAwait(false))?.Fcst?.Daily ?? [];
        var sun = (await sunTask.ConfigureAwait(false))?.Fcst?.Daily ?? [];
        var (station, reading, stationHours) = await stationTask.ConfigureAwait(false);

        // Times and day names are the place's, not the PC's.
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(timezone); }
        catch (TimeZoneNotFoundException) { zone = TimeZoneInfo.Local; }
        DateTime Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).DateTime;
        string Clock(DateTimeOffset? t, string format = "h:mmtt") => t is { } at ? Local(at).ToString(format, CultureInfo.InvariantCulture).ToLowerInvariant() : "";
        var now = DateTimeOffset.UtcNow;
        var today = Local(now).Date;

        bool IsNight(DateTimeOffset t) => sun.Length > 0 && !sun.Any(s => s.Astro is { SunriseUtc: { } rise, SunsetUtc: { } set } && rise <= t && t < set);
        SurfaceAir? Block(DateTimeOffset t) => blocks.FirstOrDefault(b => b.StartTimeUtc <= t && t < b.EndTimeUtc)?.Atm?.SurfAir;
        string Text(Day? day) => (texts.FirstOrDefault(t => t.DateUtc == day?.DateUtc)?.Atm?.SurfAir?.Weather?.PrecisText ?? "").TrimEnd('.');

        Day[] days = [.. daily.Where(d => Local(d.DateUtc).Date >= today)];
        if (days.Length == 0) throw new InvalidDataException("BOM sent no daily forecast");
        var first = days[0].Atm?.SurfAir;
        var upcoming = hours.Where(h => h.TimeUtc > now.AddHours(-1)).ToArray();
        var thisHour = upcoming.FirstOrDefault()?.Atm?.SurfAir;

        // BOM's forecast grid allows for hills and coast, so compare its forecast for the station's cell with the
        // place's. An unlike station's reading stays in the footer and the place's forecast for this hour is shown.
        var offset = station == null ? null : station.Cell == place.Cell ? 0 : MeanOffset(hours, stationHours);
        var unlike = station == null || (offset is { } o ? Math.Abs(o) >= UnlikeStationDegrees : station.Distance > EstimateBeyondMetres);
        var estimate = unlike && thisHour?.TempCel != null;
        if (reading == null && !estimate) throw new InvalidDataException("BOM sent neither a reading nor an hourly forecast");
        var stationName = Plain(station?.Name);
        var km = station?.Distance is { } m ? $" · {m / 1000:0.#} km" : "";

        var icon = IconFor(first?.Weather?.IconCode ?? Block(now)?.Weather?.IconCode, IsNight(now));
        var chance = Chance(first?.Precip?.DayChance);
        HourRow[] hourly = [.. upcoming.Take(8).Select(h => new HourRow(
            Clock(h.TimeUtc, "htt"),
            Images.Icon(IconFor(Block(h.TimeUtc)?.Weather?.IconCode, IsNight(h.TimeUtc))),
            Whole(h.Atm?.SurfAir?.TempCel),
            Chance(Block(h.TimeUtc)?.Precip?.BlockChance),
            Wind(h.Atm?.SurfAir?.Wind)))];
        // BOM's own page for the place the user picked; it redirects places/vic/scoresby/forecast/ to the current address.
        var parts = suburb.Split(',', 2, StringSplitOptions.TrimEntries);
        var slug = NotSlug().Replace(parts[0].ToLowerInvariant().Replace("'", "").Replace("’", ""), "-").Trim('-');   // O'Connor -> oconnor
        var bomUrl = parts.Length == 2 ? $"https://www.bom.gov.au/places/{parts[1].ToLowerInvariant()}/{slug}/forecast/" : "https://www.bom.gov.au/";

        return new Card
        {
            Suburb = suburb,
            IconUrl = Images.Icon(icon),
            Photo = Photos.GetValueOrDefault(icon, "cloudy"),
            Temperature = estimate ? Whole(thisHour?.TempCel) : Tenths(reading?.Temp?.Actual),
            FeelsLike = estimate ? Whole(thisHour?.TempApparentCel) : Tenths(reading?.Temp?.FeelsLike),
            Summary = Text(days[0]),
            TodayMax = Whole(first?.TempMaxCel),
            // BOM drops today's low once it has passed; tonight's belongs to tomorrow.
            TodayMin = Whole(first?.TempMinCel ?? days.ElementAtOrDefault(1)?.Atm?.SurfAir?.TempMinCel),
            TodayRain = chance,
            Notes = [.. Notes(days[0], texts.FirstOrDefault(t => t.DateUtc == days[0].DateUtc), chance, t => Clock(t)).Take(2)],
            Humidity = (estimate ? thisHour?.HumRelativePercent : reading?.Temp?.Humidity) is { } h ? $"{Whole(h)}%" : "",
            Rain = !estimate && reading?.Precip?.Since9am is { } r ? $"{Tenths(r)} mm" : "",
            Wind = estimate ? Wind(thisHour?.Wind) : Wind(reading?.Wind?.Speed, reading?.Wind?.Direction),
            Station = !estimate ? stationName + km : station == null ? "BOM estimate" : $"BOM estimate · {stationName} {Tenths(reading?.Temp?.Actual)}°{km}",
            ObservedAt = Clock(reading?.DatetimeUtc ?? now),
            BomUrl = bomUrl,
            DailyForecasts = [.. days.Take(5).Select(d => new DayRow(
                Local(d.DateUtc).Date == today ? "Today" : Local(d.DateUtc).ToString("ddd", CultureInfo.InvariantCulture),
                Images.Icon(IconFor(d.Atm?.SurfAir?.Weather?.IconCode, false)),
                Text(d),
                Whole(d.Atm?.SurfAir?.TempMaxCel),
                Whole(d.Atm?.SurfAir?.TempMinCel),
                Chance(d.Atm?.SurfAir?.Precip?.DayChance)))],
            HourlyForecasts = hourly,
            HourlyStrip = [.. hourly.Take(5)],
            Warnings = Warnings((await localTask.ConfigureAwait(false))?.Warnings ?? [], (await regionTask.ConfigureAwait(false))?.Warnings ?? [], region, bomUrl)
        };
    }

    private static async Task<T?> Optional<T>(Task<T> task, CancellationToken cancel) where T : class
    {
        try { return await task.ConfigureAwait(false); }
        catch (Exception ex) when (!cancel.IsCancellationRequested) { Console.WriteLine($"{typeof(T).Name}: {ex.Message}"); return null; }
    }

    private static Hour[] Hours(HourlyForecast? forecast) => forecast?.Fcst?.SelectMany(d => d.Hours ?? []).ToArray() ?? [];

    // ── Stations ──────────────────────────────────────────────────────────

    // The closest station with a recent temperature, and BOM's forecast for its spot if that isn't the place's own.
    private static async Task<(Place? Station, Observation? Reading, Hour[] Hours)> ReadStationAsync(Place place, string timezone, CancellationToken cancel)
    {
        Place[] stations = [.. new[] { place.LocationHierarchy?.Nearest }.Concat(place.LocationHierarchy?.Nearby ?? []).OfType<Place>()
            .Where(s => int.TryParse(s.Id, out _)).DistinctBy(s => s.Id).Take(StationsToTry)];
        if (stations.Length == 0) return (null, null, []);

        // BOM doesn't keep the order asked for.
        var readings = (await Optional(Bom.Observations(stations.Select(s => s.Id), cancel), cancel).ConfigureAwait(false))?.ObsList ?? [];
        foreach (var station in stations)
        {
            var reading = readings.FirstOrDefault(r => r.Stn?.Identity?.BomStnNum == int.Parse(station.Id))?.Obs;
            if (reading?.Temp?.Actual == null || DateTimeOffset.UtcNow - reading.DatetimeUtc > OldestReading) continue;
            var hours = station.Cell == place.Cell ? [] : Hours(await Optional(Bom.Hourly(station.Cell, timezone, cancel), cancel).ConfigureAwait(false));
            return (station, reading, hours);
        }
        return (null, null, []);
    }

    // How much warmer BOM forecasts the station's cell than the place's over the next day, or null if unknown.
    private static double? MeanOffset(Hour[] place, Hour[] station)
    {
        var there = station.DistinctBy(h => h.TimeUtc).ToDictionary(h => h.TimeUtc, h => h.Atm?.SurfAir?.TempCel);
        double[] diffs = [.. place.Take(24).Select(h => there.GetValueOrDefault(h.TimeUtc) - h.Atm?.SurfAir?.TempCel).OfType<double>()];
        return diffs.Length >= 6 ? diffs.Average() : null;
    }

    // ── Notes and warnings ────────────────────────────────────────────────

    // What matters most today, most important first. Medium shows one, Large two.
    private static IEnumerable<Note> Notes(Day day, Day? text, string chance, Func<DateTimeOffset?, string> clock)
    {
        var rating = text?.Terr?.SurfLand?.FireDanger?.Rating;
        var fire = rating?.FireDistrictCode ?? rating?.PublicDistrictCode ?? "";
        if (fire != "" && !fire.Equals("No Rating", StringComparison.OrdinalIgnoreCase))
            yield return new Note($"Fire danger: {fire}", fire.ToLowerInvariant() switch
            {
                "catastrophic" or "extreme" or "severe" => "attention",
                "high" or "very high" => "warning",
                _ => "good"
            });

        var uv = day.Atm?.SurfAir?.Radiation;
        if (uv?.UvClearSkyMaxCode is { } max && uv.UvPeriodEnd > DateTimeOffset.UtcNow)
        {
            var index = (int)Math.Round(max, MidpointRounding.AwayFromZero);
            var category = index switch { < 3 => "Low", < 6 => "Moderate", < 8 => "High", < 11 => "Very high", _ => "Extreme" };
            yield return new Note($"UV {index} {category}" + (index >= 3 ? $" · protect {clock(uv.UvPeriodStart)}–{clock(uv.UvPeriodEnd)}" : ""), "default");
        }

        if (chance != "")
        {
            var (low, high) = (Math.Floor(day.Atm?.SurfAir?.Precip?.Low ?? 0), Math.Round(day.Atm?.SurfAir?.Precip?.High ?? 0, MidpointRounding.AwayFromZero));
            yield return new Note($"{chance} chance of rain" + (high > 0 ? $" · {(low > 0 && low < high ? $"{low}–" : low > 0 ? "" : "up to ")}{high} mm" : ""), "default");
        }
    }

    // BOM's own page for a place also shows weather warnings elsewhere in the state, so those are added.
    // Severe first, then the place's own.
    private static WarningRow[] Warnings(Warning[] local, Warning[] regional, string region, string bomUrl)
    {
        var own = local.Select(w => w.Id).ToHashSet();
        // A state's list also has neighbours' warnings that reach over the border.
        var state = region.Split('_')[0];
        return [.. local.Concat(regional.Where(w => w.AreaStateCode == state && !LocalOnly.Contains(w.Type)))
            .Where(w => w.IssueType?.StartsWith("Cancel", StringComparison.OrdinalIgnoreCase) != true
                     && !(w.SeverityCode is { Length: > 0 } codes && codes.All(c => c == "CAN"))
                     && !(w.ExpiresDatetimeUtc < DateTimeOffset.UtcNow))
            .DistinctBy(w => w.Id)
            .Select(w => (Row: Row(w), Own: own.Contains(w.Id)))
            .OrderByDescending(x => x.Row.Major).ThenByDescending(x => x.Own)
            .Select(x => x.Row)];

        WarningRow Row(Warning w)
        {
            var type = WarningTypes.GetValueOrDefault(w.Type ?? "");
            var minorFlood = w.Type == "WFL" && w.SeverityCode?.All(c => c is "MIN" or "UNCL" or "CAN") == true;
            var (title, area) = (Plain(w.Title) is var t and not "" ? t : "Warning", Plain(w.SubTitle));
            return new WarningRow(
                area == "" ? title : AreaJoins().IsMatch(area) ? $"{title} {area}" : $"{title} for {area}",
                TrailingWarning().Replace(title, "") + (area == "" ? "" : $" · {area}"),   // the ⚠ already says "warning"
                !type.Minor && !minorFlood,
                type.Page != null ? $"https://www.bom.gov.au/warning/{type.Page}/{w.Id}" : bomUrl);
        }
    }

    // Some warnings' titles are HTML, and some station names have stray spaces.
    private static string Plain(string? html) => Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(html ?? "", " ")), " ").Trim().TrimEnd('.');

    // ── Formatting ────────────────────────────────────────────────────────

    private static string Whole(double? n) => n is { } v ? (Math.Round(v, MidpointRounding.AwayFromZero) + 0.0).ToString("0", CultureInfo.InvariantCulture) : "";

    private static string Tenths(double? n) => n is { } v ? v.ToString("0.#", CultureInfo.InvariantCulture) : "";

    // Chances under 5% are noise; leave them blank rather than showing "0%".
    private static string Chance(double? percent) => percent >= 5 ? $"{Whole(percent)}%" : "";

    private static string Wind(ForecastWind? wind) => Wind(wind?.Speed, wind?.Degrees is { } d
        ? new[] { "N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW" }[(int)Math.Round(d / 22.5) % 16] : null);

    private static string Wind(double? metresPerSecond, string? direction) =>
        metresPerSecond is not { } v ? "" : Whole(v * 3.6) is var kmh && kmh == "0" ? "Calm" : $"{kmh} km/h {direction}".Trim();

    private static string IconFor(double? code, bool night)
    {
        var name = Icons.GetValueOrDefault((int)(code ?? 0), "cloudy");
        return name switch { "sunny" or "clear" => night ? "clear" : "sunny", "partly" when night => "partly_night", _ => name };
    }

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NotSlug();
    [GeneratedRegex("<[^>]*>")] private static partial Regex Tags();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(" Warning$", RegexOptions.IgnoreCase)] private static partial Regex TrailingWarning();
    [GeneratedRegex("^(at|for|in|near) ", RegexOptions.IgnoreCase)] private static partial Regex AreaJoins();
}
