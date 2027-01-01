using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Southerly;

/// <summary>
/// Everything WeatherWidgetTemplate.json can show. <see cref="Forecast"/> fills in the weather, and the
/// widget adds its own state to a copy each time it is drawn.
/// </summary>
internal sealed record Card
{
    // Weather
    public string Suburb { get; init; } = "";
    public string IconUrl { get; init; } = "";
    public string Temperature { get; init; } = "";
    public string FeelsLike { get; init; } = "";
    public string Summary { get; init; } = "";
    public string TodayMax { get; init; } = "";
    public string TodayMin { get; init; } = "";
    public string TodayRain { get; init; } = "";
    public Note[] Notes { get; init; } = [];
    public string Humidity { get; init; } = "";
    public string Rain { get; init; } = "";
    public string Wind { get; init; } = "";
    public string BomUrl { get; init; } = "";
    public DayRow[] DailyForecasts { get; init; } = [];
    public HourRow[] HourlyForecasts { get; init; } = [];
    public HourRow[] HourlyStrip { get; init; } = [];
    public WarningRow[] Warnings { get; init; } = [];
    public bool HasWarnings => Warnings.Length > 0;
    [JsonIgnore] public string Photo { get; init; } = "";
    [JsonIgnore] public string Station { get; init; } = "";
    [JsonIgnore] public string ObservedAt { get; init; } = "";

    // Widget
    public bool HasData { get; init; }      // a place has been chosen
    public bool Ready { get; init; }        // its weather is showing
    public bool Loading { get; init; }      // its weather is on the way
    public int Page { get; init; }
    public bool Editing { get; init; }
    public string Query { get; init; } = "";
    public string ForAll { get; init; } = "true";   // text, as Input.Toggle expects
    public string Status { get; init; } = "";
    public string Error { get; init; } = "";
    public Match[] Matches { get; init; } = [];
    public bool HasMatches => Matches.Length > 0;
    public string BackgroundImageUrl { get; init; } = "";
    public string StationLine { get; init; } = "";

    public string ToJson() => JsonSerializer.Serialize(this, CardJson.Compact.Card);
}

internal sealed record Note(string Text, string Color);

internal sealed record DayRow(string DayLabel, string IconUrl, string Desc, string MaxTemp, string MinTemp, string RainChance);

internal sealed record HourRow(string TimeLabel, string IconUrl, string Temp, string RainChance, string Wind);

internal sealed record WarningRow(string Title, string Label, bool Major, string Url);

internal sealed record Match(string Title, string Value);

[JsonSerializable(typeof(Card))]
internal sealed partial class CardJson : JsonSerializerContext
{
    // Relaxed escaping keeps the inline images small: by default every "+" in them becomes six characters.
    public static readonly CardJson Compact = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}

/// <summary>Images as data URIs: the Widgets host can't read this package's files.</summary>
internal static class Images
{
    private static readonly string AssetDir = Path.Combine(AppContext.BaseDirectory, "Assets");
    private static readonly ConcurrentDictionary<string, string> Uris = new();

    public static string Icon(string name) => Uris.GetOrAdd($"Icons/{name}.png", Load);

    public static string Background(string photo, bool light) => Uris.GetOrAdd($"Backgrounds/{photo}_{(light ? "light" : "dark")}.jpg", Load);

    private static string Load(string file)
    {
        try { return $"data:image/{(file.EndsWith(".png") ? "png" : "jpeg")};base64,{Convert.ToBase64String(File.ReadAllBytes(Path.Combine(AssetDir, file)))}"; }
        catch (Exception ex) { Console.WriteLine($"Missing asset {file}: {ex.Message}"); return ""; }
    }
}
