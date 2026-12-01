#!/usr/bin/env python3
"""
mcp_trace_optimizer.py (v3.0)
Antigravity JSONL trace profiler, tools/list cross-checker, baseline-vs-live
schema token comparator, Eager/Lazy progressive disclosure analyzer, and C#
execution auditor for SolidWorks MCP servers.
"""

from __future__ import annotations

import argparse
import json
import os
import queue
import re
import shutil
import sqlite3
import subprocess
import sys
import threading
import time
import urllib.request
from collections import Counter, defaultdict
from datetime import datetime, timedelta, timezone
from pathlib import Path
from statistics import median
from typing import Any

_DEFAULT_BASELINE_PATH = (
    Path(__file__).resolve().parent.parent / "tests" / "baselines" / "sw_tools_baseline.json"
)

# ---------------------------------------------------------------------------
# Token Estimation
# ---------------------------------------------------------------------------

_TIKTOKEN_ENC = None
try:
    import tiktoken  # type: ignore

    _TIKTOKEN_ENC = tiktoken.get_encoding("o200k_base")
except Exception:
    _TIKTOKEN_ENC = None

_STRUCT_TOK_RE = re.compile(
    r'[A-Za-z_]+|\d+|":\s*"|\{"|"\s*,\s*"|[{}[\]:,.;()<>!=+\-/*&|]+|\S'
)


def estimate_tokens(text: Any) -> int:
    if not text:
        return 0
    s = text if isinstance(text, str) else str(text)
    if _TIKTOKEN_ENC is not None:
        try:
            return len(_TIKTOKEN_ENC.encode(s, disallowed_special=()))
        except Exception:
            pass
    total = 0
    for tok in _STRUCT_TOK_RE.findall(s):
        if tok[0].isalnum() or tok[0] == "_":
            total += max(1, (len(tok) + 4) // 5)
        else:
            total += 1
    return total


def pct(values: list[float], q: float) -> float:
    if not values:
        return 0.0
    s = sorted(values)
    idx = min(len(s) - 1, max(0, int(round((len(s) - 1) * q))))
    return float(s[idx])


def parse_ts(ts: Any) -> datetime | None:
    if not ts:
        return None
    if isinstance(ts, (int, float)):
        try:
            sec = ts / 1000.0 if ts > 1e11 else float(ts)
            return datetime.fromtimestamp(sec, tz=timezone.utc)
        except (ValueError, OSError, OverflowError):
            return None
    if isinstance(ts, str):
        try:
            dt = datetime.fromisoformat(ts.replace("Z", "+00:00"))
            return dt if dt.tzinfo else dt.replace(tzinfo=timezone.utc)
        except ValueError:
            return None
    return None


# ---------------------------------------------------------------------------
# Antigravity Step Types, Wrappers & Storage Discovery
# ---------------------------------------------------------------------------

MCP_WRAPPER_TOOLS = {
    "call_mcp_tool",
    "mcp_tool",
    "invoke_mcp_tool",
    "execute_mcp_tool",
    "use_mcp_tool",
}

FILE_READ_TOOLS = {
    "view_file",
    "read_file",
    "view_file_outline",
}

BUILTIN_ANTIGRAVITY_TOOLS = (
    FILE_READ_TOOLS
    | MCP_WRAPPER_TOOLS
    | {
        "view_code_item", "list_dir", "list_directory", "grep_search",
        "find_by_name", "run_command", "command_status", "send_command_input",
        "read_terminal", "shell_exec", "write_to_file", "write_file",
        "replace_file_content", "multi_replace_file_content", "edit_file",
        "code_action", "search_web", "read_url_content", "browser_subagent",
        "generate_image", "task_boundary", "notify_user", "spawn_subagent",
        "define_subagent", "invoke_subagent", "delegate_to_agent",
        "read_resource", "list_resources", "swarm", "swarm_wait",
        "post_message", "read_board", "send_message", "exit_plan_mode",
        "enter_plan_mode", "update_focus", "update_steps", "ask_question",
        "run_workflow", "manage_task", "manage_subagents", "schedule",
        "search_marketplace", "list_plugin_accounts",
    }
)

BOOKKEEPING_STEP_TYPES = {
    "CHECKPOINT",
    "CONVERSATION_HISTORY",
    "SYSTEM_MESSAGE",
    "EPHEMERAL_MESSAGE",
}


def load_conversation_metadata() -> tuple[dict[str, dict[str, str]], list[Path]]:
    """
    Reads ~/.gemini/antigravity*/conversation_summaries.db (if present) for session
    titles, subagent roles, and any custom app_data_dir brain locations.
    """
    meta: dict[str, dict[str, str]] = {}
    extra_brains: list[Path] = []
    home = Path.home()
    db_candidates = list((home / ".gemini").glob("antigravity*/conversation_summaries.db"))
    for db_path in db_candidates:
        if not db_path.is_file():
            continue
        try:
            uri = f"file:{db_path.as_posix()}?mode=ro"
            conn = sqlite3.connect(uri, uri=True, timeout=1.5)
            cur = conn.cursor()
            cur.execute(
                "SELECT conversation_id, title, parent_conversation_id, agent_name, app_data_dir "
                "FROM conversation_summaries"
            )
            for cid, title, parent_id, agent_name, app_dir in cur.fetchall():
                if cid:
                    meta[str(cid)] = {
                        "title": str(title or "").strip(),
                        "parent_id": str(parent_id or "").strip(),
                        "agent_name": str(agent_name or "").strip(),
                    }
                if app_dir:
                    ap = Path(str(app_dir)).expanduser()
                    extra_brains.append(ap if ap.name == "brain" else ap / "brain")
            conn.close()
        except Exception:
            continue
    return meta, extra_brains


def default_brain_roots(extra_brains: list[Path] | None = None) -> list[Path]:
    roots: list[Path] = []
    for env_key in ("ANTIGRAVITY_DATA_DIR", "ANTIGRAVITY_HOME", "AGY_HOME"):
        val = os.environ.get(env_key)
        if val:
            p = Path(val).expanduser()
            roots.append(p if p.name == "brain" else p / "brain")

    home = Path.home()
    gemini_dir = home / ".gemini"
    for sub in ("antigravity", "antigravity-ide", "antigravity-cli", "antigravity-backup"):
        roots.append(gemini_dir / sub / "brain")
    if gemini_dir.is_dir():
        for extra in sorted(gemini_dir.glob("antigravity*/brain")):
            roots.append(extra)

    roots.append(home / ".antigravity" / "brain")
    for win_env in ("APPDATA", "LOCALAPPDATA"):
        base = os.environ.get(win_env)
        if base:
            roots.append(Path(base) / "Google" / "Antigravity" / "brain")

    if extra_brains:
        roots.extend(extra_brains)

    seen: set[Path] = set()
    unique: list[Path] = []
    for r in roots:
        try:
            rp = r.resolve() if r.exists() else r
            if rp not in seen and r.is_dir():
                seen.add(rp)
                unique.append(r)
        except OSError:
            continue
    return unique


def default_mcp_configs() -> list[Path]:
    home = Path.home()
    candidates = [
        Path.cwd() / ".agents" / "mcp_config.json",
        Path.cwd() / ".agents" / "plugins" / "solidworks" / "mcp_config.json",
        home / ".gemini" / "config" / "mcp_config.json",
        home / ".gemini" / "antigravity" / "mcp_config.json",
        home / ".gemini" / "antigravity-ide" / "mcp_config.json",
    ]
    plugins_dir = home / ".gemini" / "config" / "plugins"
    if plugins_dir.is_dir():
        candidates.extend(sorted(plugins_dir.glob("*/mcp_config.json")))
    return [c for c in candidates if c.is_file()]


# ---------------------------------------------------------------------------
# MCP Config & Live JSON-RPC 2.0 `tools/list` Probe
# ---------------------------------------------------------------------------

def expand_env_vars(val: Any, extra_env: dict[str, str]) -> Any:
    if isinstance(val, str):
        return re.sub(
            r"\$\{([^}]+)\}",
            lambda m: extra_env.get(m.group(1), os.environ.get(m.group(1), m.group(0))),
            val,
        )
    if isinstance(val, list):
        return [expand_env_vars(v, extra_env) for v in val]
    if isinstance(val, dict):
        return {k: expand_env_vars(v, extra_env) for k, v in val.items()}
    return val


def find_server_in_configs(
    config_paths: list[Path], target_server: str | None
) -> tuple[str | None, dict[str, Any] | None, Path | None, set[str], list[str]]:
    discovered: list[tuple[str, dict[str, Any], Path, str | None]] = []
    for cfg_path in config_paths:
        try:
            data = json.loads(cfg_path.read_text(encoding="utf-8"))
        except Exception:
            continue
        plugin_folder = (
            cfg_path.parent.name
            if cfg_path.parent.parent.name == "plugins"
            else None
        )
        servers = data.get("mcpServers") or {}
        if isinstance(servers, dict):
            for s_name, s_cfg in servers.items():
                if isinstance(s_cfg, dict) and not s_cfg.get("disabled", False):
                    discovered.append((s_name, s_cfg, cfg_path, plugin_folder))

    all_names = [d[0] for d in discovered]
    if not discovered:
        aliases = {target_server.lower()} if target_server else set()
        return None, None, None, aliases, []

    chosen = None
    if target_server:
        t_low = target_server.lower()
        for item in discovered:
            if item[0].lower() == t_low or (item[3] and item[3].lower() == t_low):
                chosen = item
                break
        if not chosen:
            for item in discovered:
                if t_low in item[0].lower() or (item[3] and t_low in item[3].lower()):
                    chosen = item
                    break
    else:
        for item in discovered:
            combined = f"{item[0]} {item[3] or ''}".lower()
            if any(k in combined for k in ("solidworks", "sldworks", "sw_mcp", "sw-mcp", "cad")):
                chosen = item
                break
        if not chosen and len(discovered) == 1:
            chosen = discovered[0]

    if not chosen:
        aliases = {target_server.lower()} if target_server else set()
        return None, None, None, aliases, all_names

    s_name, s_cfg, path, plugin_dir = chosen
    aliases = {s_name.lower()}
    if target_server:
        aliases.add(target_server.lower())
    if plugin_dir:
        p_low = plugin_dir.lower()
        aliases.update({
            p_low,
            f"{p_low}_{s_name.lower()}",
            f"plugin_{p_low}_{s_name.lower()}",
            f"plugin_{p_low}",
        })
    for a in list(aliases):
        aliases.add(a.replace("-", "_"))
        aliases.add(a.replace("_", "-"))

    return s_name, s_cfg, path, aliases, all_names


def extract_eager_tool_names(server_cfg: dict[str, Any] | None) -> set[str]:
    if not server_cfg:
        return set()
    tools_cfg = server_cfg.get("tools") or {}
    eager: set[str] = set()
    if isinstance(tools_cfg, dict):
        for t_name, cfg in tools_cfg.items():
            if isinstance(cfg, dict) and cfg.get("eager") is True:
                eager.add(str(t_name))
    return eager


def probe_stdio_mcp_tools(
    server_cfg: dict[str, Any], timeout_sec: float = 20.0
) -> tuple[list[dict[str, Any]], list[str]]:
    warnings: list[str] = []
    raw_env = {k: str(v) for k, v in (server_cfg.get("env") or {}).items()}
    cfg = expand_env_vars(server_cfg, raw_env)

    cmd = cfg.get("command")
    args = [str(a) for a in (cfg.get("args") or [])]
    cwd = cfg.get("cwd") or None
    if not cmd:
        raise RuntimeError("Server config has no 'command' field.")

    resolved_cmd = shutil.which(cmd) or cmd
    env = os.environ.copy()
    env.update({k: str(v) for k, v in (cfg.get("env") or {}).items()})

    proc = subprocess.Popen(
        [resolved_cmd, *args],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        cwd=cwd,
        env=env,
        bufsize=0,
    )

    msg_queue: queue.Queue[dict[str, Any]] = queue.Queue()
    non_json_stdout: list[str] = []

    def stdout_reader() -> None:
        assert proc.stdout is not None
        while True:
            line = proc.stdout.readline()
            if not line:
                break
            stripped = line.strip()
            if not stripped:
                continue
            if stripped.lower().startswith(b"content-length:"):
                try:
                    length = int(stripped.split(b":", 1)[1].strip())
                    while proc.stdout.readline().strip():
                        pass
                    body = proc.stdout.read(length)
                    msg_queue.put(json.loads(body.decode("utf-8", errors="replace")))
                    continue
                except Exception:
                    continue
            try:
                obj = json.loads(stripped.decode("utf-8", errors="replace"))
                if isinstance(obj, dict):
                    msg_queue.put(obj)
            except json.JSONDecodeError:
                non_json_stdout.append(stripped.decode("utf-8", errors="replace")[:160])

    def stderr_drain() -> None:
        assert proc.stderr is not None
        while proc.stderr.readline():
            pass

    threading.Thread(target=stdout_reader, daemon=True).start()
    threading.Thread(target=stderr_drain, daemon=True).start()

    def send_rpc(payload: dict[str, Any]) -> None:
        assert proc.stdin is not None
        proc.stdin.write((json.dumps(payload, separators=(",", ":")) + "\n").encode("utf-8"))
        proc.stdin.flush()

    def wait_for_id(req_id: int, deadline: float) -> dict[str, Any]:
        while time.monotonic() < deadline:
            remaining = max(0.05, deadline - time.monotonic())
            try:
                msg = msg_queue.get(timeout=min(0.5, remaining))
                if msg.get("id") == req_id:
                    return msg
            except queue.Empty:
                if proc.poll() is not None:
                    raise RuntimeError(f"MCP server exited early (code {proc.returncode}).")
        raise TimeoutError(f"Timed out waiting for JSON-RPC id={req_id}.")

    tools: list[dict[str, Any]] = []
    try:
        deadline = time.monotonic() + timeout_sec
        send_rpc({
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {
                "protocolVersion": "2025-06-18",
                "capabilities": {},
                "clientInfo": {"name": "mcp-optimizer", "version": "2.2.0"},
            },
        })
        init_res = wait_for_id(1, deadline)
        if "error" in init_res:
            send_rpc({
                "jsonrpc": "2.0",
                "id": 101,
                "method": "initialize",
                "params": {
                    "protocolVersion": "2024-11-05",
                    "capabilities": {},
                    "clientInfo": {"name": "mcp-optimizer", "version": "2.2.0"},
                },
            })
            wait_for_id(101, deadline)

        send_rpc({"jsonrpc": "2.0", "method": "notifications/initialized"})

        cursor: str | None = None
        req_id = 2
        while True:
            params = {"cursor": cursor} if cursor else {}
            send_rpc({"jsonrpc": "2.0", "id": req_id, "method": "tools/list", "params": params})
            res = wait_for_id(req_id, deadline)
            result_obj = res.get("result") or {}
            batch = result_obj.get("tools") or []
            if isinstance(batch, list):
                tools.extend(batch)
            cursor = result_obj.get("nextCursor")
            req_id += 1
            if not cursor:
                break
    finally:
        try:
            if proc.stdin:
                proc.stdin.close()
            proc.terminate()
            proc.wait(timeout=2.0)
        except Exception:
            try:
                proc.kill()
            except Exception:
                pass

    if non_json_stdout:
        warnings.append(
            f"Stdio server printed {len(non_json_stdout)} non-JSON stdout line(s) "
            f"(e.g. '{non_json_stdout[0]}'). Route diagnostic logs to stderr."
        )
    return tools, warnings


def probe_http_mcp_tools(
    server_cfg: dict[str, Any], timeout_sec: float = 15.0
) -> tuple[list[dict[str, Any]], list[str]]:
    url = server_cfg.get("serverUrl") or server_cfg.get("url")
    if not url:
        raise RuntimeError("No url/serverUrl in HTTP MCP config.")
    headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
    headers.update({k: str(v) for k, v in (server_cfg.get("headers") or {}).items()})

    def post_rpc(payload: dict[str, Any], session_id: str | None = None) -> tuple[dict[str, Any], str | None]:
        h = dict(headers)
        if session_id:
            h["Mcp-Session-Id"] = session_id
        req = urllib.request.Request(
            url, data=json.dumps(payload).encode("utf-8"), headers=h, method="POST"
        )
        with urllib.request.urlopen(req, timeout=timeout_sec) as resp:
            sid = resp.headers.get("Mcp-Session-Id") or session_id
            raw = resp.read().decode("utf-8", errors="replace").strip()
            for line in raw.splitlines():
                if line.startswith("data:"):
                    line = line[5:].strip()
                if line.startswith("{"):
                    return json.loads(line), sid
            return json.loads(raw), sid

    _, sid = post_rpc({
        "jsonrpc": "2.0",
        "id": 1,
        "method": "initialize",
        "params": {
            "protocolVersion": "2025-06-18",
            "capabilities": {},
            "clientInfo": {"name": "mcp-optimizer", "version": "2.2.0"},
        },
    })
    res, _ = post_rpc({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}}, sid)
    return (res.get("result") or {}).get("tools") or [], []


