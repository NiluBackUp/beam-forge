# Paste-ready instructions for Ikio's coding agent, 21 Dec 2026

Copy everything below this line to the agent.

---

Beamforge update, 21 Dec. Read 05, 06, 07, 08 and both research files in this pack before coding. Hold local, do not push. Previous gates still stand: ahead-count reconciliation, Planned counter must exclude deferred sheets, repair install, live GF+L2 one-approve proof with disconnected 0, second run new 0, verifiedPlacedCount = BF_ID read-back. Mock proof does not count.

Order is fixed:
1. Beamforge understands input document, reads model inside sample project, sample access revoked, rebuilds from scratch from input document only.
2. n8n implementation only after successful model creation. Do not start n8n now. Workflow JSON is in the pack for later. When that time comes: gate timeout fails closed as not approved, never auto-continue; do not bundle n8n in the installer.

New build rules:
- Room slabs: all room slabs directly from document inputs. One Floor per room/pour, divided and coloured like images/04 and images/05. Name copied from input document, pattern L2 SLAB NORTH POUR 2.1. Wet areas depressed 5 to 10 in, WASH filter.
- Filters mark the slabs and every structural category: beams, columns, floor slabs, foundations, walls, other structural members. Rule-based ParameterFilterElement only, never selection filters. Validate filter acceptability before create, idempotent by name lookup. Element names match input document names. Dedicated BF_FilterGroup parameter equals filter name equals schedule group.
- Colour: OverrideGraphicSettings, solid fill pattern plus colour, both Projection/Surface and Cut, surface and cut foreground pattern id, colour and visible. Never recolour via materials. Top filter in VG order wins, element override beats filter.
- Views: saved 3D view per structural category, only that category visible, filter properties separately under Views, plus overall view like SLAB OVERALL 3D DRAWING. Permanent filter visibility per view, not temporary isolate. Verify visible count by read-back.
- Marks on every element so categories schedule later.
- Revision clouds: missing information, missing parameter, overlap or clash on any element, columns, beams, foundation, slab portions, gets red revision cloud plus small section line near it plus text stating the problem. Revit cloud has no problem-text property, so use delta tag plus TextNote plus guide/RFI log. Clouds in plan/section only, never 3D. Revision must be unissued. Cleanup or Show=None before sheet issue.
- Base point: blue circle/cross is project base point, survey point is shared origin. Read both from sample project, log N/S, E/W, Elev, Angle to True North, set same in blank project before placing anything, build relative to base point. Never move points silently. Missing survey values get revision cloud and RFI, never invent.
- Training input: Drive screenshots zip and images/ in this pack.

Report back: screenshot of slab overall 3D with filters, VG filters tab, one category-only 3D view, one revision cloud with section line and problem text, base point values read from sample, test count, secret scan, git status ahead count with git log origin/main..HEAD. Local commit only.
