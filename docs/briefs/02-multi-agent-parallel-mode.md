# Beamforge multi-agent parallel mode

Reference: Instagram reel DhIxRhIvlnO by @constructing.tomorrow, "6 Agents + Revit = 1000+ hours saved", Claude + Revit, multiple AI design agents drawing elements in parallel (fire, lighting, plumbing, electrical, doors shown on screen).

Goal: Beamforge gets the same visible behaviour, without breaking Beamforge rules: free-only providers, user approval before build, deterministic Revit builder, BF_ID on every element, no AI-generated code executed in Revit.

## The 6 agents

1. Intake agent: classifies every uploaded page (Ground / First / Foundation / Section / Elevation / Schedule / Reference / Ignore), extracts scale, levels, grids, room labels. User confirms assignment.
2. Structure agent: columns, footings, beams, slabs. Column 10x10 from W1 10 in, footing under every column, beams interconnecting column grid at Level 2, no offsets.
3. Architecture agent: exterior W1 10 in core-face-exterior brick side out, interior 5 in, walls sliced at column faces, doors/windows flipped, openings visible, rooms and tags.
4. MEP agent: fire, lighting, plumbing, electrical layouts from input drawings where present. If the input has no MEP data, this agent reports "no MEP input" and places nothing. It never invents MEP runs.
5. Documentation agent: sections, elevations, schedules (door/window/wall volume/foundation with marks and element IDs), sheets, annotations with leader lines, no annotation clashes.
6. Validator agent: clash pass after every phase, disconnected check, duplicate check, blocking-wall detection marked red for user confirm, RFI list. Nothing builds past a failed gate.

## How parallel actually works

- Agents 1 to 5 plan in parallel. Each outputs a typed JSON plan only: element type, family/type mapping, coordinates, level, parameters, BF_ID. No agent writes to Revit directly.
- Free providers only (Gemini Flash, Groq, Cloudflare overflow, as already proven). Claude stays an optional dormant adapter, never required.
- Where two providers disagree on classification, user selector decides, as already built.
- Revit API is single-threaded: the deterministic builder applies the merged plan serially, one transaction per phase, in locked order: grids, levels, foundations, columns, beams, walls, openings, rooms, MEP, documentation.
- Second run must create 0 new elements (BF_ID dedup), disconnected count 0. Same proof gate as now.

## UI

Legacy Revit-style light panel, as corrected. One row per agent with status: waiting, reading, planning, needs user, done, failed. Element counter per agent and total, like the reel's "elements drawn" counter, but counting real BF_ID elements placed and verified, never planned-only numbers. Click an agent row to see its plan overlay before approval. Approve once for the whole building, or approve per agent.

## Marketing claim rule

Do not claim "1000+ hours saved" or any element count until a real run produces it. Show the real counter from the log.
