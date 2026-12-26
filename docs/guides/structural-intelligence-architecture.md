# Beamforge Structural Intelligence Architecture

> Distilled from Beamforge's structural training specification (`2026-12-27`). Extends the existing proven wizard/backend pipeline — does **not** rewrite working subsystems.

## 5-Layer Pipeline

1. **Drawing Intelligence** — PDF sheets, schedules, annotations, details, CV/OCR, voting.
2. **Engineering Intelligence** — Concrete/steel grades, sections, schedules, reinforcement, connections (source-linked JSON member records).
3. **Construction Detailing** — Rebar cages, stirrups, laps, anchorage, plates, bolts *(only when approved schedules exist; never invented)*.
4. **Engineering Validation Gate** — Cover, spacing, connectivity, clash, levels, anchorage, lap, `host_exists`, source consistency; missing data emits an **RFI revision cloud**.
5. **Revit Construction** — Native elements (`F1`, `C1`, `W1`, `W2`, `B1`, `S1`, `STR`, native rebar when approved), serial `ExternalEvent` only, read-back by `BF_ID`, QA schedules.

**Golden Rule:** *Never model immediately after recognition.* Follow:
`Drawing -> Engineering Record (source-linked JSON) -> Validation Gate (RFI if incomplete) -> Detailing Engine -> Serial Revit Build -> Read-back BF_ID`.

## Standards & Edition Discipline
Always track `verify_edition: true` and defer to approved project schedules/catalogues over generic clauses:
- `IS 456:2000`, `IS 800`, `IS 875`, `IS 1893`, `IS 13920`, `IS 6403`
- `ACI 318-19`, `ASCE 7`, `AIA / US NCS v6`, `ISO 128`, `BIMForum LOD 300`

## Implementation Slices
1. **Knowledge Base Loader** — `engineering_knowledge.py` (IronPython/CPython) + `AutonomousGuideLoader.cs` (C#), dynamically reading `config/*.json`, `config/structural-training/*`, and `docs/guides/*.md` with SHA-256 manifest.
2. **Member Schedule Interpreter** — Beam, column, slab, footing, wall, stair, steel JSON records conforming to `config/structural-training/member_record.schema.json`.
3. **Reinforcement & RFI Interpreter** — Never invent missing grade/rebar/stirrups/cover/anchorage; stop that member with an RFI revision cloud and continue safe work.
4. **Detailing Engine** — Rebar geometry, cover, laps, anchorage, stirrup zones (gated on approved schedule data).
5. **Revit Native Rebar API** — Native rebar hosts, schedules, and tags (Phase 2 extension).
6. **QA Validation Rules** — Connectivity, clash, cover, spacing, source consistency compare.
7. **Documentation** — Schedules, detailing views, revision clouds with problem text.

## Ecosystem Study Note (Licence-First)
Before borrowing any design pattern from external open-source repos (`StructLib`, `rcdesign`, `Struct2BIM`, `Horizun`, `JumpForRevit`, `rebar-autodim`, `Revit-AI-BIM-Agent`, `BIMCraft`, `AEC-Automator`), **verify licence and maintenance status first**. Never copy code without compatible licence permission.

## Runtime & Safety Constraints
- Legacy light UI; user assigns files; approval gates before build.
- Respect `BEAMFORGE_STANDALONE=true` (no external AI calls offline).
- Serial Revit mutations via `ExternalEvent` only; never move project base point silently.
- Marine domain guard unchanged.
- Training/reference files are **never** hardcoded project caches; project input always wins.
