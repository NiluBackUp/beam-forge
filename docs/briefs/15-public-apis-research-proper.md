# Public APIs research proper for Beamforge, 21 Dec 2026

Verdict: use public-apis as discovery index only. Curate 4 providers, backend server-side, cache in SQLite, attribution in guide/sheets, feature flag off by default, model build never depends on them.

1. Open-Meteo weather/elevation/geocoding: no key, free non-commercial only, 600/min 5000/hour 10000/day 300000/month, CC BY 4.0 attribution, no uptime guarantee. Commercial Beamforge use needs paid plan or user own key. Use prototype/site context only, label non-commercial.
2. Nominatim OpenStreetMap geocoding: no key, 1 req/sec public server, identifying User-Agent, attribution, no heavy use. Cache address result, never bulk.
3. Open Topo Data elevation: no key, HTTPS, no CORS so backend only. Elevation sanity check against PDF contours/base point, never override document.
4. PVGIS solar: EU JRC, free no registration/key, 30 calls/sec/IP, server-side proxy, PVcalc/seriescalc, horizon/TMY. Solar PV array orientation/yield estimate in site environment slice, cite source, typical year not guarantee.

Reject: APILayer promoted APIs weatherstack/ipstack/marketstack, key plus commercial upsell. Reject crypto/stock/movie/sports. Reject IP geolocation, privacy no use. Reject any API sending client PDF/address without user consent, round coordinates where possible.

Implementation: provider registry config, enabled flag, quota counter, cache TTL, health check, fallback skip with revision cloud note, n8n sidecar may poll later, backend owns truth. Tests mock HTTP, no live call in CI.
