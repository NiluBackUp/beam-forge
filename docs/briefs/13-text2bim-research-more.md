# Text2BIM research more, 21 Dec 2026

Sources checked: arXiv Text-to-Layout, EmergentMind Text2BIM summary, Chalmers dimension-aware BIM reconstruction, MDPI engineering-semantic framework, MDPI sketch-based BIM, PolyLayout, TestFit placement order.

Findings:
- Field pattern: multi-agent plan, structured JSON intermediate, deterministic BIM authoring, rule feedback. Beamforge 6-agent typed JSON plus validator matches best pattern.
- Dimension-aware reconstruction: OCR dimensions as metric constraints linked to geometry, text-geometry matching optimisation. Beamforge should treat dimension labels, grid labels, schedule marks as constraints, not decoration. Conflict equals revision cloud.
- Engineering-semantic JSON core: heterogeneous inputs regularised into one core, then CAD/Revit mapping. Beamforge intake assignment plus typed plan is that core, keep schema versioned.
- Sketch BIM: VLM to Dynamo DesignScript, wall/opening F1 0.84-0.91, human review loop. Beamforge rejects generated code, use typed JSON to Dynamo .dyn generator instead.
- Furniture: greedy order matters, place fewest-legal-spots first, recount after each placement. PolyLayout dependency-ordered greedy, feasibility inside room, openings clear, overlap zero. Beamforge furniture placer: dependency order, clearance envelopes, door swing, circulation path.
- Metrics to report: overlap rate, opening F1 where ground truth exists, circulation width, edit count, planned vs verified.

Do not copy code/prompts wholesale, patterns only, licences checked before reuse.
