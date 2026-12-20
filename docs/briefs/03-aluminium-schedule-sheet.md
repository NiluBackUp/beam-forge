# Beamforge aluminium schedule sheet

Reference: Instagram reel DhI-EQlwPdq by @techtura.automation (TECH-TURA, BIM Automation). Caption: "One sheet. Every aluminium item. Straight from your Revit model. 01 SETUP once per project, 02 RUN all items on one sheet with location, quantities and specification from the model, 03 UPDATE refresh the list when the project changes."

## Beamforge version, Documentation agent, Phase 2 deferred

- Setup once per project: pick which families/types count as aluminium items (windows WIN, curtain wall panels/mullions, aluminium doors, louvers), sheet template, columns.
- Run: read placed elements from the model by BF_ID and type mark, generate one sheet with every aluminium item: mark, type, size, quantity, level, room/location, specification from type parameters.
- Update: regenerate from the model on demand. The sheet is a view of the model, never hand-edited numbers. If the model changes, rerun; counts come from Revit read-back only.
- Export the same table to spreadsheet at a user-defined location, matching the schedule export rule in the combined brief.
- No item appears on the sheet unless it exists in the model. Planned-only items stay out.

Status: deferred-phase-2 with the rest of Documentation schedules/sheets, until Ikio explicitly opens Phase 2.
