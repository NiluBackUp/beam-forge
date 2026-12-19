# Beamforge MCP Server (stdio JSON-RPC 2.0)

Zero-dependency Python 3 Model Context Protocol server providing:
- `beamforge_status` — checks local Beamforge backend (`127.0.0.1:8765`, never exposes secrets)
- `beamforge_validate_plan` — runs structural pre-build checks (`builder.prepare_floor_elements_for_build`)
- `beamforge_export_training` — runs `model-training/export_training_pairs.py`
- `beamforge_lookup_revit_docs` — read-only HTTPS lookup for Autodesk Revit 2024 API references

## Client Config Snippet
Replace `<REPO_ROOT>` with your local Beamforge checkout path:
```json
{
  "mcpServers": {
    "beamforge": {
      "command": "python",
      "args": ["<REPO_ROOT>/mcp_server/beamforge_mcp.py"]
    }
  }
}
```
