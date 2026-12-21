# Reel DcOUTdiz3yZ public-apis, Beamforge use

Reel by onlytech.peter: public-apis/public-apis GitHub repo, thousands of free APIs categories weather, crypto/stock, movies, NASA, sports/news. Comment bait stripped, repo is public.

Beamforge use: discovery source only, never runtime dependency, never scrape list into product.
Curated candidates to evaluate: weather/climate for site context, geocoding/elevation for topography, sunrise/solar for PV orientation, currency/material price only if reliable source, AI provider free tiers already voting.
Gate each API: licence/terms, auth key requirement, rate limit, CORS/server only, uptime, data provenance, fallback when down, no paid card, no user data sent.
Keep provider registry in config with enabled flag, health check, quota counter in SQLite. n8n sidecar can poll weather/site APIs later, backend owns truth.
Reject: crypto/stock/movie/sports APIs, no Beamforge use. Reject any API requiring bundling keys in installer.
