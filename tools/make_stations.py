"""Generate Southerly's table of BOM weather station locations.

Usage (from the repo root):  python tools/make_stations.py
Writes Southerly/Assets/stations.csv (bom_id,lat,lon) for every open station with a WMO number,
which covers the stations behind the API's observations. The widget uses it to find each
station's forecast grid cell. Rerun now and then as BOM opens and closes stations.
"""

import os
import re
import urllib.request

URL = "https://www.bom.gov.au/climate/data/lists_by_element/stations.txt"
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "Southerly", "Assets", "stations.csv")

# " 086266 86    FERNY CREEK    2011      .. -37.8748  145.3497 GPS   VIC   512.9   513.4  94872"
#   site   dist  name           start    end   lat       lon     source sta height bar_ht wmo
ROW = re.compile(r"\s*(\d{6})\s+\S+\s+.+?\s+\d{4}\s+(\S+)\s+(-?\d+\.\d+)\s+(-?\d+\.\d+)\s+.*?\s+[A-Z]{2,3}\s+\S+\s+\S+\s+(\S+)\s*$")

text = urllib.request.urlopen(urllib.request.Request(URL, headers={"User-Agent": "Mozilla/5.0"}), timeout=60).read().decode("latin-1")
rows = [m for m in map(ROW.match, text.splitlines()) if m and m[2] == ".." and m[5].isdigit()]
if len(rows) < 500:
    raise SystemExit(f"Only {len(rows)} stations parsed; BOM's format may have changed.")

with open(OUT, "w", newline="\n") as f:
    f.writelines(f"{m[1]},{m[3]},{m[4]}\n" for m in rows)
print(f"Wrote {len(rows)} stations to {os.path.normpath(OUT)}")