# ---------------------------------------------------------------------------
# Deep Schema Anatomy (Inspects Both `description` AND `inputSchema` / `$defs`)
# ---------------------------------------------------------------------------

_CODE_BLOCK_RE = re.compile(r"```[\s\S]*?```", re.MULTILINE)
_BULLET_LINE_RE = re.compile(r"^\s*(?:[-*•]|\d+\.)\s+.+$", re.MULTILINE)
_CSHARP_SIG_RE = re.compile(
    r"\b(?:[A-Za-z_]\w*\.)+([A-Za-z_]\w*)\s*\(|"
    r"`([A-Za-z_]\w*(?:\.[A-Za-z_]\w+)*)\s*\([^`]*\)`|"
    r"\b([A-Z][A-Za-z0-9_]{2,})\s*\([^)\n]{0,80}\)"
)
_IGNORE_METHODS = {
    "if", "for", "foreach", "while", "switch", "catch", "using", "return",
    "typeof", "nameof", "sizeof", "WriteLine", "Write", "ToString", "Parse",
    "GetType", "Equals", "Add", "Remove", "Select", "Where", "FirstOrDefault",
    "ToList", "ToArray", "String", "Double", "Int32", "Boolean", "Object",
}
_DYNAMIC_TEXT_RE = re.compile(
    r"\b202\d-\d{2}-\d{2}T\d{2}:\d{2}|\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b",
    re.IGNORECASE,
)


def is_csharp_tool(name: str, tool_def: dict[str, Any] | None = None) -> bool:
    if re.search(r"c_?sharp|cs_?(?:code|exec|run|script|eval)|roslyn|execute_?cs", name, re.I):
        return True
    if tool_def:
        blob = json.dumps(tool_def).lower()
        in_sch = tool_def.get("inputSchema")
        props = in_sch.get("properties") if isinstance(in_sch, dict) else {}
        if not isinstance(props, dict):
            props = {}
        if ("c#" in blob or "csharp" in blob) and any(
            str(k).lower() in {"code", "script", "csharp", "source", "snippet"} for k in props
        ):
            return True
    return False


def simplify_prop_type(prop_val: Any) -> str:
    if not isinstance(prop_val, dict):
        return "any"
    t = prop_val.get("type")
    if isinstance(t, str):
        return t
    if isinstance(t, list):
        non_null = [x for x in t if isinstance(x, str) and x != "null"]
        return non_null[0] if non_null else "any"
    for key in ("anyOf", "oneOf"):
        variants = prop_val.get(key)
        if isinstance(variants, list):
            for opt in variants:
                if isinstance(opt, dict) and opt.get("type") != "null":
                    st = simplify_prop_type(opt)
                    if st != "any":
                        return st
    return "object" if "properties" in prop_val else "any"


def walk_schema_descriptions_and_noise(node: Any) -> tuple[list[str], dict[str, Any], dict[str, Any]]:
    descriptions: list[str] = []

    def strip_node(obj: Any, strip_noise: bool) -> Any:
        if isinstance(obj, dict):
            cleaned: dict[str, Any] = {}
            for k, val in obj.items():
                if k == "description" and isinstance(val, str):
                    if strip_noise:
                        descriptions.append(val)
                    continue
                if strip_noise and k in {"title", "examples", "$comment"}:
                    continue
                if strip_noise and k == "default" and val is None:
                    continue
                if strip_noise and k == "anyOf" and isinstance(val, list) and len(val) == 2:
                    non_null = [x for x in val if not (isinstance(x, dict) and x.get("type") == "null")]
                    if len(non_null) == 1 and isinstance(non_null[0], dict):
                        merged = strip_node(non_null[0], strip_noise)
                        if isinstance(merged, dict):
                            cleaned.update(merged)
                            continue
                cleaned[k] = strip_node(val, strip_noise)
            return cleaned
        if isinstance(obj, list):
            return [strip_node(x, strip_noise) for x in obj]
        return obj

    desc_only_stripped = strip_node(node, False)
    fully_stripped = strip_node(node, True)
    return (
        descriptions,
        desc_only_stripped if isinstance(desc_only_stripped, dict) else {},
        fully_stripped if isinstance(fully_stripped, dict) else {},
    )


def extract_documented_utilities(all_prose: str) -> set[str]:
    found: set[str] = set()
    for m in _CSHARP_SIG_RE.finditer(all_prose):
        raw = m.group(1) or m.group(2) or m.group(3)
        if not raw:
            continue
        short_name = raw.split(".")[-1]
        if short_name not in _IGNORE_METHODS and len(short_name) >= 3:
            found.add(short_name)
    return found


def analyze_tool_schema(tool_def: dict[str, Any], is_eager: bool = False) -> dict[str, Any]:
    name = str(tool_def.get("name") or "unknown")
    top_desc = str(tool_def.get("description") or "")
    raw_in = tool_def.get("inputSchema")
    in_schema = raw_in if isinstance(raw_in, dict) else {"type": "object", "properties": {}}
    out_schema = tool_def.get("outputSchema")

    serialized = json.dumps(tool_def, separators=(",", ":"))
    total_toks = estimate_tokens(serialized)
    out_schema_toks = estimate_tokens(json.dumps(out_schema, separators=(",", ":"))) if out_schema else 0

    param_descs, desc_only_stripped, stripped_schema = walk_schema_descriptions_and_noise(in_schema)
    combined_prose = top_desc + "\n" + "\n".join(param_descs)

    code_blocks = _CODE_BLOCK_RE.findall(combined_prose)
    prose_no_code = _CODE_BLOCK_RE.sub("", combined_prose)
    bullet_lines = _BULLET_LINE_RE.findall(prose_no_code)
    sig_bullets = [b for b in bullet_lines if any(ch in b for ch in ("(", "`", ":", "->", "="))]
    raw_l2_toks = estimate_tokens("\n".join(code_blocks + sig_bullets))

    first_sentence = re.split(r"(?<=[.!?])\s+|\n", top_desc.strip(), maxsplit=1)[0][:160]
    raw_props = in_schema.get("properties")
    props = raw_props if isinstance(raw_props, dict) else {}
    flat_props = {
        str(k): {"type": simplify_prop_type(prop_val)}
        for k, prop_val in props.items()
    }
    l0_wire = json.dumps(
        {
            "name": name,
            "description": first_sentence,
            "inputSchema": {"type": "object", "properties": flat_props},
        },
        separators=(",", ":"),
    )
    l0_core_toks = min(total_toks, estimate_tokens(l0_wire))

    full_in_schema_toks = estimate_tokens(json.dumps(in_schema, separators=(",", ":")))
    param_desc_toks = estimate_tokens(" ".join(param_descs))
    structural_only_toks = max(0, full_in_schema_toks - param_desc_toks)
    bare_flat_toks = estimate_tokens(
        json.dumps({"type": "object", "properties": flat_props}, separators=(",", ":"))
    )
    schema_bloat_toks = min(
        max(0, total_toks - l0_core_toks),
        max(0, structural_only_toks - bare_flat_toks) + out_schema_toks,
    )
    l2_catalog_toks = min(raw_l2_toks, max(0, total_toks - l0_core_toks - schema_bloat_toks))
    l1_rules_toks = max(0, total_toks - l0_core_toks - l2_catalog_toks - schema_bloat_toks)

    desc_only_toks = estimate_tokens(json.dumps(desc_only_stripped, separators=(",", ":")))
    stripped_in_toks = estimate_tokens(json.dumps(stripped_schema, separators=(",", ":")))
    pydantic_noise_toks = max(0, desc_only_toks - stripped_in_toks)

    cs_flag = is_csharp_tool(name, tool_def)
    doc_utils = extract_documented_utilities(combined_prose) if cs_flag else set()

    return {
        "name": name,
        "is_eager": is_eager,
        "total_tokens": total_toks,
        "l0_core_tokens": l0_core_toks,
        "l1_rules_tokens": l1_rules_toks,
        "l2_catalog_tokens": l2_catalog_toks,
        "param_bloat_tokens": schema_bloat_toks,
        "pydantic_noise_tokens": pydantic_noise_toks,
        "output_schema_tokens": out_schema_toks,
        "param_count": len(props),
        "has_dynamic_markers": bool(_DYNAMIC_TEXT_RE.search(serialized)),
        "is_csharp": cs_flag,
        "documented_utilities": doc_utils,
    }


# ---------------------------------------------------------------------------
# Antigravity Transcript Merging & Tool Call Unwrapping
# ---------------------------------------------------------------------------

def read_jsonl_records(paths: list[Path]) -> list[tuple[int, dict[str, Any]]]:
    if not paths:
        return []
    combined_text = "".join(
        p.read_text(encoding="utf-8", errors="replace") for p in paths if p.is_file()
    )
    records: list[tuple[int, dict[str, Any]]] = []
    for line_no, raw_line in enumerate(combined_text.splitlines(), 1):
        s = raw_line.strip()
        if not s:
            continue
        try:
            obj = json.loads(s)
            if isinstance(obj, dict):
                records.append((line_no, obj))
        except json.JSONDecodeError:
            continue
    return records


def load_conversation_steps(conv_dir: Path) -> tuple[list[dict[str, Any]], str]:
    log_dir = conv_dir / ".system_generated" / "logs"

    compact_paths: list[Path] = []
    for p in (log_dir / "transcript.jsonl", conv_dir / "transcript.jsonl"):
        if p.is_file():
            compact_paths = [p]
            break
    if not compact_paths and (log_dir / "chunks" / "transcript").is_dir():
        compact_paths = sorted((log_dir / "chunks" / "transcript").glob("*.jsonl"))

    full_paths: list[Path] = []
    for p in (log_dir / "transcript_full.jsonl", conv_dir / "transcript_full.jsonl"):
        if p.is_file():
            full_paths = [p]
            break
    if not full_paths and (log_dir / "chunks" / "transcript_full").is_dir():
        full_paths = sorted((log_dir / "chunks" / "transcript_full").glob("*.jsonl"))

    compact_recs = read_jsonl_records(compact_paths)
    full_recs = read_jsonl_records(full_paths)

    if not compact_recs and not full_recs:
        msg_dir = conv_dir / "messages"
        if msg_dir.is_dir():
            msg_files = sorted(msg_dir.glob("*.json"))
            fallback_steps = []
            for idx, mf in enumerate(msg_files):
                try:
                    obj = json.loads(mf.read_text(encoding="utf-8", errors="replace"))
                    if isinstance(obj, dict):
                        obj.setdefault("step_index", idx)
                        fallback_steps.append(obj)
                except Exception:
                    continue
            if fallback_steps:
                return fallback_steps, "messages_json"
        return [], "none"

    by_step: dict[int, dict[str, Any]] = {}
    clipped_indices: set[int] = set()

    def score_record(rec: dict[str, Any], from_full: bool) -> tuple[int, int, int]:
        done = 1 if str(rec.get("status") or "").upper() == "DONE" else 0
        not_trunc = 0 if rec.get("truncated_fields") else 1
        size = len(str(rec.get("content") or "")) + len(json.dumps(rec.get("tool_calls") or []))
        return (done, not_trunc + (1 if from_full else 0), size)

    for line_no, rec in compact_recs:
        raw_idx = rec.get("step_index")
        idx = int(raw_idx) if isinstance(raw_idx, (int, float)) else (1_000_000 + line_no)
        if rec.get("truncated_fields"):
            clipped_indices.add(idx)
        if idx not in by_step or score_record(rec, False) >= score_record(by_step[idx], False):
            by_step[idx] = rec

    for line_no, rec in full_recs:
        raw_idx = rec.get("step_index")
        idx = int(raw_idx) if isinstance(raw_idx, (int, float)) else (2_000_000 + line_no)
        if idx not in by_step or score_record(rec, True) >= score_record(by_step[idx], False):
            by_step[idx] = rec

    merged: list[dict[str, Any]] = []
    for idx in sorted(by_step):
        item = dict(by_step[idx])
        if idx in clipped_indices or item.get("truncated_fields"):
            item["_was_clipped"] = True
        merged.append(item)

    return merged, "jsonl"


