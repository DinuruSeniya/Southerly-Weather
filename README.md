# Southerly

A Windows 11 weather widget for Australians that uses the Bureau of Meteorology's own forecasts and observations instead of MSN Weather. When the nearest BOM weather station has weather like yours, the temperature, wind and rain you see are that station's latest reading; when it doesn't (it's up a hill or on the coast), they're BOM's hourly forecast for your place.

| Light | Dark |
| --- | --- |
| ![Southerly in light mode](Southerly/ProviderAssets/Weather_Screenshot.png) | ![Southerly in dark mode](Southerly/ProviderAssets/Weather_Screenshot_Dark.png) |

## Features

- Small, Medium and Large layouts that each use their space properly. Medium has Now, Hourly and Daily tabs.
- Current conditions from the nearest BOM station, with the station name and distance. When BOM forecasts the station's spot 1.5° or more warmer or cooler than yours, your place's hourly forecast is shown instead, with the station's reading alongside.
- Five-day and hourly forecasts, today's rain chance and amount, UV with sun protection times, and fire danger when BOM rates your district.
- BOM warnings shown on the widget. Severe warnings also raise a Windows notification while the widget is running.
- One place for every Southerly widget, on the Widgets board and the lock screen: change it on one and the rest follow. Untick **Use for all Southerly widgets** to give a widget its own.
- Night icons and backgrounds, light and dark themes, and an offline state that keeps the last good data.
- Find your place by suburb, state or postcode (`Burwood NSW`, `2134`), or use your location. Tap the footer to open the full forecast on bom.gov.au.

## Requirements

- Windows 11 26H2 (build 26300) or later
- ARM64 by default; x64 is available (see below)
- .NET 11 SDK to build

## Build and run

From the `Southerly` folder:

```powershell
dotnet build                      # ARM64 (default)
dotnet build -p:Platform=x64      # x64
```

Close the widget host first so the files aren't locked, then register the build as a loose package:

```powershell
Stop-Process -Name WidgetBoard, WidgetService, Southerly -Force -ErrorAction SilentlyContinue
Add-AppxPackage -Register bin\ARM64\Debug\net11.0-windows10.0.28000.0\win-arm64\AppxManifest.xml
```

Open the Widgets board (Win + W), choose **+**, and add **Southerly Weather**. Raise the version in `Package.appxmanifest` whenever you change the manifest, or Windows refuses to re-register it.

## How it works

Windows runs `Southerly.exe` as a widget provider ([Windows App SDK widgets](https://learn.microsoft.com/windows/apps/develop/widgets/widget-providers)). It fetches BOM data and sends an [Adaptive Card](Southerly/Templates/WeatherWidgetTemplate.json) to the Widgets board. `$host.widgetSize` in the template picks the layout.

| File | What it does |
| --- | --- |
| `Southerly/WeatherWidget.cs` | One widget: its place, tabs and edit state, background refreshes, notifications |
| `Southerly/Forecast.cs` | Fetches a place's weather and lays it out for the card |
| `Southerly/SharedPlace.cs` | The place shared by every widget, on the board and the lock screen |
| `Southerly/PlaceFinder.cs` | Search, Windows location, and places saved by version 2.0 or earlier |
| `Southerly/Bom.cs`, `BomModels.cs` | BOM's API: every request, with shared caching, and the JSON it returns |
| `Southerly/Card.cs` | The data the card can show, and its images |
| `Southerly/WidgetProvider.cs` | COM entry points the Widgets host calls |
| `Southerly/Templates/WeatherWidgetTemplate.json` | The card for all three sizes |
| `tools/make_images.py` | Generates logos, picker images, weather icons and backgrounds |
| `tools/backgrounds/` | Source photos for `make_images.py` |

To change the icons or backgrounds, edit `tools/make_images.py` and run `python tools/make_images.py` (needs Pillow and Windows 11's Segoe UI Variable).

## About the data

Southerly calls the API behind [bom.gov.au](https://www.bom.gov.au) (`api.bom.gov.au`), with the same request headers Chrome sends from that site. It replaced `api.weather.bom.gov.au`, which began refusing requests in December 2026. It is not a documented public API either: it can change or be closed without notice, and the Bureau hasn't said other apps may use it. Check the Bureau's [data services](https://www.bom.gov.au/resources/data-services) terms before distributing this beyond personal use.

Requests for a place run in parallel over one connection. Answers are kept for as long as BOM marks them fresh and shared between widgets, and after that Southerly asks only for what has changed. Widgets refresh every 10 minutes while the Widgets board is using them.

## Licence

MIT. See [LICENSE](LICENSE). The widget provider scaffolding started from Microsoft's Windows widget sample.
