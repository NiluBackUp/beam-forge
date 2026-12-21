# n8n implementation, after the model works

Ikio's words: n8n implementation I will start after Beamforge can successfully create model from the input study. After the successful creation of model, n8n implementation we will do, that is very important, my office dada suggested this.

Dada says you will eat everyone's jobs. Mostly entry level jobs will be gone. That is the point of Beamforge plus n8n: the repetitive modelling and checking work gets automated, the human keeps approval.

## Order is fixed

1. First Beamforge alone: understand input document, read sample project model, revoke sample access, rebuild from scratch from input document only, proof passes (disconnected 0, second run new 0, verifiedPlacedCount = BF_ID read-back).
2. Only after that, n8n implementation. n8n does not replace the Revit builder. n8n orchestrates around it.

## What n8n will do

Reference workflow: https://share.google/wzliaHIHmV6GxM2Ph (datadrivenconstruction cad2data n8n workflows, DeepWiki). Their pattern: Setup node with all paths/settings, extract, transform, load, validation against rules file, classification with LLM and RAG, quantity takeoff report. Borrow the shape, not their files.

Beamforge closed loop workflow file: beamforge_closed_loop_workflow.json in this pack, 39 nodes, original, validated JSON, not yet imported into n8n.

- Main run: start webhook, Setup, Study PDF, Build stage plan (14 stages), stage loop with parallel research, Execute, Verify, Check result.
- Fail path: Diagnose and auto-fix, retry up to 3 times, then Fallback applies default plus revision cloud, logs guide line, continues.
- User gate: Wait node, changes tallied and applied, next stage. Gate in current JSON auto-continues after 6 hours, must be changed to fail closed, timeout means not approved, before any use.
- Final approval, then revision clouds, sections and sheets, annotations, schedules, outputs, guide.md.
- Always-on: prompt box webhook, Revit edit event webhook, error trigger logging to guide.

## Before it runs

- Setup node URLs are placeholders: bridge localhost:48884, PDF reader, research service, Beamforge UI. Build or point to those services first.
- Tally and guide lines in workflow static data persist only on active production runs.
- Merge node three-input setting may need re-selecting depending on n8n version.
- Revit side stays serial, one transaction per phase, ExternalEvent dispatch. n8n never writes to Revit directly except through the bridge.