def parse_json_if_str(val: Any) -> Any:
    if isinstance(val, str):
        s = val.strip()
        if (s.startswith("{") and s.endswith("}")) or (s.startswith("[") and s.endswith("]")):
            try:
                return json.loads(s)
            except json.JSONDecodeError:
                return val
    return val


def get_ci(d: dict[str, Any], *keys: str) -> Any:
    low_map = {str(k).lower(): val for k, val in d.items()}
    for k in keys:
        if k.lower() in low_map:
            return low_map[k.lower()]
    return None


def server_matches(explicit_server: str | None, server_aliases: set[str]) -> bool:
    if not explicit_server or not server_aliases:
        return True
    es_norm = explicit_server.lower().replace("-", "_")
    for alias in server_aliases:
        al_norm = alias.lower().replace("-", "_")
        if al_norm in es_norm or es_norm in al_norm:
            return True
    return False


_TRUNC_TOOL_RE = re.compile(r'"(?:ToolName|tool_name|tool)"\s*:\s*"([^"]+)"', re.I)
_TRUNC_SRV_RE = re.compile(r'"(?:ServerName|server_name|server)"\s*:\s*"([^"]+)"', re.I)
_TRUNC_CODE_RE = re.compile(r'"(?:code_body|code|script|csharp|cs)"\s*:\s*"((?:\\.|[^"\\])*)"?', re.I)


def resolve_mcp_invocation(
    raw_tool_name: str,
    outer_args: dict[str, Any],
    outer_args_str: str,
    server_aliases: set[str],
    registered_map: dict[str, str],
    registered_prefixes: set[str],
) -> dict[str, Any] | None:
    if not raw_tool_name:
        return None
    low_raw = raw_tool_name.strip().lower()

    # 1. Lazy Schema Read (`view_file` / `read_file` on `/mcp/<server>/<tool>.json`)
    if low_raw in FILE_READ_TOOLS:
        path_val = str(
            get_ci(outer_args, "AbsolutePath", "TargetFile", "FilePath", "path", "file_path", "uri")
            or outer_args_str
        )
        p_norm = path_val.replace("\\", "/").lower()
        if "/mcp/" in p_norm and p_norm.endswith(".json"):
            stem = Path(p_norm).stem.lower()
            if stem in registered_map:
                return {"kind": "lazy_schema_read", "tool_name": registered_map[stem]}
            if server_aliases and any(a in p_norm for a in server_aliases):
                return {"kind": "lazy_schema_read", "tool_name": stem}
        return None

    # 2. Lazy Wrapper (`call_mcp_tool`) — supports both full dicts and clipped JSON strings
    if low_raw in MCP_WRAPPER_TOOLS:
        srv = get_ci(outer_args, "ServerName", "server_name", "server", "mcpServer", "backend")
        inner_tool = get_ci(outer_args, "ToolName", "tool_name", "tool", "name", "function")
        inner_args = get_ci(
            outer_args,
            "Arguments", "arguments", "argumentsCustom", "args", "input", "parameters", "params",
        )
        if not inner_tool and outer_args_str:
            m_t = _TRUNC_TOOL_RE.search(outer_args_str)
            if m_t:
                inner_tool = m_t.group(1)
            if not srv:
                m_s = _TRUNC_SRV_RE.search(outer_args_str)
                if m_s:
                    srv = m_s.group(1)
            if inner_args is None:
                m_c = _TRUNC_CODE_RE.search(outer_args_str)
                if m_c:
                    inner_args = {"code": m_c.group(1).encode("utf-8").decode("unicode_escape", errors="replace")}

        inner_args = parse_json_if_str(inner_args)
        inner_dict = inner_args if isinstance(inner_args, dict) else {}
        inner_str = (
            json.dumps(inner_args, separators=(",", ":"))
            if isinstance(inner_args, (dict, list))
            else str(inner_args or "")
        )

        if not inner_tool:
            return None
        t_cand = str(inner_tool).strip()
        t_low = t_cand.lower()

        if registered_map and t_low in registered_map:
            return {
                "kind": "mcp_call",
                "mode": "lazy",
                "tool_name": registered_map[t_low],
                "args_dict": inner_dict,
                "args_str": inner_str,
                "wire_args_str": outer_args_str,
            }
        if (srv and server_matches(str(srv), server_aliases)) or any(
            t_low.startswith(pref) for pref in registered_prefixes
        ):
            if not registered_map or (srv and server_matches(str(srv), server_aliases)):
                return {
                    "kind": "mcp_call",
                    "mode": "lazy",
                    "tool_name": t_cand,
                    "args_dict": inner_dict,
                    "args_str": inner_str,
                    "wire_args_str": outer_args_str,
                }
        return None

    if low_raw in BUILTIN_ANTIGRAVITY_TOOLS and low_raw not in registered_map:
        return None

    # 3. Direct / Eager Call (`mcp__<server>__<tool>`, `<server>:<tool>`, or `<tool>`)
    explicit_server: str | None = None
    candidate = raw_tool_name.strip()

    if candidate.startswith("mcp__"):
        parts = candidate.split("__")
        if len(parts) >= 3:
            explicit_server = parts[1]
            candidate = "__".join(parts[2:])
    elif ":" in candidate:
        explicit_server, candidate = candidate.split(":", 1)
    elif "/" in candidate:
        explicit_server, candidate = candidate.split("/", 1)
    elif candidate.startswith("mcp_"):
        rest = candidate[4:]
        for reg_low, reg_orig in registered_map.items():
            if rest.lower() == reg_low or rest.lower().endswith("_" + reg_low):
                explicit_server = rest[: -(len(reg_low) + 1)] if rest.lower() != reg_low else None
                candidate = reg_orig
                break

    c_low = candidate.lower()
    if registered_map:
        if c_low in registered_map:
            return {
                "kind": "mcp_call",
                "mode": "eager",
                "tool_name": registered_map[c_low],
                "args_dict": outer_args,
                "args_str": outer_args_str,
                "wire_args_str": outer_args_str,
            }
        for reg_low, reg_orig in registered_map.items():
            if low_raw.endswith("_" + reg_low) or low_raw.endswith("__" + reg_low):
                return {
                    "kind": "mcp_call",
                    "mode": "eager",
                    "tool_name": reg_orig,
                    "args_dict": outer_args,
                    "args_str": outer_args_str,
                    "wire_args_str": outer_args_str,
                }
        if explicit_server and server_matches(explicit_server, server_aliases) and server_aliases:
            return {
                "kind": "mcp_call",
                "mode": "eager",
                "tool_name": candidate,
                "args_dict": outer_args,
                "args_str": outer_args_str,
                "wire_args_str": outer_args_str,
            }
        return None

    if server_aliases:
        if (explicit_server and server_matches(explicit_server, server_aliases)) or any(
            a in low_raw for a in server_aliases
        ):
            return {
                "kind": "mcp_call",
                "mode": "eager",
                "tool_name": candidate,
                "args_dict": outer_args,
                "args_str": outer_args_str,
                "wire_args_str": outer_args_str,
            }
        return None

    if raw_tool_name.startswith(("mcp__", "mcp_")) or explicit_server:
        return {
            "kind": "mcp_call",
            "mode": "eager",
            "tool_name": candidate,
            "args_dict": outer_args,
            "args_str": outer_args_str,
            "wire_args_str": outer_args_str,
        }
    return None


def extract_outer_args(tc: dict[str, Any]) -> tuple[dict[str, Any], str]:
    raw = None
    for k in ("args", "arguments", "input", "parameters"):
        if k in tc and tc[k] is not None:
            raw = tc[k]
            break
    if raw is None and isinstance(tc.get("function"), dict):
        raw = tc["function"].get("arguments")

    parsed = parse_json_if_str(raw)
    if isinstance(parsed, dict):
        return parsed, json.dumps(parsed, separators=(",", ":"))
    if isinstance(raw, str):
        return {}, raw
    if parsed is not None:
        return {}, json.dumps(parsed, separators=(",", ":"))
    return {}, ""


# ---------------------------------------------------------------------------
# C# Payload Heuristics
# ---------------------------------------------------------------------------

_CSHARP_COMPILE_ERR_RE = re.compile(
    r"\bCS\d{4}\b|CompilationError|SyntaxError|does not contain a definition for|"
    r"cannot convert from|The name '[^']+' does not exist|No overload for method",
    re.IGNORECASE,
)
_SW_COM_ERR_RE = re.compile(
    r"COMException|HRESULT|0x800\w+|NullReferenceException|InvalidCastException|"
    r"Object reference not set|ActiveDoc is null|Failed to select|Rebuild error",
    re.IGNORECASE,
)
_CSHARP_CALL_RE = re.compile(r"(?:\b([A-Za-z_]\w*)\s*\.\s*)?([A-Za-z_]\w*)\s*\(")
_RAW_SW_API_HINTS = {
    "SelectByID2", "SelectByRay", "ClearSelection2", "FeatureExtrusion2",
    "FeatureExtrusion3", "FeatureCut4", "FeatureRevolve2", "InsertSketch2",
    "CreateCircle2", "CreateCircleByRadius2", "CreateLine", "CreateCornerRectangle",
    "CreateCenterRectangle", "AddDimension2", "Parameter", "EditRebuild3",
    "ForceRebuild3", "SaveAs3", "Save3", "OpenDoc6", "NewDocument", "AddMate5",
    "AddComponent5", "GetMassProperties2", "CreateMassProperty2", "Extension",
}


_SW_HELPER_CALLS = {
    "Select", "SelectRay", "SelectRayMm", "ClearSelection", "SketchOn",
    "LineMm", "LineIn", "LineM", "PolylineMm", "RectCenterMm", "RectCornerMm",
    "CircleMm", "Arc3PtMm", "SlotMm", "Dim", "MakeOffsetPlane",
    "MakeOffsetPlaneMm", "MakeOffsetPlaneIn", "ExtrudeBossM", "ExtrudeBossMm",
    "ExtrudeBossIn", "ExtrudeCutM", "ExtrudeCutMm", "ExtrudeCutIn",
    "FilletMm", "FilletIn", "ChamferMm", "ChamferIn", "SetParam", "SetParamMm",
    "SetParamIn", "GetParam", "GetParamMm", "Rebuild", "SuppressUiUpdates",
    "InsertSketchSafe", "DeleteSelectionSafe", "CreateCornerRectangleSafe",
    "CreateCenterRectangleSafe", "CreateSlot2D", "ProjectModelToSketch2D",
    "ProjectModelMmToSketch2D", "FindPlanarFace", "FindPartPlanarFace",
    "FindCylindricalFace", "MakeTransform", "MateEntities",
    "MateByPrincipalPlanes", "BatchDeleteFeatures", "BatchDeleteComponents",
    "BatchDeleteMates", "BatchDeleteMatesForComponents", "HideSketches",
    "SaveSilent", "FullyDefineActiveSketch", "AddSketchDimension",
    "UpsertDimensionEquation", "EditHoleWizardLocations",
    "BeginEditPartInAssembly", "AddInContextRelation",
    "ConvertEntitiesInContext", "EndEditPartInAssembly",
    "BuildSketchHealthSummary", "MoveComponentsToFolder", "TopComponents",
    "Activate", "MinimizeCefUiNoise",
}


def inspect_csharp_call(
    args_dict: dict[str, Any],
    args_str: str,
    res_text: str,
    is_err: bool,
    documented_utils: set[str],
) -> dict[str, Any]:
    code = ""
    for key in ("code_body", "code", "script", "csharp", "cs", "source", "snippet", "csharp_code"):
        val = get_ci(args_dict, key)
        if isinstance(val, str):
            code = val
            break
    if not code:
        str_vals = [val for val in args_dict.values() if isinstance(val, str) and (";" in val or "\n" in val)]
        if str_vals:
            code = max(str_vals, key=len)
        elif ";" in args_str or "using " in args_str:
            code = args_str

    lines = [ln for ln in code.splitlines() if ln.strip()]
    used_doc_utils: set[str] = set()
    swhelper_calls: Counter[str] = Counter()
    raw_sw_calls: Counter[str] = Counter()

    for m in _CSHARP_CALL_RE.finditer(code):
        receiver, method = m.group(1), m.group(2)
        if method in documented_utils:
            used_doc_utils.add(method)
        if receiver == "SwHelper" or method in _SW_HELPER_CALLS:
            label = f"SwHelper.{method}" if receiver == "SwHelper" else method
            swhelper_calls[label] += 1
        elif method in _RAW_SW_API_HINTS:
            label = f"{receiver}.{method}" if receiver else method
            raw_sw_calls[label] += 1

    has_graphics_guard = bool(
        re.search(r"EnableGraphicsUpdate|EnableFeatureTree|Lock\s*\(|SuppressUiUpdates", code)
    )
    err_kind = None
    if is_err or _CSHARP_COMPILE_ERR_RE.search(res_text) or _SW_COM_ERR_RE.search(res_text):
        if _CSHARP_COMPILE_ERR_RE.search(res_text):
            err_kind = "compile"
        elif _SW_COM_ERR_RE.search(res_text):
            err_kind = "com_runtime"
        else:
            err_kind = "other_error"

    return {
        "code_lines": len(lines),
        "code_tokens": estimate_tokens(code),
        "used_doc_utils": used_doc_utils,
        "swhelper_calls": swhelper_calls,
        "raw_sw_calls": raw_sw_calls,
        "has_graphics_guard": has_graphics_guard,
        "err_kind": err_kind,
    }


