# Public APIs research proper for Beamforge, 21 Dec 2026

Checked against provider docs 21 Dec 2026 (sources at bottom). This replaces the first quick pass, which missed three things that change the design: PVGIS now has a v6 API service, Nominatim's limit is per application summed over all users, and NASA POWER is a better free climate source for a commercial product than Open-Meteo's non-commercial tier.

Verdict: public-apis repo is a discovery index only, never a runtime dependency and never scraped into the product. Curate 5 providers below, all backend server-side, cached in SQLite, feature flag off by default, site-environment slice only, after the model-creation proof. The model build must succeed with every provider down or disabled. Document data always overrides API data; a conflict becomes a revision cloud / RFI, never a silent edit.

## Providers

### 1. NASA POWER — design climate (new, preferred for climate)
- Sustainable Buildings (SB) community: climatology and daily/hourly solar + meteorological data for any point, free, no API key.
- Endpoint shape: `GET https://power.larc.nasa.gov/api/temporal/climatology/point?parameters=T2M,ALLSKY_SFC_SW_DWN,WS10M,PRECTOTCORR&community=SB&longitude=<lon>&latitude=<lat>&format=JSON`
- Max 20 parameters per point request. Grid is coarse (about 0.5 degree meteorology, 1 degree radiation): it is climate context, not site measurement. Repeated identical requests can be blocked, so cache hard.
- Beamforge use: monthly temperature / solar / wind / rainfall normals in the site report and guide.md, passive-design hints (orientation, shading, ventilation) as suggestions only. Never structural loads, never code compliance.
- Cache: effectively permanent per rounded coordinate (2 decimal places) + parameter set; refresh at most yearly.

### 2. PVGIS (EU JRC) — solar / PV yield
- Public HTTP API, JSON/CSV, no key. Current service is PVGIS 6 (API page updated Oct 2026) with swagger docs; older versioned paths (v5_3 PVcalc/seriescalc, 30 calls/sec/IP, GET only, CORS blocked so server-side only) still exist. Agent must read the current swagger before coding and pin a versioned path in config, never the unversioned path.
- Radiation databases: PVGIS-SARAH3 covers Europe/Africa/Asia (so India is covered), PVGIS-ERA5 global fallback. Check dataset coverage for the site coordinates via the coverage endpoint before promising a result; no-data (e.g. offshore) returns an error, handle it as "no solar estimate", not a failure.
- JRC is also developing an MCP interface for PVGIS. Watch only: Beamforge agents stay typed-JSON, do not depend on an unfinished MCP service.
- Beamforge use: PV array orientation/tilt/yield estimate and horizon/TMY in the site-environment slice. Label "typical year estimate, not a guarantee", cite PVGIS/JRC in guide and sheets.
- Cache: permanent per rounded coordinate + tilt/aspect/peakpower/loss; parameters are part of the cache key.

### 3. Open-Meteo — prototype weather/elevation/geocoding only
- No key on free tier, but free tier is non-commercial only: 600/min, 5,000/hour, 10,000/day, 300,000/month, CC BY 4.0 attribution, no uptime guarantee. Commercial use needs a paid plan and the customer endpoint with a key. Historical/climate APIs sit on the higher paid plan, which is why NASA POWER wins for design climate.
- Elevation endpoint: `GET https://api.open-meteo.com/v1/elevation?latitude=<lat>&longitude=<lon>` (up to 100 coordinates). Data is Copernicus DEM GLO-90, 90 m grid, a surface model: heights include buildings and vegetation and come back in whole metres. Sanity check only. It can never set the project base point elevation, footing level, or topography; the document/survey wins.
- Weather forecast has almost no design value for Beamforge. Only plausible use: n8n sidecar site-weather alerts later. Do not build forecast UI into the panel.
- Geocoding is GeoNames-based and non-commercial on the free tier. Prototype only, same gate as Nominatim below.

