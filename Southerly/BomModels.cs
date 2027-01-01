using System.Text.Json.Serialization;

namespace Southerly;

// The parts of BOM's JSON that Southerly reads; everything else is skipped while parsing.
// Daily, text and sun forecasts share one shape and fill in different fields, as do the 1- and 3-hourly ones.

internal sealed record PlaceSearch(Place[]? Candidates);

internal sealed record PlaceDetails(Place? Place);

/// <summary>A suburb or town, or one of the weather stations near it.</summary>
internal sealed record Place(
    string Id, string Name, string? State, Postcode? Postcode, string? Type, string? Timezone,
    Coordinate Coordinate, GridCells Gridcells, double? Distance, PlaceAreas? LocationHierarchy)
{
    [JsonIgnore] public GridCell Cell => Gridcells.Forecast;
    [JsonIgnore] public string Display => string.IsNullOrEmpty(State) ? Name : $"{Name}, {State}";
    [JsonIgnore] public string Title => string.IsNullOrEmpty(Postcode?.Name) ? Display : $"{Display} {Postcode.Name}";
}

internal sealed record Postcode(string? Name);

internal sealed record Coordinate(double Longitude, double Latitude);

internal sealed record GridCells(GridCell Forecast);

internal sealed record GridCell(int X, int Y);

internal sealed record PlaceAreas(Area[]? Region, Area? PrecisFcst, Area? FireDistrict, Area? PublicDistrict, Place? Nearest, Place[]? Nearby);

internal sealed record Area(string? Aac);

internal sealed record DailyForecast(DailyList? Fcst);

internal sealed record DailyList(Day[]? Daily);

internal sealed record Day(DateTimeOffset DateUtc, Atmosphere? Atm, Terrain? Terr, Sun? Astro);

internal sealed record HourlyForecast(HourlyDay[]? Fcst);

internal sealed record HourlyDay(
    [property: JsonPropertyName("1hourly")] Hour[]? Hours,
    [property: JsonPropertyName("3hourly")] Hour[]? Blocks);

/// <summary>One hour (TimeUtc) or one 3-hour block (StartTimeUtc to EndTimeUtc).</summary>
internal sealed record Hour(DateTimeOffset TimeUtc, DateTimeOffset StartTimeUtc, DateTimeOffset EndTimeUtc, Atmosphere? Atm);

internal sealed record Atmosphere(SurfaceAir? SurfAir);

internal sealed record SurfaceAir(
    double? TempMaxCel, double? TempMinCel, double? TempCel, double? TempApparentCel, double? HumRelativePercent,
    ForecastWind? Wind, ForecastRain? Precip, ForecastSky? Weather, Ultraviolet? Radiation);

internal sealed record ForecastWind(
    [property: JsonPropertyName("speed_10m_avg_mps")] double? Speed,
    [property: JsonPropertyName("dirn_10m_deg_t")] double? Degrees);

internal sealed record ForecastRain(
    [property: JsonPropertyName("any_probability_percent")] double? DayChance,
    [property: JsonPropertyName("precip_any_probability_percent")] double? BlockChance,
    [property: JsonPropertyName("exceeding_75percentchance_total_mm")] double? Low,
    [property: JsonPropertyName("exceeding_25percentchance_total_mm")] double? High);

internal sealed record ForecastSky(double? IconCode, string? PrecisText);

internal sealed record Ultraviolet(double? UvClearSkyMaxCode, DateTimeOffset? UvPeriodStart, DateTimeOffset? UvPeriodEnd);

internal sealed record Sun(DateTimeOffset? SunriseUtc, DateTimeOffset? SunsetUtc);

internal sealed record Terrain(Land? SurfLand);

internal sealed record Land(FireDanger? FireDanger);

internal sealed record FireDanger(FireRating? Rating);

internal sealed record FireRating(string? FireDistrictCode, string? PublicDistrictCode);

internal sealed record ObservationList(StationReading[]? ObsList);

internal sealed record StationReading(StationInfo? Stn, Observation? Obs);

internal sealed record StationInfo(StationIdentity? Identity);

internal sealed record StationIdentity(int BomStnNum);

internal sealed record Observation(DateTimeOffset DatetimeUtc, ObservedTemp? Temp, ObservedWind? Wind, ObservedRain? Precip);

internal sealed record ObservedTemp(
    [property: JsonPropertyName("dry_bulb_1min_cel")] double? Actual,
    [property: JsonPropertyName("apparent_1min_cel")] double? FeelsLike,
    [property: JsonPropertyName("rel_hum_percent")] double? Humidity);

internal sealed record ObservedWind(
    [property: JsonPropertyName("speed_10m_mps")] double? Speed,
    [property: JsonPropertyName("dirn_10m_ord")] string? Direction);

internal sealed record ObservedRain([property: JsonPropertyName("since_0900lct_total_mm")] double? Since9am);

internal sealed record WarningList(Warning[]? Warnings);

internal sealed record Warning(
    string Id, string? Type, string? Title, string? SubTitle, string? AreaStateCode,
    string[]? SeverityCode, string? IssueType, DateTimeOffset? ExpiresDatetimeUtc);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PlaceSearch))]
[JsonSerializable(typeof(PlaceDetails))]
[JsonSerializable(typeof(DailyForecast))]
[JsonSerializable(typeof(HourlyForecast))]
[JsonSerializable(typeof(ObservationList))]
[JsonSerializable(typeof(WarningList))]
internal sealed partial class BomJson : JsonSerializerContext;