# ---------------------------------------------------------------------------
# Main Engine
# ---------------------------------------------------------------------------

def infer_common_tool_prefixes(tool_names: list[str]) -> set[str]:
    prefixes: Counter[str] = Counter()
    for n in tool_names:
        if "_" in n:
            prefixes[n.split("_", 1)[0].lower() + "_"] += 1
    return {p for p, c in prefixes.items() if c >= max(3, len(tool_names) // 3)}


def collect_following_result_steps(steps: list[dict[str, Any]], start_idx: int) -> list[int]:
    res_indices: list[int] = []
    for j in range(start_idx + 1, len(steps)):
        st_type = str(steps[j].get("type") or "").upper()
        if st_type in {"PLANNER_RESPONSE", "USER_INPUT"} or steps[j].get("source") == "USER_EXPLICIT":
            break
        if st_type in BOOKKEEPING_STEP_TYPES:
            continue
        res_indices.append(j)
    return res_indices


def run_analysis(args: argparse.Namespace) -> dict[str, Any]:
    warnings: list[str] = []
    schema_source = "none (trace-only mode)"
    registered_tools: list[dict[str, Any]] = []

    cfg_paths = [Path(args.mcp_config).expanduser()] if args.mcp_config else default_mcp_configs()
    matched_name, server_cfg, cfg_file, server_aliases, all_servers = find_server_in_configs(
        cfg_paths, args.server
    )
    server_label = matched_name or args.server or "(auto/all)"
    eager_cfg_names = extract_eager_tool_names(server_cfg)

    # 1. Load Registered Tools (Offline JSON or Live Probe)
    if args.tools_json:
        t_path = Path(args.tools_json).expanduser()
        raw_json = json.loads(t_path.read_text(encoding="utf-8"))
        registered_tools = raw_json.get("tools", raw_json) if isinstance(raw_json, dict) else raw_json
        schema_source = f"file:{t_path}"
    elif not args.skip_probe and matched_name and server_cfg:
        try:
            if "command" in server_cfg:
                registered_tools, probe_warns = probe_stdio_mcp_tools(server_cfg, args.probe_timeout)
            else:
                registered_tools, probe_warns = probe_http_mcp_tools(server_cfg, args.probe_timeout)
            warnings.extend(probe_warns)
            schema_source = f"live-probe:{matched_name} ({cfg_file})"
            if args.save_tools_json and registered_tools:
                out_p = Path(args.save_tools_json).expanduser()
                out_p.write_text(json.dumps({"tools": registered_tools}, indent=2), encoding="utf-8")
        except Exception as exc:
            warnings.append(
                f"Live MCP probe failed ({exc}). Pass --tools-json {args.baseline} for instant offline runs."
            )
    elif cfg_paths and all_servers and not args.skip_probe:
        warnings.append(
            f"Multiple servers in mcp_config ({', '.join(all_servers)}); pass --server <name>."
        )

    schema_by_tool: dict[str, dict[str, Any]] = {}
    registered_map: dict[str, str] = {}
    for t_def in registered_tools:
        if isinstance(t_def, dict) and t_def.get("name"):
            t_name = str(t_def["name"])
            info = analyze_tool_schema(t_def, is_eager=(t_name in eager_cfg_names))
            if args.csharp_tool and t_name.lower() == args.csharp_tool.lower():
                info["is_csharp"] = True
            schema_by_tool[t_name] = info
            registered_map[t_name.lower()] = t_name

    registered_prefixes = infer_common_tool_prefixes(list(schema_by_tool.keys()))

    # 2. Scan All Antigravity Brain Roots + Metadata DB
    conv_meta, extra_brains = load_conversation_metadata()
    brain_roots = (
        [Path(b).expanduser() for b in args.brain_dir]
        if args.brain_dir
        else default_brain_roots(extra_brains)
    )
    cutoff_dt: datetime | None = None
    if args.days and args.days > 0:
        cutoff_dt = datetime.now(timezone.utc) - timedelta(days=args.days)
    if getattr(args, "since", None):
        since_dt = parse_ts(args.since)
        if since_dt is None:
            raise ValueError(f"Invalid --since date '{args.since}'. Expected YYYY-MM-DD.")
        if cutoff_dt is None or since_dt > cutoff_dt:
            cutoff_dt = since_dt

    stats: dict[str, dict[str, Any]] = defaultdict(lambda: {
        "calls": 0,
        "eager_calls": 0,
        "lazy_calls": 0,
        "schema_reads": 0,
        "sessions": set(),
        "retries": 0,
        "errors": 0,
        "clipped": 0,
        "pretty_json_hits": 0,
        "args_tokens": [],
        "res_tokens": [],
        "compounded_args_tokens": 0,
        "compounded_res_tokens": 0,
        "thinking_tokens_before": [],
        "exec_sec": [],
        "llm_next_sec": [],
    })

    lazy_discovery_summary: dict[str, Any] = {
        "schema_read_calls": 0,
        "schema_read_turns": 0,
        "schema_read_tokens": 0,
        "compounded_schema_read_tokens": 0,
        "schema_read_sec": [],
        "tools_inspected": Counter(),
        "wrapper_overhead_tokens": 0,
    }

    csharp_summary: dict[str, Any] = {
        "tool_names": set(),
        "calls": 0,
        "sessions": set(),
        "code_lines": [],
        "code_tokens": [],
        "compounded_code_tokens": 0,
        "compile_errors": 0,
        "com_runtime_errors": 0,
        "other_errors": 0,
        "rescues_after_tool_error": 0,
        "rescued_tools": Counter(),
        "used_doc_utils": Counter(),
        "max_doc_utils_in_single_session": 0,
        "swhelper_calls": Counter(),
        "raw_sw_calls": Counter(),
        "heavy_unguarded_calls": 0,
    }

    bigrams: Counter[tuple[str, str]] = Counter()
    out_degree: Counter[str] = Counter()
    streak_3plus: Counter[str] = Counter()
    all_thinking_samples: list[int] = []

    brain_folders_seen = 0
    artifact_only_folders = 0
    total_transcripts = 0
    seen_conv_ids: set[str] = set()
    session_details: list[dict[str, Any]] = []

    raw_guard_patterns = [re.escape(p) for p in registered_prefixes] + [
        re.escape(a) for a in server_aliases if len(a) >= 4
    ]
    raw_guard_re = re.compile("|".join(raw_guard_patterns), re.IGNORECASE) if raw_guard_patterns else None

    for root in brain_roots:
        if not root.is_dir():
            continue
        root_label = root.parent.name
        for conv_dir in sorted(root.iterdir()):
            if not conv_dir.is_dir() or conv_dir.name.startswith("."):
                continue
            if conv_dir.name in seen_conv_ids:
                continue

            if cutoff_dt:
                try:
                    mtime = datetime.fromtimestamp(conv_dir.stat().st_mtime, tz=timezone.utc)
                    if mtime < cutoff_dt:
                        continue
                except OSError:
                    pass

            brain_folders_seen += 1
            steps, _ = load_conversation_steps(conv_dir)
            if not steps:
                artifact_only_folders += 1
                continue

            seen_conv_ids.add(conv_dir.name)
            total_transcripts += 1
            session_id = conv_dir.name

            planner_turns_after = [0] * len(steps)
            running_planner_turns = 0
            for idx in range(len(steps) - 1, -1, -1):
                planner_turns_after[idx] = running_planner_turns
                if str(steps[idx].get("type") or "").upper() == "PLANNER_RESPONSE":
                    running_planner_turns += 1

            session_mcp_seq: list[tuple[str, bool]] = []
            session_csharp_utils: set[str] = set()
            session_eager_calls = 0
            session_lazy_calls = 0
            session_schema_reads = 0
            session_cs_calls = 0
            session_input_tok = 0
            session_cache_tok = 0
            session_output_tok = 0
            session_first_ts: datetime | None = None
            raw_tc_mentions: list[str] = []

            for i, step in enumerate(steps):
                st_ts = parse_ts(step.get("created_at") or step.get("timestamp"))
                if st_ts and session_first_ts is None:
                    session_first_ts = st_ts

                if str(step.get("type") or "").upper() == "PLANNER_RESPONSE":
                    session_input_tok += int(step.get("input_tokens") or 0)
                    session_cache_tok += int(step.get("cache_read_tokens") or 0)
                    session_output_tok += int(step.get("output_tokens") or 0)

                t_calls = step.get("tool_calls") or step.get("toolCalls") or []
                if not t_calls:
                    continue

                if raw_guard_re:
                    non_builtin_tcs = [
                        c for c in t_calls
                        if isinstance(c, dict)
                        and str(c.get("name") or (c.get("function") or {}).get("name") or "").strip().lower()
                        not in (BUILTIN_ANTIGRAVITY_TOOLS - MCP_WRAPPER_TOOLS)
                    ]
                    if non_builtin_tcs:
                        tc_blob = json.dumps(non_builtin_tcs)
                        if raw_guard_re.search(tc_blob):
                            raw_tc_mentions.append(
                                f"step={step.get('step_index')} calls={[c.get('name') for c in non_builtin_tcs]}"
                            )

                think_toks = estimate_tokens(step.get("thinking"))
                per_call_think = think_toks // max(1, len(t_calls))
                following_results = collect_following_result_steps(steps, i)
                shared_batch_result = len(following_results) == 1 and len(t_calls) > 1

                turn_had_schema_read = False
                matched_in_turn: list[str] = []
                last_res_ts: datetime | None = None

                for offset, tc in enumerate(t_calls):
                    if not isinstance(tc, dict):
                        continue
                    raw_name = str(
                        tc.get("name") or (tc.get("function") or {}).get("name") or ""
                    )
                    outer_dict, outer_str = extract_outer_args(tc)
                    resolved = resolve_mcp_invocation(
                        raw_tool_name=raw_name,
                        outer_args=outer_dict,
                        outer_args_str=outer_str,
                        server_aliases=server_aliases,
                        registered_map=registered_map,
                        registered_prefixes=registered_prefixes,
                    )
                    if not resolved:
                        continue

                    res_idx: int | None = None
                    if shared_batch_result:
                        res_idx = following_results[0]
                    elif offset < len(following_results):
                        res_idx = following_results[offset]

                    res_text = ""
                    res_ts: datetime | None = None
                    was_clipped = False
                    res_step: dict[str, Any] = {}
                    if res_idx is not None:
                        res_step = steps[res_idx]
                        res_text = str(res_step.get("content") or res_step.get("output") or "")
                        was_clipped = bool(res_step.get("_was_clipped") or res_step.get("truncated_fields"))
                        step_out_file = (
                            conv_dir / "steps" / str(res_step.get("step_index", "")) / "output.txt"
                        )
                        if was_clipped and step_out_file.is_file():
                            try:
                                res_text = step_out_file.read_text(encoding="utf-8", errors="replace")
                            except OSError:
                                pass
                        res_ts = parse_ts(res_step.get("created_at") or res_step.get("timestamp"))
                        if res_ts:
                            last_res_ts = res_ts

                    if resolved["kind"] == "lazy_schema_read":
                        t_inspected = resolved["tool_name"]
                        stats[t_inspected]["schema_reads"] += 1
                        lazy_discovery_summary["schema_read_calls"] += 1
                        lazy_discovery_summary["tools_inspected"][t_inspected] += 1
                        session_schema_reads += 1
                        turn_had_schema_read = True
                        r_toks = estimate_tokens(res_text) // (len(t_calls) if shared_batch_result else 1)
                        lazy_discovery_summary["schema_read_tokens"] += r_toks
                        if res_idx is not None:
                            lazy_discovery_summary["compounded_schema_read_tokens"] += (
                                r_toks * planner_turns_after[res_idx]
                            )
                        if st_ts and res_ts and res_ts >= st_ts:
                            lazy_discovery_summary["schema_read_sec"].append(
                                (res_ts - st_ts).total_seconds()
                            )
                        continue

                    canon_name = resolved["tool_name"]
                    mode = resolved["mode"]
                    args_dict = resolved["args_dict"]
                    args_str = resolved["args_str"]
                    wire_args_str = resolved["wire_args_str"]

                    matched_in_turn.append(canon_name)
                    all_thinking_samples.append(per_call_think)

                    wire_toks = estimate_tokens(wire_args_str)
                    inner_toks = estimate_tokens(args_str)
                    if mode == "lazy":
                        session_lazy_calls += 1
                        lazy_discovery_summary["wrapper_overhead_tokens"] += max(0, wire_toks - inner_toks)
                    else:
                        session_eager_calls += 1

                    s = stats[canon_name]
                    s["calls"] += 1
                    s["lazy_calls" if mode == "lazy" else "eager_calls"] += 1
                    s["sessions"].add(session_id)
                    s["args_tokens"].append(wire_toks)
                    s["compounded_args_tokens"] += wire_toks * planner_turns_after[i]
                    s["thinking_tokens_before"].append(per_call_think)

                    if session_mcp_seq and session_mcp_seq[-1][0] == canon_name:
                        s["retries"] += 1

                    is_err = False
                    if res_idx is not None:
                        if was_clipped:
                            s["clipped"] += 1
                        res_toks = estimate_tokens(res_text) // (len(t_calls) if shared_batch_result else 1)
                        s["res_tokens"].append(res_toks)
                        s["compounded_res_tokens"] += res_toks * planner_turns_after[res_idx]

                        if '\n  "' in res_text or '\n    "' in res_text:
                            s["pretty_json_hits"] += 1

                        status_str = str(res_step.get("status") or "").upper()
                        if (
                            status_str in {"ERROR", "INVALID", "FAILED"}
                            or res_step.get("error")
                            or re.search(
                                r"\b(?:traceback|exception|error:|hresult|invalidarguments)\b",
                                res_text[:800],
                                re.I,
                            )
                        ):
                            is_err = True
                            s["errors"] += 1

                        if st_ts and res_ts and res_ts > st_ts:
                            s["exec_sec"].append((res_ts - st_ts).total_seconds())

                    t_schema = schema_by_tool.get(canon_name)
                    tool_is_cs = (
                        (t_schema and t_schema["is_csharp"])
                        or (args.csharp_tool and canon_name.lower() == args.csharp_tool.lower())
                        or is_csharp_tool(canon_name)
                    )
                    if tool_is_cs:
                        session_cs_calls += 1
                        doc_utils = t_schema["documented_utilities"] if t_schema else set()
                        cs_info = inspect_csharp_call(args_dict, args_str, res_text, is_err, doc_utils)
                        csharp_summary["tool_names"].add(canon_name)
                        csharp_summary["calls"] += 1
                        csharp_summary["sessions"].add(session_id)
                        csharp_summary["code_lines"].append(cs_info["code_lines"])
                        csharp_summary["code_tokens"].append(cs_info["code_tokens"])
                        csharp_summary["compounded_code_tokens"] += (
                            cs_info["code_tokens"] * planner_turns_after[i]
                        )
                        for u in cs_info["used_doc_utils"]:
                            csharp_summary["used_doc_utils"][u] += 1
                            session_csharp_utils.add(u)
                        csharp_summary["swhelper_calls"].update(cs_info["swhelper_calls"])
                        csharp_summary["raw_sw_calls"].update(cs_info["raw_sw_calls"])
                        if cs_info["code_lines"] >= 20 and not cs_info["has_graphics_guard"]:
                            csharp_summary["heavy_unguarded_calls"] += 1
                        if cs_info["err_kind"] == "compile":
                            csharp_summary["compile_errors"] += 1
                            if not is_err:
                                s["errors"] += 1
                                is_err = True
                        elif cs_info["err_kind"] == "com_runtime":
                            csharp_summary["com_runtime_errors"] += 1
                            if not is_err:
                                s["errors"] += 1
                                is_err = True
                        elif cs_info["err_kind"] == "other_error":
                            csharp_summary["other_errors"] += 1

                        if session_mcp_seq and session_mcp_seq[-1][1] and session_mcp_seq[-1][0] != canon_name:
                            csharp_summary["rescues_after_tool_error"] += 1
                            csharp_summary["rescued_tools"][session_mcp_seq[-1][0]] += 1

                    session_mcp_seq.append((canon_name, is_err))

                if turn_had_schema_read and not matched_in_turn:
                    lazy_discovery_summary["schema_read_turns"] += 1

                if matched_in_turn and last_res_ts:
                    for nxt_idx in range(i + 1, len(steps)):
                        if str(steps[nxt_idx].get("type") or "").upper() == "PLANNER_RESPONSE":
                            nxt_ts = parse_ts(steps[nxt_idx].get("created_at") or steps[nxt_idx].get("timestamp"))
                            if nxt_ts and nxt_ts >= last_res_ts:
                                delta = (nxt_ts - last_res_ts).total_seconds()
                                for m_name in matched_in_turn:
                                    stats[m_name]["llm_next_sec"].append(delta)
                            break

            if raw_tc_mentions and not session_mcp_seq and not session_schema_reads:
                warnings.append(
                    f"Session {session_id[:12]} ({root_label}) matched keyword in tool_calls "
                    f"but parsed 0 MCP calls -> {raw_tc_mentions[0]}"
                )

            if session_mcp_seq or session_schema_reads:
                csharp_summary["max_doc_utils_in_single_session"] = max(
                    csharp_summary["max_doc_utils_in_single_session"],
                    len(session_csharp_utils),
                )
                m_info = conv_meta.get(session_id, {})
                title = m_info.get("title") or ""
                if not title and m_info.get("agent_name"):
                    title = f"[subagent:{m_info['agent_name']}]"
                tot_prompt = session_input_tok + session_cache_tok
                cache_pct = (session_cache_tok / tot_prompt * 100.0) if tot_prompt > 0 else 0.0

                session_details.append({
                    "session_id": session_id,
                    "title": title,
                    "root": root_label,
                    "date": session_first_ts.strftime("%Y-%m-%d %H:%M") if session_first_ts else "unknown",
                    "planner_turns": running_planner_turns,
                    "mcp_calls": len(session_mcp_seq),
                    "eager_calls": session_eager_calls,
                    "lazy_calls": session_lazy_calls,
                    "schema_reads": session_schema_reads,
                    "csharp_calls": session_cs_calls,
                    "distinct_tools": len({x[0] for x in session_mcp_seq}),
                    "input_tokens": session_input_tok,
                    "cache_read_tokens": session_cache_tok,
                    "output_tokens": session_output_tok,
                    "cache_hit_pct": cache_pct,
                })

                names_only = [x[0] for x in session_mcp_seq]
                for a, b in zip(names_only, names_only[1:]):
                    bigrams[(a, b)] += 1
                    out_degree[a] += 1

                run_len = 1
                for k in range(1, len(session_mcp_seq)):
                    prev_name, prev_err = session_mcp_seq[k - 1]
                    cur_name, cur_err = session_mcp_seq[k]
                    if cur_name == prev_name and not prev_err and not cur_err:
                        run_len += 1
                    else:
                        if run_len >= 3:
                            streak_3plus[prev_name] += 1
                        run_len = 1
                if len(session_mcp_seq) >= 3 and run_len >= 3:
                    streak_3plus[session_mcp_seq[-1][0]] += 1

    session_details.sort(key=lambda d: d["date"], reverse=True)
    active_mcp_sessions = len(session_details)
    total_planner_turns = sum(d["planner_turns"] for d in session_details)
    turn_counts = [d["planner_turns"] for d in session_details]

    disclosure_report = build_progressive_disclosure_model(
        schema_by_tool=schema_by_tool,
        stats=stats,
        lazy_discovery=lazy_discovery_summary,
        csharp_summary=csharp_summary,
        active_sessions=active_mcp_sessions,
        total_planner_turns=total_planner_turns,
    )

    symptoms = detect_all_symptoms(
        schema_by_tool=schema_by_tool,
        stats=stats,
        lazy_discovery=lazy_discovery_summary,
        csharp_summary=csharp_summary,
        disclosure=disclosure_report,
        bigrams=bigrams,
        out_degree=out_degree,
        streak_3plus=streak_3plus,
        all_thinking_samples=all_thinking_samples,
    )

    baseline_comparison: dict[str, Any] | None = None
    base_tools_path = getattr(args, "baseline_tools_json", None)
    if base_tools_path and schema_by_tool:
        bp = Path(base_tools_path).expanduser()
        if bp.is_file():
            raw_b = json.loads(bp.read_text(encoding="utf-8"))
            b_list = raw_b.get("tools", raw_b) if isinstance(raw_b, dict) else raw_b
            b_map = {
                str(t["name"]): analyze_tool_schema(t, is_eager=False)
                for t in b_list
                if isinstance(t, dict) and t.get("name")
            }
            live_raw_tok = sum(v["total_tokens"] for v in schema_by_tool.values())
            live_noise_tok = sum(v["pydantic_noise_tokens"] for v in schema_by_tool.values())
            live_eager_tok = sum(v["total_tokens"] for v in schema_by_tool.values() if v["is_eager"])
            base_raw_tok = sum(v["total_tokens"] for v in b_map.values())
            base_noise_tok = sum(v["pydantic_noise_tokens"] for v in b_map.values())
            cs_stats = stats.get(args.csharp_tool) or {}
            cs_exec_med = median(cs_stats["exec_sec"]) if cs_stats.get("exec_sec") else None
            cs_err_rate = (
                (cs_stats["errors"] / cs_stats["calls"] * 100.0)
                if cs_stats.get("calls", 0) > 0
                else None
            )
            reads_per_sess = (
                lazy_discovery_summary["schema_read_calls"] / active_mcp_sessions
                if active_mcp_sessions > 0
                else 0.0
            )
            baseline_comparison = {
                "baseline_path": str(bp),
                "baseline_tools": len(b_map),
                "current_tools": len(schema_by_tool),
                "baseline_raw_tokens": base_raw_tok,
                "current_raw_tokens": live_raw_tok,
                "eager_count": sum(1 for v in schema_by_tool.values() if v["is_eager"]),
                "eager_l0_tokens_per_turn": live_eager_tok,
                "baseline_noise_tokens": base_noise_tok,
                "current_noise_tokens": live_noise_tok,
                "schema_reads_per_session": round(reads_per_sess, 2),
                "csharp_median_exec_sec": round(cs_exec_med, 2) if cs_exec_med is not None else None,
                "csharp_error_rate_pct": round(cs_err_rate, 1) if cs_err_rate is not None else None,
            }

    next_pass_candidates: dict[str, Any] = {
        "promote_lazy_to_eager": [],
        "demote_eager_to_lazy": [],
        "still_clipping": [],
        "raw_com_to_wrap": [],
    }
    if active_mcp_sessions > 0:
        for t_name, sch in sorted(schema_by_tool.items()):
            st = stats.get(t_name)
            calls = int(st["calls"]) if st else 0
            sess_cnt = len(st["sessions"]) if st else 0
            sess_ratio = sess_cnt / active_mcp_sessions
            if not sch["is_eager"] and calls >= 5 and sess_ratio >= 0.5:
                next_pass_candidates["promote_lazy_to_eager"].append({
                    "tool": t_name, "calls": calls, "sessions": sess_cnt, "session_pct": round(sess_ratio * 100.0, 1)
                })
            if sch["is_eager"] and calls == 0:
                next_pass_candidates["demote_eager_to_lazy"].append(t_name)
    for t_name, st in sorted(stats.items()):
        if st["clipped"] > 0:
            next_pass_candidates["still_clipping"].append({"tool": t_name, "clipped": int(st["clipped"])})
    for raw_api, cnt in csharp_summary["raw_sw_calls"].most_common():
        if cnt >= 10:
            next_pass_candidates["raw_com_to_wrap"].append({"api": raw_api, "count": int(cnt)})

    return {
        "server_name": server_label,
        "schema_source": schema_source,
        "brain_roots_scanned": [str(r) for r in brain_roots],
        "brain_folders_seen": brain_folders_seen,
        "artifact_only_folders": artifact_only_folders,
        "warnings": warnings,
        "total_transcripts": total_transcripts,
        "active_mcp_sessions": active_mcp_sessions,
        "total_active_turns": total_planner_turns,
        "median_turns_per_session": int(median(turn_counts)) if turn_counts else 0,
        "session_details": session_details,
        "schema_by_tool": schema_by_tool,
        "stats": stats,
        "lazy_discovery": lazy_discovery_summary,
        "csharp_summary": csharp_summary,
        "disclosure": disclosure_report,
        "bigrams": bigrams,
        "out_degree": out_degree,
        "streak_3plus": streak_3plus,
        "symptoms": symptoms,
        "baseline_comparison": baseline_comparison,
        "next_pass_candidates": next_pass_candidates,
    }


# ---------------------------------------------------------------------------
# Antigravity-Aware Eager/Lazy + 4-Tier Progressive Disclosure Model
# ---------------------------------------------------------------------------

def build_progressive_disclosure_model(
    schema_by_tool: dict[str, dict[str, Any]],
    stats: dict[str, dict[str, Any]],
    lazy_discovery: dict[str, Any],
    csharp_summary: dict[str, Any],
    active_sessions: int,
    total_planner_turns: int,
) -> dict[str, Any]:
    if not schema_by_tool:
        return {"enabled": False}

    eff_turns = max(1, total_planner_turns)
    eff_sessions = max(1, active_sessions)

    total_calls_all = sum(s["calls"] for s in stats.values())
    total_lazy_calls = sum(s["lazy_calls"] for s in stats.values())
    mostly_lazy_mode = (total_lazy_calls > 0) or (
        not any(sch["is_eager"] for sch in schema_by_tool.values()) and total_calls_all == 0
    )

    per_tool_rows: list[dict[str, Any]] = []
    dead_tools: list[str] = []
    dormant_tools: list[str] = []
    promote_to_eager: list[str] = []
    ghost_tools = [t for t in stats if t not in schema_by_tool and stats[t]["calls"] > 0]

    has_csharp_runner = any(sch["is_csharp"] for sch in schema_by_tool.values()) or bool(
        csharp_summary["tool_names"]
    )

    raw_wire_sum = sum(sch["total_tokens"] for sch in schema_by_tool.values())
    total_pydantic_noise = sum(sch["pydantic_noise_tokens"] for sch in schema_by_tool.values())

    actual_static_per_turn = 0
    optimized_l0_per_turn = 95

    for name, sch in schema_by_tool.items():
        st = stats.get(name)
        calls = int(st["calls"]) if st else 0
        lazy_c = int(st["lazy_calls"]) if st else 0
        eager_c = int(st["eager_calls"]) if st else 0
        sch_reads = int(st["schema_reads"]) if st else 0
        sess_used = len(st["sessions"]) if st else 0
        sess_rate = sess_used / eff_sessions if active_sessions > 0 else 0.0

        tool_ran_eager = sch["is_eager"] or (eager_c > lazy_c and eager_c > 0)
        per_turn_cost_now = (
            sch["total_tokens"]
            if (tool_ran_eager and not mostly_lazy_mode)
            else (sch["total_tokens"] if sch["is_eager"] else 16)
        )
        actual_static_per_turn += per_turn_cost_now

        schema_read_cost = sch["total_tokens"] * sch_reads * max(1, (eff_turns // eff_sessions) // 2)
        actual_tax_paid = int((per_turn_cost_now * eff_turns) + schema_read_cost)

        if calls == 0:
            dead_tools.append(name)
            tier_rec = "DEMOTE_TO_CSHARP_OR_GATE" if has_csharp_runner else "ENV_GATE_OR_REMOVE"
        elif sch["is_csharp"]:
            promote_to_eager.append(name)
            tier_rec = "SLIM_SCHEMA_+_EAGER_L0 (C#)"
            optimized_l0_per_turn += min(160, max(110, sch["l0_core_tokens"]))
        elif sess_rate >= 0.30 or calls >= 4:
            promote_to_eager.append(name)
            tier_rec = "SLIM_PRM_+_PROMOTE_EAGER"
            optimized_l0_per_turn += min(190, sch["l0_core_tokens"] + 35)
        elif sess_rate < 0.15 and calls <= 1:
            dormant_tools.append(name)
            tier_rec = "DEMOTE_TO_CSHARP_HELPER" if has_csharp_runner else "KEEP_LAZY_SLIM"
            optimized_l0_per_turn += 0 if has_csharp_runner else 16
        else:
            tier_rec = "KEEP_LAZY_SLIM_PRM"
            optimized_l0_per_turn += 16

        per_tool_rows.append({
            "name": name,
            "schema_tokens": int(sch["total_tokens"]),
            "l0_core": int(sch["l0_core_tokens"]),
            "l1_rules": int(sch["l1_rules_tokens"]),
            "l2_catalog": int(sch["l2_catalog_tokens"]),
            "param_bloat": int(sch["param_bloat_tokens"]),
            "pydantic_noise": int(sch["pydantic_noise_tokens"]),
            "calls": calls,
            "lazy_calls": lazy_c,
            "eager_calls": eager_c,
            "schema_reads": sch_reads,
            "sessions": sess_used,
            "session_rate": sess_rate,
            "actual_tax_paid": actual_tax_paid,
            "tier_recommendation": tier_rec,
            "is_csharp": sch["is_csharp"],
        })

    per_tool_rows.sort(key=lambda r: r["schema_tokens"], reverse=True)

    actual_total_schema_cost = int(
        actual_static_per_turn * eff_turns
        + lazy_discovery["compounded_schema_read_tokens"]
        + lazy_discovery["wrapper_overhead_tokens"]
    )
    eager_if_all_loaded_cost = int(raw_wire_sum * eff_turns)
    projected_tiered_total = int((optimized_l0_per_turn * eff_turns) + (350 * eff_sessions))

    all_doc_utils: set[str] = set()
    cs_schema_tokens = 0
    for sch in schema_by_tool.values():
        if sch["is_csharp"]:
            all_doc_utils |= sch["documented_utilities"]
            cs_schema_tokens += sch["total_tokens"]
    used_utils = set(csharp_summary["used_doc_utils"].keys())

    return {
        "enabled": True,
        "registered_count": len(schema_by_tool),
        "mostly_lazy_mode": mostly_lazy_mode,
        "raw_wire_sum": int(raw_wire_sum),
        "total_pydantic_noise": int(total_pydantic_noise),
        "dead_tools": dead_tools,
        "dormant_tools": dormant_tools,
        "promote_to_eager": promote_to_eager,
        "ghost_tools": ghost_tools,
        "actual_static_per_turn": int(actual_static_per_turn),
        "optimized_l0_per_turn": int(optimized_l0_per_turn),
        "actual_total_schema_cost": actual_total_schema_cost,
        "eager_if_all_loaded_cost": eager_if_all_loaded_cost,
        "projected_tiered_total": projected_tiered_total,
        "cs_schema_tokens": int(cs_schema_tokens),
        "cs_documented_utils": sorted(all_doc_utils),
        "cs_unused_doc_utils": sorted(all_doc_utils - used_utils),
        "per_tool_rows": per_tool_rows,
    }


# ---------------------------------------------------------------------------
# Automated Symptom Detector ([S1] - [S11])
# ---------------------------------------------------------------------------

def detect_all_symptoms(
    schema_by_tool: dict[str, dict[str, Any]],
    stats: dict[str, dict[str, Any]],
    lazy_discovery: dict[str, Any],
    csharp_summary: dict[str, Any],
    disclosure: dict[str, Any],
    bigrams: Counter[tuple[str, str]],
    out_degree: Counter[str],
    streak_3plus: Counter[str],
    all_thinking_samples: list[int],
) -> list[dict[str, str]]:
    findings: list[dict[str, str]] = []
    baseline_think = median(all_thinking_samples) if all_thinking_samples else 150

    total_lazy = sum(s["lazy_calls"] for s in stats.values())
    if lazy_discovery["schema_read_calls"] > 0 or total_lazy > 0:
        promo = ", ".join(f"`{t}`" for t in (disclosure.get("promote_to_eager") or [])[:6])
        findings.append({
            "id": "S11",
            "severity": "CRITICAL" if lazy_discovery["schema_read_turns"] >= 3 else "HIGH",
            "title": "Antigravity Lazy-Tool Discovery Penalty (`view_file` + `call_mcp_tool` Extra Turns)",
            "evidence": (
                f"{total_lazy} MCP calls went through `call_mcp_tool`; the agent spent "
                f"{lazy_discovery['schema_read_turns']} extra LLM turn(s) reading "
                f"{lazy_discovery['schema_read_calls']} `.json` schema files "
                f"({lazy_discovery['schema_read_tokens']:,} raw tok / "
                f"{lazy_discovery['compounded_schema_read_tokens']:,} compounded tok)."
            ),
            "fix": (
                "Slim your top high-frequency tools to ~140-180 tokens each and mark ONLY those "
                f"core tools `\"eager\": true` under `tools` in `mcp_config.json` (especially {promo or '`sw_execute_csharp`'}). "
                "That eliminates the `view_file` schema-inspection turn AND avoids `call_mcp_tool` nested-arg bugs "
                "without paying the 30,034 tok/turn penalty of making all 54 tools eager."
            ),
        })

    chatty_pairs = []
    for (a, b), count in bigrams.most_common(15):
        if a != b and count >= 3:
            prob = count / max(1, out_degree[a])
            if prob >= 0.45:
                chatty_pairs.append(f"`{a} -> {b}` ({count}x, {prob:.0%} follow-rate)")
    if chatty_pairs:
        findings.append({
            "id": "S1",
            "severity": "HIGH",
            "title": "Chatty N+1 Tool Chains Forcing Extra LLM Round-Trips",
            "evidence": "; ".join(chatty_pairs[:5]),
            "fix": (
                "Collapse tightly coupled CAD sequences (e.g. sketch -> extrude, open -> inspect, "
                "or feature creation -> viewport capture) by returning summary state + updated bounding box "
                "directly inside mutation responses, or batching multi-feature sequences in `sw_execute_csharp`."
            ),
        })

    if streak_3plus:
        loops = [f"`{t}` ({cnt} serial 3+ streaks)" for t, cnt in streak_3plus.most_common(5)]
        findings.append({
            "id": "S2",
            "severity": "HIGH",
            "title": "Missing Batch Interface (3+ Consecutive Calls to Same Tool)",
            "evidence": ", ".join(loops),
            "fix": (
                "Accept batch arrays (`items: list[...]` / `operations: list[...]`) on these tools, "
                "or instruct the agent in `SKILL.md` to use `sw_execute_csharp` whenever performing "
                ">2 repetitive sketch/mate/component edits."
            ),
        })

    bloated = []
    for name, s in stats.items():
        if s["calls"] == 0:
            continue
        med_res = int(median(s["res_tokens"])) if s["res_tokens"] else 0
        total_comp = int(s["compounded_res_tokens"] + s["compounded_args_tokens"])
        if s["clipped"] > 0 or med_res > 800 or total_comp > 20_000:
            bloated.append(
                f"`{name}` (med_out={med_res} tok, compounded={total_comp:,} tok, clipped={s['clipped']}x)"
            )
    if bloated:
        findings.append({
            "id": "S3",
            "severity": "CRITICAL",
            "title": "Compounded Context Bloat / Antigravity Output Clipping",
            "evidence": "; ".join(bloated[:5]),
            "fix": (
                "Default inspection tools and `sw_execute_csharp` stdout to compact summaries. "
                "Write large payloads (>2 KB feature trees, joint/clearance matrices, BOMs) to disk "
                "and return a 10-line summary + file path."
            ),
        })

    think_spikes = []
    for name, s in stats.items():
        if s["calls"] >= 2 and s["thinking_tokens_before"]:
            med_t = int(median(s["thinking_tokens_before"]))
            if med_t >= max(350, int(baseline_think * 1.75)):
                think_spikes.append(f"`{name}` (med_think={med_t} vs {int(baseline_think)} median)")
    if think_spikes:
        findings.append({
            "id": "S4",
            "severity": "MEDIUM",
            "title": "Pre-Call Thinking Spikes (Tool Overlap / Parameter Complexity)",
            "evidence": "; ".join(think_spikes[:5]),
            "fix": (
                "High reasoning tokens before calling these tools indicate overlapping tool choices "
                "(54 specialized tools vs `sw_execute_csharp`) or complex nested parameter schemas. "
                "Document clear routing rules in `SKILL.md` and flatten deeply nested input schemas."
            ),
        })

    flaky = []
    for name, s in stats.items():
        if s["calls"] >= 2 and (s["errors"] / s["calls"] >= 0.25 or s["retries"] >= 2):
            flaky.append(f"`{name}` ({s['errors']}/{s['calls']} err, {s['retries']} retries)")
    rescue_note = ""
    if csharp_summary["rescues_after_tool_error"] > 0:
        top_rescued = ", ".join(
            f"`{t}` ({c}x)" for t, c in csharp_summary["rescued_tools"].most_common(3)
        )
        rescue_note = (
            f" | `sw_execute_csharp` rescued failed dedicated tools "
            f"{csharp_summary['rescues_after_tool_error']}x ({top_rescued})"
        )
    if flaky or rescue_note:
        findings.append({
            "id": "S5",
            "severity": "HIGH",
            "title": "Error/Retry Loops & C# Fallback Rescues",
            "evidence": ("; ".join(flaky[:5]) or "Tool error -> C# fallback") + rescue_note,
            "fix": (
                f"C# errors split into {csharp_summary['compile_errors']} Roslyn compile vs "
                f"{csharp_summary['com_runtime_errors']} SolidWorks COM runtime errors. "
                "Inject fuzzy-matched helper signatures on CS0117/CS1061 compile misses (Level 3 JIT disclosure), "
                "and either fix or retire dedicated tools that fail and force C# rewrites."
            ),
        })

    slow = []
    for name, s in stats.items():
        if s["exec_sec"]:
            med_e = median(s["exec_sec"])
            p95_e = pct(s["exec_sec"], 0.95)
            if med_e >= 2.0 or p95_e >= 5.0:
                slow.append(f"`{name}` (med={med_e:.2f}s, p95={p95_e:.2f}s)")
    if slow or csharp_summary["heavy_unguarded_calls"] > 0:
        guard_msg = (
            f" | {csharp_summary['heavy_unguarded_calls']} multi-line C# scripts lacked "
            "`EnableGraphicsUpdate=false` / `EnableFeatureTree=false`"
            if csharp_summary["heavy_unguarded_calls"]
            else ""
        )
        findings.append({
            "id": "S6",
            "severity": "HIGH",
            "title": "Slow SolidWorks COM / C# Execution Latency",
            "evidence": ("; ".join(slow[:5]) or "Unguarded multi-feature C# rebuilds") + guard_msg,
            "fix": (
                "Wrap C# execution in a server-side scope that suppresses `EnableGraphicsUpdate` and "
                "`EnableFeatureTree`, running `EditRebuild3()` once in `finally`, and pre-compile "
                "C# utility classes into an in-memory DLL instead of re-parsing helper source per call."
            ),
        })

    if disclosure.get("enabled"):
        dead = disclosure["dead_tools"]
        dormant = disclosure["dormant_tools"]
        if len(dead) >= 10 or dormant:
            findings.append({
                "id": "S7",
                "severity": "HIGH",
                "title": "Oversized 54-Tool Surface (Unused & Niche Specialized CAD Tools)",
                "evidence": (
                    f"{len(dead)}/{disclosure['registered_count']} tools had 0 calls across scanned CAD sessions; "
                    f"{len(dormant)} were single-use niche tools."
                ),
                "fix": (
                    "Group niche workflows (SendCutSend `sw_*_scs_*`, McMaster `sw_*_mcmaster_*`, "
                    "cable routing, Gridfinity, drawings) behind domain profiles or expose them as "
                    "discoverable C# helper namespaces so daily part/assembly modeling sees ~10-14 core tools."
                ),
            })

    if disclosure.get("enabled"):
        heavy = [r for r in disclosure["per_tool_rows"] if r["schema_tokens"] >= 600]
        if heavy:
            top_h = ", ".join(
                f"`{r['name']}` ({r['schema_tokens']} tok, PRM={r['param_bloat']})"
                for r in heavy[:4]
            )
            findings.append({
                "id": "S8",
                "severity": "CRITICAL",
                "title": "Bloated `inputSchema` Definitions (`PRM` & JSON-Schema Noise)",
                "evidence": (
                    f"{len(heavy)} tools exceed 600 schema tokens ({top_h}). "
                    f"Pure JSON-Schema noise (`title`, nullable `anyOf`, `default: null`) accounts for "
                    f"~{disclosure['total_pydantic_noise']:,} tokens across the 54 tools."
                ),
                "fix": (
                    "Strip auto-generated `title` keys and nullable `anyOf` wrappers from `tools/list`, "
                    "keep parameter descriptions under 8 words, and move multi-line examples/utility lists out "
                    "of `sw_execute_csharp` parameter descriptions into `sw_inspect_helpers(namespace)` (L2) "
                    "and `SKILL.md` (L1)."
                ),
            })

    if csharp_summary["calls"] > 0:
        med_cs_tok = int(median(csharp_summary["code_tokens"]))
        p95_cs_tok = int(pct(csharp_summary["code_tokens"], 0.95))
        top_raw = ", ".join(
            f"`{k}` ({cnt}x)" for k, cnt in csharp_summary["raw_sw_calls"].most_common(5)
        )
        if med_cs_tok >= 180 or csharp_summary["raw_sw_calls"]:
            findings.append({
                "id": "S9",
                "severity": "MEDIUM",
                "title": "Verbose C# Generation & Raw SolidWorks COM Boilerplate",
                "evidence": (
                    f"C# code args: med={med_cs_tok} tok, p95={p95_cs_tok} tok, "
                    f"compounded_args={int(csharp_summary['compounded_code_tokens']):,} tok"
                    + (f" | Raw COM calls: {top_raw}" if top_raw else "")
                ),
                "fix": (
                    "Promote recurring raw SolidWorks COM calls into concise 1-line C# helper methods "
                    "to shrink generated code tokens (faster LLM output decode + smaller chat history)."
                ),
            })

    dyn_tools = [n for n, sch in schema_by_tool.items() if sch["has_dynamic_markers"]]
    pretty_tools = [n for n, s in stats.items() if s["pretty_json_hits"] >= 2]
    if dyn_tools or pretty_tools:
        findings.append({
            "id": "S10",
            "severity": "LOW",
            "title": "Pretty-Printed JSON Whitespace / Dynamic Schema Fields",
            "evidence": (
                (f"Dynamic markers in schemas: {dyn_tools}; " if dyn_tools else "")
                + (f"Indented JSON outputs in: {pretty_tools[:5]}" if pretty_tools else "")
            ),
            "fix": (
                "Return compact single-line JSON (`WriteIndented = false`) from MCP tools to cut "
                "15-25% whitespace tokens on structured CAD summaries."
            ),
        })

    sev_rank = {"CRITICAL": 0, "HIGH": 1, "MEDIUM": 2, "LOW": 3}
    findings.sort(key=lambda f: sev_rank.get(f["severity"], 9))
    return findings


# ---------------------------------------------------------------------------
# Baseline vs Live Schema Comparison (`--baseline` / `--live`)
# ---------------------------------------------------------------------------

def load_tools_snapshot(
    source: str | None,
    server_name: str | None = None,
    mcp_config: str | None = None,
    timeout_sec: float = 20.0,
) -> tuple[list[dict[str, Any]], str, set[str], list[str]]:
    """Load tools/list from a JSON snapshot, an mcp_config.json, or a server .exe."""
    warnings: list[str] = []
    if source:
        p = Path(source).expanduser()
        if p.suffix.lower() == ".exe" or (p.is_file() and p.suffix.lower() != ".json"):
            tools, w = probe_stdio_mcp_tools({"command": str(p), "args": []}, timeout_sec)
            return tools, f"live-exe:{p}", set(), w
        if p.is_file() and p.suffix.lower() == ".json":
            raw = json.loads(p.read_text(encoding="utf-8"))
            if isinstance(raw, dict) and "mcpServers" in raw:
                matched, srv_cfg, cfg_path, _, _ = find_server_in_configs([p], server_name)
                if not srv_cfg:
                    raise RuntimeError(f"No matching server found in {p}")
                eager = extract_eager_tool_names(srv_cfg)
                if "command" in srv_cfg:
                    tools, w = probe_stdio_mcp_tools(srv_cfg, timeout_sec)
                else:
                    tools, w = probe_http_mcp_tools(srv_cfg, timeout_sec)
                return tools, f"live-probe:{matched} ({cfg_path})", eager, w
            tools = raw.get("tools", raw) if isinstance(raw, dict) else raw
            if not isinstance(tools, list):
                raise RuntimeError(f"Unexpected JSON structure in {p}")
            return tools, f"file:{p}", set(), warnings
        raise FileNotFoundError(f"Tools source not found: {p}")

    cfg_paths = [Path(mcp_config).expanduser()] if mcp_config else default_mcp_configs()
    matched, srv_cfg, cfg_path, _, _ = find_server_in_configs(cfg_paths, server_name)
    if not srv_cfg:
        raise RuntimeError("No MCP server config found for live probe; pass --live <path>.")
    eager = extract_eager_tool_names(srv_cfg)
    if "command" in srv_cfg:
        tools, w = probe_stdio_mcp_tools(srv_cfg, timeout_sec)
    else:
        tools, w = probe_http_mcp_tools(srv_cfg, timeout_sec)
    return tools, f"live-probe:{matched} ({cfg_path})", eager, w


def compare_baseline_vs_live(args: argparse.Namespace) -> dict[str, Any]:
    base_tools, base_src, _, base_warns = load_tools_snapshot(
        args.baseline, args.server, args.mcp_config, args.probe_timeout
    )
    live_tools, live_src, eager_names, live_warns = load_tools_snapshot(
        args.live, args.server, args.mcp_config, args.probe_timeout
    )

    if not eager_names:
        cfg_paths = [Path(args.mcp_config).expanduser()] if args.mcp_config else default_mcp_configs()
        _, srv_cfg, _, _, _ = find_server_in_configs(cfg_paths, args.server)
        eager_names = extract_eager_tool_names(srv_cfg)

    base_map = {
        str(t["name"]): analyze_tool_schema(t, is_eager=(str(t["name"]) in eager_names))
        for t in base_tools
        if isinstance(t, dict) and t.get("name")
    }
    live_map = {
        str(t["name"]): analyze_tool_schema(t, is_eager=(str(t["name"]) in eager_names))
        for t in live_tools
        if isinstance(t, dict) and t.get("name")
    }

    base_raw = sum(v["total_tokens"] for v in base_map.values())
    live_raw = sum(v["total_tokens"] for v in live_map.values())
    base_noise = sum(v["pydantic_noise_tokens"] for v in base_map.values())
    live_noise = sum(v["pydantic_noise_tokens"] for v in live_map.values())
    eager_raw = sum(v["total_tokens"] for k, v in live_map.items() if k in eager_names)
    delta = live_raw - base_raw
    reduction_pct = ((base_raw - live_raw) / base_raw * 100.0) if base_raw > 0 else 0.0

    deltas: list[dict[str, Any]] = []
    for name in sorted(set(base_map) | set(live_map)):
        b_tok = base_map[name]["total_tokens"] if name in base_map else 0
        l_tok = live_map[name]["total_tokens"] if name in live_map else 0
        deltas.append({
            "name": name,
            "baseline_tokens": b_tok,
            "live_tokens": l_tok,
            "delta": l_tok - b_tok,
            "status": (
                "REMOVED" if name not in live_map
                else ("ADDED" if name not in base_map else "UPDATED")
            ),
        })
    deltas.sort(key=lambda r: r["delta"])

    return {
        "baseline_source": base_src,
        "live_source": live_src,
        "warnings": base_warns + live_warns,
        "baseline_count": len(base_map),
        "live_count": len(live_map),
        "baseline_raw_tokens": base_raw,
        "live_raw_tokens": live_raw,
        "token_delta": delta,
        "reduction_pct": round(reduction_pct, 2),
        "baseline_noise_tokens": base_noise,
        "live_noise_tokens": live_noise,
        "eager_count": len([n for n in eager_names if n in live_map]),
        "eager_raw_tokens": eager_raw,
        "removed_tools": sorted(set(base_map) - set(live_map)),
        "added_tools": sorted(set(live_map) - set(base_map)),
        "per_tool_deltas": deltas,
    }


def render_comparison_report(comp: dict[str, Any], show_all_tools: bool = False) -> str:
    lines: list[str] = []
    out = lines.append
    out("=" * 100)
    out(" SOLIDWORKS MCP SCHEMA COMPARISON (BASELINE vs LIVE)")
    out("=" * 100)
    out(f" Baseline Source : {comp['baseline_source']} ({comp['baseline_count']} tools)")
    out(f" Live Source     : {comp['live_source']} ({comp['live_count']} tools)")
    for w in comp["warnings"]:
        out(f" [!] WARNING     : {w}")
    out(
        f" Raw Schema Tok  : {comp['baseline_raw_tokens']:,} -> {comp['live_raw_tokens']:,} "
        f"({comp['token_delta']:+,} tok, {comp['reduction_pct']:.2f}% reduction)"
    )
    out(
        f" Schema Noise    : {comp['baseline_noise_tokens']:,} -> {comp['live_noise_tokens']:,} tok"
    )
    if comp["eager_count"] > 0:
        out(
            f" Eager Core ({comp['eager_count']:2d}) : {comp['eager_raw_tokens']:,} tok/turn"
        )
    if comp["removed_tools"]:
        out(f" Removed Tools   : {', '.join(comp['removed_tools'])}")
    if comp["added_tools"]:
        out(f" Added Tools     : {', '.join(comp['added_tools'])}")
    out("\n Top Schema Token Changes:")
    out(f"  {'TOOL':34} {'BASE':>7} {'LIVE':>7} {'DELTA':>8}  {'STATUS'}")
    out("  " + "-" * 68)
    rows = comp["per_tool_deltas"] if show_all_tools else comp["per_tool_deltas"][:20]
    for r in rows:
        out(
            f"  {r['name'][:34]:34} {r['baseline_tokens']:7d} {r['live_tokens']:7d} "
            f"{r['delta']:+8d}  {r['status']}"
        )
    out("=" * 100)
    return "\n".join(lines)


# ---------------------------------------------------------------------------
# Report Renderer
# ---------------------------------------------------------------------------

def render_report(data: dict[str, Any], show_all_tools: bool = False) -> str:
    lines: list[str] = []
    out = lines.append

    out("=" * 108)
    out(f" SOLIDWORKS / C# MCP OPTIMIZATION REPORT (v3.0)  |  Server: {data['server_name']}")
    out("=" * 108)
    out(f" Schema Source        : {data['schema_source']}")
    out(f" Brain Roots Scanned  : {', '.join(data['brain_roots_scanned']) or 'none found'}")
    out(
        f" Conversations Found  : {data['brain_folders_seen']} brain folders "
        f"({data['total_transcripts']} with JSONL transcripts, "
        f"{data['artifact_only_folders']} artifact-only)  |  "
        f"{data['active_mcp_sessions']} ACTIVE SOLIDWORKS SESSIONS"
    )
    out(
        f" True LLM Turns       : {data['total_active_turns']:,} PLANNER_RESPONSE turns across active sessions "
        f"(median {data['median_turns_per_session']} turns/session)"
    )

    for w in data["warnings"]:
        out(f" [!] WARNING          : {w}")

    bc = data.get("baseline_comparison")
    if bc:
        out("\n" + "-" * 108)
        out(f" 0. BEFORE / AFTER DELTA COMPARISON (vs {Path(bc['baseline_path']).name})")
        out("-" * 108)
        raw_delta = bc["current_raw_tokens"] - bc["baseline_raw_tokens"]
        raw_pct = ((bc["baseline_raw_tokens"] - bc["current_raw_tokens"]) / max(1, bc["baseline_raw_tokens"])) * 100.0
        eager_pct = ((bc["baseline_raw_tokens"] - bc["eager_l0_tokens_per_turn"]) / max(1, bc["baseline_raw_tokens"])) * 100.0
        out(f"  Registered Tools          : {bc['baseline_tools']} -> {bc['current_tools']} ({bc['current_tools'] - bc['baseline_tools']:+d})")
        out(f"  Total Raw Schema Tokens   : {bc['baseline_raw_tokens']:,} -> {bc['current_raw_tokens']:,} ({raw_delta:+,} tok, {raw_pct:.2f}% reduction)")
        out(f"  Eager L0 Static Tok/Turn  : {bc['eager_l0_tokens_per_turn']:,} tok ({bc['eager_count']} eager tools; {eager_pct:.1f}% vs full baseline)")
        out(f"  JSON-Schema Noise Tokens  : {bc['baseline_noise_tokens']:,} -> {bc['current_noise_tokens']:,} tok")
        out(f"  Lazy Schema Reads/Session : {bc['schema_reads_per_session']:.2f}")
        med_ex_str = f"{bc['csharp_median_exec_sec']:.2f}s" if bc["csharp_median_exec_sec"] is not None else "n/a"
        err_str = f"{bc['csharp_error_rate_pct']:.1f}%" if bc["csharp_error_rate_pct"] is not None else "n/a"
        out(f"  sw_execute_csharp Latency : {med_ex_str} median  |  Error Rate: {err_str}")

    if data["session_details"]:
        out("\n Active SolidWorks Sessions Matched:")
        shdr = (
            f"  {'SESSION_ID':12} {'DATE (UTC)':16} {'TURNS':>5} {'CALLS':>5} "
            f"{'LAZY':>4} {'SCH_RD':>6} {'C#':>4} {'CACHE%':>6}  {'TITLE / SOURCE'}"
        )
        out(shdr)
        out("  " + "-" * (len(shdr) + 22))
        for sd in data["session_details"]:
            cache_str = f"{sd['cache_hit_pct']:5.1f}%" if (sd["input_tokens"] + sd["cache_read_tokens"]) > 0 else "  n/a "
            label = sd["title"][:36] if sd["title"] else f"({sd['root']})"
            out(
                f"  {sd['session_id'][:12]:12} {sd['date']:16} {sd['planner_turns']:5d} "
                f"{sd['mcp_calls']:5d} {sd['lazy_calls']:4d} {sd['schema_reads']:6d} "
                f"{sd['csharp_calls']:4d} {cache_str}  {label}"
            )

    disc = data["disclosure"]
    ld = data["lazy_discovery"]
    if disc.get("enabled"):
        out("\n" + "-" * 108)
        out(" 1. REGISTERED TOOLS CROSS-CHECK & ANTIGRAVITY EAGER/LAZY DISCLOSURE MODEL")
        out("-" * 108)
        mode_str = (
            "LAZY (`call_mcp_tool` + `.json` file reads)"
            if disc["mostly_lazy_mode"]
            else "EAGER (full `tools/list` per turn)"
        )
        out(
            f" Registered Tools     : {disc['registered_count']} tools ({disc['raw_wire_sum']:,} raw schema tokens; "
            f"~{disc['total_pydantic_noise']:,} tok is strippable JSON-Schema/Pydantic noise)"
        )
        out(
            f" Antigravity Mode     : {mode_str}  |  0-Call Dead: {len(disc['dead_tools'])}  |  "
            f"Niche: {len(disc['dormant_tools'])}  |  Promote to Eager: {len(disc['promote_to_eager'])}"
        )
        out(
            f" Lazy Discovery Tax   : {int(ld['schema_read_calls'])} `.json` schema file reads costing "
            f"{int(ld['schema_read_turns'])} extra LLM turns + {int(ld['compounded_schema_read_tokens']):,} compounded tok "
            f"(+{int(ld['wrapper_overhead_tokens']):,} `call_mcp_tool` wrapper tok)"
        )
        out(
            f" Schema Cost Model    : {disc['actual_total_schema_cost']:,} tok paid in traces "
            f"(would be {disc['eager_if_all_loaded_cost']:,} tok if all tools were eager)  -->  "
            f"~{disc['projected_tiered_total']:,} tok with Slimmed Core Eager + 4-Tier Disclosure"
        )

        out("\n Schema Anatomy & Demand (L0=Core, L1=Prose->SKILL.md, L2=Examples/Catalog->Lazy, PRM=StructuralSchema):")
        hdr = (
            f"  {'TOOL':34} {'SCH_TOK':>7} {'L0':>4} {'L1':>4} {'L2':>4} {'PRM':>4} "
            f"{'CALLS':>5} {'S_RD':>4} {'SESS%':>6}  {'RECOMMENDATION'}"
        )
        out(hdr)
        out("  " + "-" * (len(hdr) - 2))
        rows_to_show = disc["per_tool_rows"] if show_all_tools else disc["per_tool_rows"][:22]
        for r in rows_to_show:
            mark = "*" if r["is_csharp"] else " "
            out(
                f" {mark}{r['name'][:34]:34} {r['schema_tokens']:7d} {r['l0_core']:4d} "
                f"{r['l1_rules']:4d} {r['l2_catalog']:4d} {r['param_bloat']:4d} "
                f"{r['calls']:5d} {r['schema_reads']:4d} {r['session_rate']*100:5.1f}%  "
                f"{r['tier_recommendation']}"
            )
        if not show_all_tools and len(disc["per_tool_rows"]) > 22:
            out(f"   ... ({len(disc['per_tool_rows']) - 22} smaller tools omitted; pass --show-all-tools to list all)")

    cs = data["csharp_summary"]
    if cs["calls"] > 0 or (disc.get("enabled") and disc.get("cs_schema_tokens", 0) > 0):
        out("\n" + "-" * 108)
        out(" 2. C# EXECUTION (`sw_execute_csharp`) & UTILITY PROGRESSIVE DISCLOSURE DEEP-DIVE")
        out("-" * 108)
        total_mcp_calls = max(1, sum(s["calls"] for s in data["stats"].values()))
        cs_share = cs["calls"] / total_mcp_calls * 100.0
        med_lines = int(median(cs["code_lines"])) if cs["code_lines"] else 0
        med_toks = int(median(cs["code_tokens"])) if cs["code_tokens"] else 0
        out(
            f" C# Tool(s)           : {', '.join(sorted(cs['tool_names'])) or 'sw_execute_csharp'}  |  "
            f"Calls: {int(cs['calls'])} ({cs_share:.1f}% of MCP calls across {len(cs['sessions'])} sessions)"
        )
        out(
            f" Generated Code Size  : median {med_lines} lines ({med_toks} tok)  |  "
            f"Compounded History Args Cost: {int(cs['compounded_code_tokens']):,} tok"
        )
        out(
            f" C# Failure Breakdown : {int(cs['compile_errors'])} Roslyn compile  |  "
            f"{int(cs['com_runtime_errors'])} SolidWorks COM runtime  |  "
            f"{int(cs['other_errors'])} other  |  "
            f"Rescued failed dedicated tools: {int(cs['rescues_after_tool_error'])}x"
        )
        if disc.get("enabled") and disc["cs_documented_utils"]:
            used_cnt = len(disc["cs_documented_utils"]) - len(disc["cs_unused_doc_utils"])
            out(
                f" Utility Disclosure   : {len(disc['cs_documented_utils'])} helpers extracted from schema  |  "
                f"{used_cnt} ever called  |  {len(disc['cs_unused_doc_utils'])} NEVER called  |  "
                f"Max {int(cs['max_doc_utils_in_single_session'])} used in any single session"
            )
            if disc["cs_unused_doc_utils"]:
                out(f" Unused Schema Helpers: {', '.join(disc['cs_unused_doc_utils'][:12])}")
        sw_cnt = sum(cs["swhelper_calls"].values())
        raw_cnt = sum(cs["raw_sw_calls"].values())
        adopt_pct = (sw_cnt / (sw_cnt + raw_cnt) * 100.0) if (sw_cnt + raw_cnt) > 0 else 0.0
        out(
            f" SwHelper Adoption    : {adopt_pct:.1f}% ({sw_cnt} SwHelper/fluent calls vs {raw_cnt} raw COM calls)"
        )
        if cs["swhelper_calls"]:
            sw_top = ", ".join(f"{k}({cnt}x)" for k, cnt in cs["swhelper_calls"].most_common(6))
            out(f" Top SwHelper Calls   : {sw_top}")
        if cs["raw_sw_calls"]:
            raw_top = ", ".join(f"{k}({cnt}x)" for k, cnt in cs["raw_sw_calls"].most_common(8))
            out(f" Raw SW APIs to Wrap  : {raw_top}")

    out("\n" + "-" * 108)
    out(" 3. EMPIRICAL TRACE METRICS (SORTED BY COMPOUNDED CONTEXT COST: ARGS + RESULTS)")
    out("-" * 108)
    t_hdr = (
        f"  {'TOOL':34} {'CALLS':>5} {'LAZY':>4} {'RETRY':>5} {'ERR':>4} {'CLIP':>4} "
        f"{'MED_ARG':>7} {'MED_OUT':>7} {'COMP_TOTAL':>11} {'MED_EXEC':>8} {'P95_EXEC':>8} {'MED_THK':>7}"
    )
    out(t_hdr)
    out("  " + "-" * (len(t_hdr) - 2))
    ranked_stats = sorted(
        [(k, s_val) for k, s_val in data["stats"].items() if s_val["calls"] > 0],
        key=lambda kv: kv[1]["compounded_res_tokens"] + kv[1]["compounded_args_tokens"],
        reverse=True,
    )
    if not ranked_stats:
        out("  (No MCP calls matched across scanned JSONL transcripts.)")
    for name, s in ranked_stats:
        med_arg = int(median(s["args_tokens"])) if s["args_tokens"] else 0
        med_out = int(median(s["res_tokens"])) if s["res_tokens"] else 0
        comp_tot = int(s["compounded_res_tokens"] + s["compounded_args_tokens"])
        med_ex = f"{median(s['exec_sec']):.2f}s" if s["exec_sec"] else "n/a"
        p95_ex = f"{pct(s['exec_sec'], 0.95):.2f}s" if s["exec_sec"] else "n/a"
        med_th = int(median(s["thinking_tokens_before"])) if s["thinking_tokens_before"] else 0
        out(
            f"  {name[:34]:34} {int(s['calls']):5d} {int(s['lazy_calls']):4d} {int(s['retries']):5d} "
            f"{int(s['errors']):4d} {int(s['clipped']):4d} {med_arg:7d} {med_out:7d} "
            f"{comp_tot:11,d} {med_ex:>8} {p95_ex:>8} {med_th:7d}"
        )

    if data["bigrams"]:
        out("\n Top Sequential Tool Pairs (Consolidation / C# Batching Candidates):")
        for (a, b), count in data["bigrams"].most_common(10):
            prob = count / max(1, data["out_degree"][a])
            out(f"   {count:4d}x ({prob:4.0%} of `{a}`)   {a}  -->  {b}")

    out("\n" + "-" * 108)
    out(" 4. DIAGNOSED SYMPTOMS, WARNINGS & PRIORITIZED FIXES")
    out("-" * 108)
    if not data["symptoms"]:
        out(" No high-severity symptoms triggered.")
    for sym in data["symptoms"]:
        out(f"\n [{sym['severity']}] [{sym['id']}] {sym['title']}")
        out(f"   Evidence : {sym['evidence']}")
        out(f"   Fix      : {sym['fix']}")

    npc = data.get("next_pass_candidates") or {}
    out("\n" + "-" * 108)
    out(" 5. NEXT-PASS CANDIDATE SUGGESTIONS")
    out("-" * 108)
    if npc.get("promote_lazy_to_eager"):
        items = ", ".join(f"`{x['tool']}` ({x['calls']}x in {x['session_pct']}% sessions)" for x in npc["promote_lazy_to_eager"])
        out(f"  Promote to Eager (>=5x & >=50% sess) : {items}")
    else:
        out("  Promote to Eager (>=5x & >=50% sess) : none")
    if npc.get("demote_eager_to_lazy"):
        out(f"  Demote to Lazy (0 calls)            : {', '.join(npc['demote_eager_to_lazy'])}")
    else:
        out("  Demote to Lazy (0 calls)            : none")
    if npc.get("still_clipping"):
        items = ", ".join(f"`{x['tool']}` ({x['clipped']}x)" for x in npc["still_clipping"])
        out(f"  Still Clipping (>2KB guard)         : {items}")
    else:
        out("  Still Clipping (>2KB guard)         : none")
    if npc.get("raw_com_to_wrap"):
        items = ", ".join(f"`{x['api']}` ({x['count']}x)" for x in npc["raw_com_to_wrap"])
        out(f"  Raw COM -> SwHelper (>=10x)         : {items}")
    else:
        out("  Raw COM -> SwHelper (>=10x)         : none")

    out("\n" + "=" * 108)
    return "\n".join(lines)


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Analyze Antigravity JSONL traces + MCP tools/list for SolidWorks/C# optimization."
    )
    parser.add_argument("--server", type=str, default=None, help="MCP server or plugin name (e.g. solidworks)")
    parser.add_argument("--mcp-config", type=str, default=None, help="Explicit path to mcp_config.json")
    parser.add_argument("--tools-json", type=str, default=None, help="Offline tools/list JSON snapshot (e.g. sw_tools_baseline.json)")
    parser.add_argument(
        "--baseline",
        type=str,
        default=str(_DEFAULT_BASELINE_PATH),
        help="Baseline tools/list JSON snapshot (default: tests/baselines/sw_tools_baseline.json)",
    )
    parser.add_argument(
        "--live",
        type=str,
        default=None,
        help="Live tools/list JSON snapshot, mcp_config.json, or server .exe to compare against --baseline",
    )
    parser.add_argument(
        "--baseline-tools-json",
        type=str,
        default=None,
        help="Baseline tools/list JSON snapshot for Before/After delta comparison alongside trace analysis",
    )
    parser.add_argument(
        "--since",
        type=str,
        default=None,
        help="Only scan conversations modified on/after YYYY-MM-DD",
    )
    parser.add_argument("--compare", action="store_true", help="Compare --baseline against live MCP tools/list")
    parser.add_argument("--save-tools-json", type=str, default=None, help="Save probed tools/list JSON to this path")
    parser.add_argument("--skip-probe", action="store_true", help="Analyze JSONL traces without probing tools/list")
    parser.add_argument("--probe-timeout", type=float, default=20.0, help="Timeout in seconds for stdio tools/list probe")
    parser.add_argument("--csharp-tool", type=str, default="sw_execute_csharp", help="Name of arbitrary C# execution tool")
    parser.add_argument("--brain-dir", action="append", default=None, help="Custom Antigravity brain directory (repeatable)")
    parser.add_argument("--days", type=int, default=0, help="Only scan conversations modified in the last N days (0=all)")
    parser.add_argument("--show-all-tools", action="store_true", help="Show all registered tools in disclosure table")
    parser.add_argument("--markdown-out", type=str, default=None, help="Write report to a Markdown file")
    parser.add_argument("--json-out", type=str, default=None, help="Write structured analytics to JSON")
    parsed_args = parser.parse_args()

    if parsed_args.live or parsed_args.compare or ("--baseline" in sys.argv and not parsed_args.tools_json and not parsed_args.skip_probe):
        comp = compare_baseline_vs_live(parsed_args)
        report_text = render_comparison_report(comp, show_all_tools=parsed_args.show_all_tools)
        print(report_text)
        if parsed_args.markdown_out:
            md_path = Path(parsed_args.markdown_out).expanduser()
            md_path.write_text(f"```text\n{report_text}\n```\n", encoding="utf-8")
            print(f"\nSaved Markdown report to {md_path}")
        if parsed_args.json_out:
            j_path = Path(parsed_args.json_out).expanduser()
            j_path.write_text(json.dumps(comp, indent=2), encoding="utf-8")
            print(f"Saved JSON analytics to {j_path}")
        return

    results = run_analysis(parsed_args)
    report_text = render_report(results, show_all_tools=parsed_args.show_all_tools)
    print(report_text)

    if parsed_args.markdown_out:
        md_path = Path(parsed_args.markdown_out).expanduser()
        md_path.write_text(f"```text\n{report_text}\n```\n", encoding="utf-8")
        print(f"\nSaved Markdown report to {md_path}")

    if parsed_args.json_out:
        def default_ser(o: Any) -> Any:
            if isinstance(o, set):
                return sorted(o)
            return str(o)

        j_path = Path(parsed_args.json_out).expanduser()
        serializable = {k: val for k, val in results.items() if k != "bigrams"}
        serializable["bigrams"] = [
            {"from": a, "to": b, "count": c} for (a, b), c in results["bigrams"].most_common(30)
        ]
        j_path.write_text(json.dumps(serializable, indent=2, default=default_ser), encoding="utf-8")
        print(f"Saved JSON analytics to {j_path}")


if __name__ == "__main__":
    main()