### 4. Nominatim (OpenStreetMap) — geocoding, with a hard warning
- Public server policy: absolute max 1 request/sec for the whole application summed over all users (not per install), identifying User-Agent/Referer, visible OSM attribution, ODbL share-alike data, results must be cached, no autocomplete, no bulk/systematic queries, and the app must be able to switch provider without a software update.
- Consequence for a distributed desktop product: every install calling nominatim.openstreetmap.org counts against one shared budget and can get Beamforge blocked. So geocoding ships off by default, provider URL is config (self-hosted or commercial Nominatim later), one lookup per project, result cached in SQLite forever, never autocomplete-as-you-type.
- Preferred v1 flow: user enters latitude/longitude or confirms a pin manually; geocoding is a convenience that fills coordinates for user confirmation, never auto-accepted.

### 5. Open Topo Data — elevation cross-check
- Public API limits the first pass missed: max 100 locations/request, 1 call/sec, 1,000 calls/day, positioned for testing with no service guarantee. Server is MIT and self-hostable with Docker if volume ever matters.
- Endpoint shape: `GET https://api.opentopodata.org/v1/srtm30m?locations=<lat>,<lon>` (dataset in path: srtm30m/mapzen global about 30 m, aster30m, srtm90m; regional ned10m/eudem25m/nzdem8m do not apply to India).
- 30 m DEM is not a survey. Use only to cross-check Open-Meteo elevation and flag a big mismatch against document contours/base point as a revision cloud. Never write DEM height into levels, footings, or topography.

## Privacy and consent
- Site coordinates are client location data. No provider call until the user enables site context for that project and confirms the coordinates.
- Round coordinates to 2 decimal places (about 1 km) for climate/solar; exact coordinates only for elevation, only when enabled.
- Never send client PDFs, addresses, names, or project files to any provider. Address text goes only to the geocoder the user invoked, once.

## Implementation rules for the agent
- Provider registry in config: name, base URL, enabled flag, rate limit, cache TTL, attribution string. Switching or disabling a provider needs no code change (Nominatim policy requires this anyway).
- Backend only: panel and n8n never call providers directly. Backend owns cache, quota counter in SQLite, and truth; n8n may request a refresh through the backend job API later.
- Cache key includes provider, endpoint, rounded coordinates, and all result-changing parameters. Store raw response, fetched-at, provider, and attribution with the project.
- Failure mode is always "skip with a note in guide.md / revision cloud if it conflicts", never block approve/build, never retry in a loop. Respect 429/Retry-After, one retry max for transient 5xx.
- Attribution rendered wherever the data appears: panel site tab, guide.md, and any sheet that prints solar/climate figures.
- Tests mock HTTP with recorded fixtures; no live provider call in CI or in the GF+L2 proof.
- Phase gate: implement only in the site-environment slice after GF+L2 one-approve proof passes. No provider code in the structure path.

## Rejected
APILayer promoted APIs (weatherstack/ipstack/marketstack: key plus commercial upsell), crypto/stock/movie/sports APIs, IP geolocation (privacy, no use), any API requiring keys bundled in the installer, any "free" API whose terms forbid commercial use in the shipped product path (Open-Meteo free tier and public Nominatim are prototype/optional only, labelled as such in UI).

## Sources checked 21 Dec 2026
- Open-Meteo pricing/terms/elevation docs: https://open-meteo.com/en/pricing , https://open-meteo.com/en/terms , https://open-meteo.com/en/docs/elevation-api
- Nominatim usage policy: https://operations.osmfoundation.org/policies/nominatim/
- PVGIS 6 API: https://joint-research-centre.ec.europa.eu/photovoltaic-geographical-information-system-pvgis/using-pvgis-6/using-pvgis_en
- NASA POWER climatology/daily API docs: https://power.larc.nasa.gov/docs/services/api/temporal/climatology/ , https://power.larc.nasa.gov/docs/services/api/temporal/daily/
- Open Topo Data public API limits/datasets via https://www.opentopodata.org/api/ (limits: 100 locations, 1 call/sec, 1,000 calls/day)
- Discovery index: https://github.com/public-apis/public-apis
