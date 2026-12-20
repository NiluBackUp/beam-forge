# Beamforge MCP Server (stdio JSON-RPC 2.0)

Zero-dependency Python 3 Model Context Protocol server (`v2.0.0`) exposing:
- `beamforge_status` — checks local Beamforge backend (`127.0.0.1:8765`, falls back to safe `.env`/`.env.local` boolean summary)
- `beamforge_ai_providers` — online 3-model AI orchestrator matrix, roles, daily budgets, privacy labels, blocked list (**zero secrets returned**)
- `beamforge_ai_usage` — today's UTC free-tier request usage, 429s, schema voids, latencies
- `beamforge_orchestrate_plan` — dry-run preview of active voting slots & substitutes (0 API calls)
- `beamforge_validate_plan` — runs structural pre-build checks (`builder.prepare_floor_elements_for_build`)
- `beamforge_take_screenshot` — captures Revit 2024 / screen PNG to `%LOCALAPPDATA%\Beamforge\captures\` for visual critique
- `beamforge_list_lessons` — returns latest sections of `lessons-learned.md`
- `beamforge_export_training` — runs `model-training/export_training_pairs.py`
- `beamforge_lookup_revit_docs` — read-only HTTPS lookup for Autodesk Revit 2024 API references

## Client Config Snippet (No Keys in Config!)
Keys stay in `.env` and `.env.local` (gitignored); `mcp_config.json` only stores non-secret mode flags:
```json
{
  "mcpServers": {
    "beamforge": {
      "command": "python",
      "args": ["<REPO_ROOT>/mcp_server/beamforge_mcp.py"],
      "env": {
        "AI_PROVIDER": "gemini",
        "AI_SECOND_OPINION": "zai",
        "AI_ORCHESTRATOR_MODE": "majority3",
        "AI_VOTE_PROVIDERS": "gemini,zai,groq",
        "AI_SUBSTITUTE_CHAIN": "openrouter,cloudflare,sambanova",
        "LAYA_ONLY_ON_TIE": "true"
      }
    }
  }
}
```
