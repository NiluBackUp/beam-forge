# Online 3-Model AI Orchestrator Team (2026-12-20)

Synthesized from the Beamforge Mega Pack research (`01-free-ai-providers.md`,
`00-MASTER-README.md`, `07-MASTER-FIX-PROMPT.md`) with the **online-only laptop
correction** (`Intel Core Ultra 5 226V` + `Intel Arc 130V` iGPU + `16 GB RAM`,
no dedicated RTX GPU — so local Ollama/LM Studio vision models are **excluded
from default voting**).

## 1. Team Architecture

Deterministic CV still owns **all** coordinates. AI models classify **locked
CV candidate IDs only** — invented IDs are dropped, and no model can move or
delete geometry.

```text
Calibrated CV Candidates (locked IDs, zero AI-invented coordinates)
  -> AiOrchestratorTeam (input-hash cache + daily budgets + SemaphoreSlim gates)
       Slot 1: gemini      (Primary — native/OpenAI-compat strict schema, ~20 RPD free)
       Slot 2: zai         (Second opinion — GLM-4.6V-Flash, $0 permanently, 1 concurrent, JSON mode + 1 repair)
       Slot 3: groq        (Tie-breaker — Qwen3.8-27B, 10 RPM / 100 RPD / 8K TPM, serialized)
       Substitutes on 429 / 5xx / 401-404 / daily-budget / schema-void:
         openrouter -> cloudflare -> sambanova
  -> Element-level majority-3 tally:
       3/3 or 2/3 agree  -> settled immediately (provenance logged; Laya bypassed)
       Tie / single vote -> LayaDecisionGate (only when LAYA_ONLY_ON_TIE=true)
                              prob >= threshold -> settled
                              offline / low prob -> SelectorPromptItem -> active-learning JSONL
```

## 2. Provider Roster & Free-Tier Limits (Dec 2026)

| Provider | Role | Default Model | Free Limits | Privacy Label | Status |
|---|---|---|---|---|---|
| `gemini` | Primary | `GEMINI_MODEL` (full Flash) | ~20 RPD newest Flash, 5 RPM | `may-train` | Active |
| `zai` | Second opinion | `glm-4.6v-flash` (`glm-4.7-flash` text) | $0 permanently, ~1 concurrent, `<8K` tokens | `terms-unclear` | Active |
| `groq` | Tie-breaker | `qwen/qwen3.8-27b` (`openai/gpt-oss-120b` text) | 10 RPM, 100 RPD, 8K TPM, 200K TPD | `terms-unclear` | Active |
| `openrouter` | Substitute | `auto-free-vision-structured` (runtime `/models`) | 20 RPM, 50 RPD shared across `:free` | `may-train` | Active |
| `cloudflare` | Overflow | `@cf/meta/llama-3.2-11b-vision-instruct` | 10,000 Neurons/day (~130 calls) | `terms-unclear` | Optional |
| `sambanova` | Emergency | `gemma-4-31B-it` (preview) | 20 RPM, 20 RPD, 200K TPD | `terms-unclear` | Optional |
| `ollama` | Optional local | `qwen3.5:9b` | Unlimited (off by default on Arc 130V) | `local-private` | Off-default |
| `muse` | Dormant | `muse-spark-1.3` | Paid/opt-in only | `terms-unclear` | Dormant |
| `cerebras` | Blocked | — | $5 card trial (30 days) | `blocked` | Blocked |
| `mistral` | Blocked | — | Free API withdrawn Dec 2026 | `blocked` | Blocked |
| `github` | Blocked | — | Retired | `blocked` | Blocked |

## 3. Environment Precedence

1. `.env.example` (committed template, blank keys)
2. `.env` (gitignored base local config)
3. `.env.local` (gitignored machine/user overrides — wins over `.env`)
4. Process environment variables (highest precedence)

## 4. Backend Endpoints

- `GET /api/ai/providers` — boolean `configured` flags, roles, `privacyLabel`, `freeTierVerified`, `dailyBudget`, `usedToday`, `remainingToday`, `blockedProviders` (never returns API keys).
- `GET /api/ai/usage` — today's UTC usage, 429s, schema-voids, and latencies from `DataDir/training/provider-usage.json`.
- `POST /api/ai/orchestrate/plan` — dry-run preview of active voting slots, substitutes, blocked providers, and privacy notices (0 API calls).

## 5. Next Architectural Redesign Phases (from Mega Pack)

1. **Identity & single-source state (`06` s1–s2):** Scoped `project:floor:category:sourceId` `BF_ID` tuple everywhere; SQLite canonical with `version` + HTTP `409` optimistic concurrency.
2. **Pure staged beam pipeline (`06` s3–s5):** Invariants `B1–B7` + per-beam decision log, corner-protected bump-out column dedup (`1.33 ft` pair kept), stub policy (`heightClass`/`loadBearing`/`frameBeam`).
3. **Two-branch CV extraction (`04`):** Thick poché branch + thin thickness-gated branch, closet double walls, jamb-stub door midpoint + arc scoring, pixel IoU benchmark.
4. **Scripted Revit 3D geometry harness (`06` s7):** Automated clash assertions inside Revit (beam/slab Z overlap = 0, overhang = 0, jamb clearance >= 0.90 ft, idempotent 2nd run = 0 new).
5. **Async DWG bridge (`06` s6):** Background job + magic-byte routing + fidelity report (no synchronous 30s HTTP timeout).
