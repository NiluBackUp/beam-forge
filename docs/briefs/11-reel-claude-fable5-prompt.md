# Reel: Claude Fable 5 leaked system prompt

Reel: https://www.instagram.com/reel/DadWGT7NXHr/
Creator: @petergriffin.ai, Peter Griffin AI.
Caption claim: Claude Fable 5 system prompt leaked, over 120,000 characters, more than 1,500 lines, instructions for thinking, planning, tools, web search. Inject into cheaper open models like GLM 5.2 or Kimi K2.7 for similar reasoning, tool use, output style, lower API cost. Check bio for leaked prompt.

Checked 21 Dec 2026: community extraction exists on GitHub CL4R1T4S, about 120,040 characters, 1,585 lines, 72 sections, 18 tool definitions. Anthropic publishes core system prompts officially and has not confirmed extraction complete or unmodified. Treat as claimed, not confirmed. Extraction is claude.ai surface, API and Claude Code differ.

Beamforge use, correct way:
- Do not paste leaked prompt into Beamforge, do not ship it, do not use dangerously-skip-permissions style bypass.
- Steal patterns only: scoped sections, tool schemas typed JSON, search and citation rules, verification gates, refusal and fallback rules. Beamforge already does typed JSON, validator, approval gate.
- Free model voting stays: Gemini plus Groq, Cloudflare overflow, GLM fallback. A system prompt transfers instructions, not capability. Cheaper model with better instructions helps structure, does not become Claude.
- Agent instruction files in this pack are Beamforge's own system prompt layer. Keep them short, scoped, versioned in repo docs/briefs/.
