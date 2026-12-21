# arXiv 2509.00543 Text-to-Layout, checked against Beamforge repo 21 Dec 2026

Paper: LLM prompt to JSON walls/doors/windows/furniture, second prompt generates Revit Python script, greedy wall-seeking furniture placement clearance 1 ft, case study 30x40 ft single storey, GPT-4o best, about 10 minutes.

Beamforge already ahead: PDF input not only text, structure columns/beams/foundations/slabs, multi-floor GF+L2, typed JSON, validator, approval gate, BF_ID read-back, free provider voting, pyRevit panel, SQLite, 6-agent planning, filters/sheets briefs. Repo pushed state partial Phase 2, see checklist.

Take from paper:
- Expanded prompt specification table, every element schema explicit.
- Greedy furniture refinement: inside room, clearance, wall alignment, occupancy set. Add as deterministic Phase 2 furniture placer, never LLM code.
- Connectivity pathfinding check rooms reachable, door swing unobstructed, required furniture per room flag.
- Metrics: overlap rate, circulation, space efficiency in validator report.

Do not take:
- LLM generating executable Revit Python. Beamforge rule free-text maps to parameters, never code.
- Single-storey rectangle assumptions, first available wall type/level, 10 ft default wall. Beamforge uses document types, levels, base point.
- Paid GPT-4o dependency. Free voting stays.
