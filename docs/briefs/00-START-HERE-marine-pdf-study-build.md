# START HERE: Marine PDF study and build, Auto-Run prompt

Input: nsmv-general-arrangement-rev1.pdf, NSMV Phase 3 General Arrangement, 8 sheets, ship not building.
Auto-Run prompt for Beamforge agent:
Study marine PDF as training/reference only, generalise patterns for similar vessel GA drawings, never cache NSMV coordinates/layout/client data. Run MarineDomainGuard first, expect 422 marine_vessel_ga, 0 fake walls/columns/footings, QA report, revision cloud note. Extract general signals LOA/LBP/ABL/BHD/FR/fire zones/tank top/main deck/inboard profile, deck datum pattern, frame spacing pattern, dual-plan sheet pattern, empty OCR handling. Do not build ship, do not invent building elements. House regression sampleInputData.pdf must return building 200 and pass disconnected 0, second run new 0. Report planned/verified/derived/new separate, env separate. Hold push until Ikio screenshots/logs approval.
Then read README index and notes 01-16 in order.
