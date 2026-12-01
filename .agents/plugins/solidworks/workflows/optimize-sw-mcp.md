---
description: Run the SolidWorks MCP trace and schema optimizer audit, inspect the summary, and propose next-pass optimizations
---

# Optimize SolidWorks MCP (`/optimize-sw-mcp`)

1. Run the trace/schema audit (do **NOT** manually grep raw `.jsonl` transcripts):
   ```powershell
   python scripts\mcp_trace_optimizer.py --server solidworks --baseline-tools-json tests\baselines\sw_tools_v1_optimized.json --days 14 --markdown-out "$env:TEMP\sw-mcp-audit.md"
   ```
2. Read **only** `$env:TEMP\sw-mcp-audit.md` (`read_file`).
3. Present a ranked summary of:
   - Before/After schema & latency regressions,
   - Raw SolidWorks COM methods (`>=10x`) to wrap in `SwHelper`,
   - Lazy/eager promotion or demotion candidates,
   - Any tools still triggering Antigravity `CLIP` despite the `2 KB` scratch guard.
4. Pause and wait for user approval before editing any C# or plugin files.
