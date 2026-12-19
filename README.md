# Beamforge by Jodiac

Local-first Windows application that reads architectural floor plans (image or PDF, one floor at a time) using a Gemini AI agent with **three-pass verification**, lets the user inspect, edit, and **approve exact coordinates** on an interactive plan overlay, generates one inspectable **Dynamo `.dyn`** graph per floor, and builds the model in **Autodesk Revit 2024** via `Beamforge.extension` (pyRevit).

Free and open source — **MIT Licence** for Beamforge's own code (`LICENSE`). Third-party components retain their own licences (pyRevit is GPL v3; Autodesk Revit family content is not relicensed by Beamforge).

## Architecture

- `src/Beamforge.Core` — `.env` loader, `winsqlite3.dll` SQLite + migrations, SHA-256 content-addressed `BlobStore`, 5-level parameter resolver (`global -> project -> floor -> type -> element`), 3-pass AI extraction + deterministic geometry validator, Dynamo `.dyn` generator, curated family manifest service, local PDF page renderer, and GitHub update checker.
- `src/Beamforge.Backend` — Loopback-only (`127.0.0.1`) ASP.NET Core HTTP service + localhost web UI (`wwwroot/`).
- `src/Beamforge.Desktop` — Single-instance Windows popup shell (`Beamforge.exe`) that manages the local backend lifecycle and focuses on launch from Windows or the Revit ribbon.
- `revit/Beamforge.extension` — pyRevit extension for Revit 2024 with ribbon tab/panel, loopback bridge requiring `BEAMFORGE_BRIDGE_TOKEN`, `IExternalEventHandler` queue, and group-by-group named transaction builder tagging every element `BF_ID`, `BF_Code`, and `BF_Floor`.
- `src/Beamforge.Installer` — Windows `.exe` setup/repair/uninstall tool (`BeamforgeSetup.exe`) that detects Revit 2024, verifies Revit is closed, handles pinned pyRevit & non-destructive config merging, caches SHA-256 curated families from `config/families.json`, initializes SQLite, and preserves user projects, database, blobs, and API keys on uninstall.
- `contracts/` — Shared JSON schemas (`extraction.schema.json`, `element.schema.json`, `parameter.schema.json`, `bridge-job.schema.json`).
- `config/` — `parameters.default.json` and curated `families.json` manifest.
- `migrations/` — Numbered SQLite migrations (`0001_init.sql`).

## Configuration

Copy `.env.example` to `.env` (never commit `.env`), or launch Beamforge and paste your Google AI Studio `GEMINI_API_KEY` in **Settings**. All endpoints, ports, paths, and secrets come strictly from `.env`.

## Build & Test

```powershell
dotnet build src\Beamforge.Backend\Beamforge.Backend.csproj
dotnet build src\Beamforge.Desktop\Beamforge.Desktop.csproj
dotnet build src\Beamforge.Installer\Beamforge.Installer.csproj
dotnet run --project tests\Beamforge.Tests\Beamforge.Tests.csproj
```

To build a Release package and optionally code-sign with `signtool.exe` (when `CODE_SIGN_CERT_PATH` is set in `.env`):

```powershell
.\scripts\build-release.ps1
```
