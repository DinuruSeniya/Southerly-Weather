// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Security;
using System.Text.Json.Nodes;
using Microsoft.Windows.Widgets.Providers;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Southerly;

/// <summary>
/// One pinned Southerly widget: its place, tab and edit state, and the weather it shows. The host's calls
/// return straight away; anything that needs the network runs in the background and redraws when it is done.
/// </summary>
internal sealed class WeatherWidget
{
    private const string Sep = "|||";   // custom state is "suburb|||page|||place id|||shared" (or "own")

    // Stations report every ten minutes.
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private static readonly string Template =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "WeatherWidgetTemplate.json"));

    private readonly string _id;
    private readonly Lock _gate = new();     // guards everything below; never held while waiting for BOM
    private string _suburb = "", _place = "";
    private bool _own;                       // keeps its own place instead of SharedPlace
    private bool _forAll = true;             // whether the place being looked for is for every widget
    private int _page;                       // 0 now, 1 daily, 2 hourly
    private bool _editing;
    private string _query = "", _status = "", _editError = "";
    private Place[] _matches = [];
    private Card? _weather;                  // last good fetch for _place
    private DateTime _loadedAt;
    private Exception? _problem;             // why the latest fetch failed
    private CancellationTokenSource? _fetch, _lookup;   // the running fetch and place search, if any
    private Timer? _timer;
    private bool _deleted;

    public WeatherWidget(string id, string state)
    {
        _id = id;
        var p = state.Split(Sep);
        if (p.Length >= 3)
            (_suburb, _page, _place) = (p[0], int.TryParse(p[1], out var n) ? n : 0, p[2]);

        // Before places were shared (three parts), each widget had its own. The first one seen becomes the shared
        // place, and a widget showing somewhere else keeps it.
        var shared = SharedPlace.Current;
        if (shared.Id == "" && _place != "" && p is not [.., "own"]) SharedPlace.Choose(_suburb, _place);
        else if (_place == "" || p is [.., "shared"] || p.Length == 3 && _suburb == shared.Suburb) (_suburb, _place) = shared;
        else _own = true;
    }

    // ── Host callbacks ────────────────────────────────────────────────────

    public void Show()
    {
        lock (_gate) Push();
    }

    public void Activate()
    {
        lock (_gate)
        {
            Push();
            _timer ??= new Timer(_ => _ = RefreshAsync());
            var due = _weather == null || _problem != null ? TimeSpan.Zero : RefreshEvery - (DateTime.UtcNow - _loadedAt);
            Schedule(due > TimeSpan.Zero ? due : TimeSpan.Zero);
        }
    }

    public void Deactivate()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    public void Delete()
    {
        lock (_gate)
        {
            _deleted = true;
            _fetch?.Cancel();
            _lookup?.Cancel();
        }
        Deactivate();
    }

    /// <summary>Switches to the shared place after another widget changed it.</summary>
    public void Follow()
    {
        lock (_gate)
        {
            var (suburb, id) = SharedPlace.Current;
            // One that Windows hasn't woken since the change already has the new place, but not its weather.
            if (!_own && !_deleted && (id != _place || _weather == null && _fetch == null)) Show(suburb, id);
        }
    }

    // "Customize widget" in the ⋯ menu: the only way to change place on the small size.
    public void Customize()
    {
        lock (_gate) Edit();
    }

    public void OnAction(WidgetActionInvokedArgs args)
    {
        lock (_gate)
        {
            switch (args.Verb)
            {
                case "setLocation" when Input(args, "suburb") is var query and not "":
                    (_query, _forAll) = (query, ForAll(args));
                    _ = FindAsync("Searching…", $"No location matches \"{query}\". Try a suburb name or postcode.", cancel => PlaceFinder.SearchAsync(query, cancel));
                    break;
                case "useMyLocation":
                    _forAll = ForAll(args);
                    _ = FindAsync("Finding you…", "Couldn't find you. Check Windows location settings, or search for a suburb.", PlaceFinder.LocateAsync);
                    break;
                case "pickLocation" when _matches.FirstOrDefault(m => m.Id == Input(args, "pick")) is { } picked: Choose(picked); break;
                case "editLocation" or "backToSearch": Edit(); break;
                case "cancelEdit": EndEdit(); Push(); break;
                case "showNow" or "showDaily" or "showHourly":
                    _page = args.Verb switch { "showDaily" => 1, "showHourly" => 2, _ => 0 };
                    Push();
                    break;
            }
        }
    }

    private static string Input(WidgetActionInvokedArgs args, string name)
        => string.IsNullOrEmpty(args.Data) ? "" : JsonNode.Parse(args.Data)?[name]?.ToString().Trim() ?? "";

    // The small size has no room for the box, so there a widget stays shared or separate as it was.
    private bool ForAll(WidgetActionInvokedArgs args) => Input(args, "forAll") is var box and not "" ? box == "true" : !_own;

    // ── Location ──────────────────────────────────────────────────────────

    private void Edit()
    {
        var (query, forAll) = _matches.Length > 0 ? (_query, _forAll) : ("", !_own);   // Back keeps what was entered
        EndEdit();
        (_editing, _query, _forAll) = (true, query, forAll);
        Push();
    }

    private void EndEdit()
    {
        _lookup?.Cancel();
        (_lookup, _editing, _matches, _query, _status, _editError) = (null, false, [], "", "", "");
    }

    private void Choose(Place place)
    {
        (_own, _page) = (!_forAll, 0);
        Show(place.Display, place.Id);
        if (_forAll) SharedPlace.Choose(place.Display, place.Id);
    }

    private void Show(string suburb, string place)
    {
        EndEdit();
        _fetch?.Cancel();
        (_suburb, _place, _fetch, _weather, _problem) = (suburb, place, null, null, null);
        Push();
        _ = RefreshAsync();
    }

    private async Task FindAsync(string status, string notFound, Func<CancellationToken, Task<Place[]>> find)
    {
        var lookup = new CancellationTokenSource();
        lock (_gate)
        {
            _lookup?.Cancel();
            (_lookup, _editing, _matches, _status, _editError) = (lookup, true, [], status, "");
            Push();
        }

        Place[] found = [];
        var error = "";
        try
        {
            found = await find(lookup.Token).ConfigureAwait(false);
            if (found.Length == 0) error = notFound;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Search failed: {ex.Message}");
            error = Explain(ex);
        }

        lock (_gate)
        {
            if (_lookup != lookup) return;   // cancelled, or a newer search has taken over
            (_lookup, _status) = (null, "");
            if (found.Length == 1) { Choose(found[0]); return; }
            (_matches, _editError) = (found, error);
            Push();
        }
    }

    // ── Weather ───────────────────────────────────────────────────────────

    private async Task RefreshAsync()
    {
        var fetch = new CancellationTokenSource();
        string place, suburb;
        lock (_gate)
        {
            if (_place == "" || _fetch != null || _deleted) return;
            (_fetch, place, suburb) = (fetch, _place, _suburb);
        }

        Card? fresh = null;
        Exception? problem = null;
        try
        {
            if (PlaceFinder.IsGeohash(place))
            {
                var geohash = place;
                place = (await PlaceFinder.FromGeohashAsync(geohash, suburb, fetch.Token).ConfigureAwait(false)).Id;
                SharedPlace.Replace(geohash, suburb, place);
            }
            fresh = await Forecast.LoadAsync(place, suburb, fetch.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Keep showing the last good weather, marked as out of date.
            Console.WriteLine($"Fetch failed: {ex.Message}");
            problem = ex;
        }

        lock (_gate)
        {
            if (_fetch != fetch || _deleted) return;   // the place has changed since
            (_fetch, _place, _problem) = (null, place, problem);
            if (fresh != null)
            {
                WarnAboutNew(_weather, fresh);
                (_weather, _loadedAt) = (fresh, DateTime.UtcNow);
            }
            Schedule(problem == null ? RefreshEvery : RetryAfter);
            Push();
        }
    }

    private void Schedule(TimeSpan due) => _timer?.Change(due, Timeout.InfiniteTimeSpan);

    private static string Explain(Exception ex) => ex is BomRefusedException
        ? "The Bureau of Meteorology is refusing Southerly's requests. Check for an update."
        : "Could not reach the Bureau of Meteorology. Check your connection and try again.";

    // ── Pushing to the host ───────────────────────────────────────────────

    private void Push()
    {
        if (_deleted) return;
        try
        {
            WidgetManager.GetDefault().UpdateWidget(new WidgetUpdateRequestOptions(_id)
            {
                Template = Template,
                Data = Draw().ToJson(),
                CustomState = string.Join(Sep, _suburb, _page, _place, _own ? "own" : "shared")
            });
        }
        catch (Exception ex) { Console.WriteLine($"Update failed: {ex.Message}"); }
    }

    private Card Draw()
    {
        var light = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is not 0;
        var waiting = _place != "" && _weather == null && !_editing;

        return (_weather ?? new Card { Suburb = _suburb }) with
        {
            HasData = _place != "",
            Ready = _weather != null && !_editing,
            Loading = waiting && _problem == null,
            Page = _page,
            Editing = _editing,
            Query = _query != "" ? _query : _suburb,
            ForAll = _forAll ? "true" : "false",
            Status = _status,
            Error = _editing ? _editError : waiting && _problem != null ? Explain(_problem) : "",
            Matches = [.. _matches.Select(m => new Match(m.Title, m.Id))],
            BackgroundImageUrl = _weather == null ? "" : Images.Background(_weather.Photo, light),
            StationLine = _weather == null ? ""
                : _problem == null ? _weather.Station
                : $"⚠ {(_problem is BomRefusedException ? "BOM unavailable" : "Offline")} · updated {_weather.ObservedAt}"
        };
    }

    // Toast severe warnings that weren't in the previous fetch for this place.
    private static void WarnAboutNew(Card? previous, Card fresh)
    {
        if (previous == null) return;
        var known = previous.Warnings.Select(w => w.Title).ToHashSet();
        foreach (var w in fresh.Warnings.Where(w => w.Major && !known.Contains(w.Title)))
        {
            try
            {
                var xml = new XmlDocument();
                xml.LoadXml($"<toast><visual><binding template='ToastGeneric'><text>Bureau of Meteorology warning</text><text>{SecurityElement.Escape(w.Title)}</text></binding></visual></toast>");
                ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(xml));
            }
            catch (Exception ex) { Console.WriteLine($"Toast failed: {ex.Message}"); }
        }
    }
}
