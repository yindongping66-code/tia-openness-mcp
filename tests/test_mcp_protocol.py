#!/usr/bin/env python3
"""Cross-platform MCP stdio protocol test for tia-openness-mcp v0.2.

Build Server and MockWorker first, then run:
  python3 tests/test_mcp_protocol.py

Environment overrides:
  TIA_MCP_TEST_SERVER=/path/to/TiaMcp.Server[.exe]
  TIA_MCP_TEST_WORKER=/path/to/TiaMcp.MockWorker[.exe]
  TIA_MCP_TEST_READ_ONLY=1   run the read-only denial scenario instead of writes
"""
from __future__ import annotations

import json
import os
import queue
import subprocess
import sys
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PASS = 0
FAIL = 0


def check(name: str, condition: bool, detail: object = "") -> None:
    global PASS, FAIL
    if condition:
        PASS += 1
        print(f"[PASS] {name}")
    else:
        FAIL += 1
        print(f"[FAIL] {name}  {detail!r}")


def first_existing(candidates: list[Path]) -> Path:
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    raise FileNotFoundError("none exists: " + ", ".join(str(c) for c in candidates))


def default_server() -> Path:
    env = os.environ.get("TIA_MCP_TEST_SERVER")
    if env:
        return Path(env)
    base = ROOT / "src/TiaMcp.Server/bin/Debug/net10.0"
    return first_existing([base / "TiaMcp.Server", base / "TiaMcp.Server.exe"])


def default_worker() -> Path:
    env = os.environ.get("TIA_MCP_TEST_WORKER")
    if env:
        return Path(env)
    base = ROOT / "mock/TiaMcp.MockWorker/bin/Debug/net8.0"
    return first_existing([base / "TiaMcp.MockWorker", base / "TiaMcp.MockWorker.exe"])


class McpClient:
    def __init__(self, server: Path, worker: Path, extra_env: dict[str, str] | None = None):
        env = dict(os.environ)
        env.update(
            {
                "TIA_MCP_WORKER": str(worker),
                "TIA_MCP_ALLOW_MOCK": "1",
                "TIA_MCP_TIMEOUT_SEC": "30",
                "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            }
        )
        if extra_env:
            env.update(extra_env)
        # Local SDK installs (for example /usr/local/dotnet) are not always on
        # the apphost search path; honor an explicit DOTNET_ROOT or discover it.
        if "DOTNET_ROOT" not in env and Path("/usr/local/dotnet/dotnet").is_file():
            env["DOTNET_ROOT"] = "/usr/local/dotnet"
        # MockWorker targets net8.0; allow it to run on a newer installed runtime
        # in Linux CI/dev environments that only have the .NET 10 SDK/runtime.
        env.setdefault("DOTNET_ROLL_FORWARD", "LatestMajor")
        self.proc = subprocess.Popen(
            [str(server)],
            cwd=str(server.parent),
            env=env,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            bufsize=1,
        )
        self.next_id = 0
        self.stdout_lines: queue.Queue[str | None] = queue.Queue()
        self.stderr_lines: list[str] = []
        self._stdout_thread = threading.Thread(target=self._pump_stdout, daemon=True)
        self._stderr_thread = threading.Thread(target=self._pump_stderr, daemon=True)
        self._stdout_thread.start()
        self._stderr_thread.start()
        self.tools: dict[str, dict] = {}

    def _pump_stdout(self) -> None:
        assert self.proc.stdout is not None
        for line in self.proc.stdout:
            self.stdout_lines.put(line)
        self.stdout_lines.put(None)

    def _pump_stderr(self) -> None:
        assert self.proc.stderr is not None
        for line in self.proc.stderr:
            self.stderr_lines.append(line.rstrip())

    def close(self) -> None:
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait(timeout=5)

    def request(self, method: str, params: dict | None = None, timeout: float = 30) -> dict:
        self.next_id += 1
        request_id = self.next_id
        self._send({"jsonrpc": "2.0", "id": request_id, "method": method, "params": params or {}})
        deadline = time.time() + timeout
        while time.time() < deadline:
            try:
                line = self.stdout_lines.get(timeout=max(0.1, deadline - time.time()))
            except queue.Empty:
                break
            if line is None:
                raise RuntimeError(f"server stdout closed waiting for {method}; stderr={self.stderr_lines[-20:]}")
            if not line.strip():
                continue
            # Stdout purity: every non-empty line must be a JSON-RPC object.
            message = json.loads(line)
            if message.get("id") == request_id:
                return message
        raise TimeoutError(f"timeout waiting for {method}; stderr={self.stderr_lines[-20:]}")

    def notify(self, method: str, params: dict | None = None) -> None:
        self._send({"jsonrpc": "2.0", "method": method, "params": params or {}})

    def _send(self, message: dict) -> None:
        assert self.proc.stdin is not None
        self.proc.stdin.write(json.dumps(message, ensure_ascii=False, separators=(",", ":")) + "\n")
        self.proc.stdin.flush()

    def initialize(self) -> dict:
        response = self.request(
            "initialize",
            {
                "protocolVersion": "2025-06-18",
                "capabilities": {},
                "clientInfo": {"name": "tia-mcp-protocol-test", "version": "0.2.0-dev"},
            },
        )
        self.notify("notifications/initialized")
        return response

    def list_tools(self) -> list[dict]:
        response = self.request("tools/list")
        tools = response.get("result", {}).get("tools", [])
        self.tools = {tool["name"]: tool for tool in tools}
        return tools

    def args_for(self, tool: str, values: dict[str, object]) -> dict[str, object]:
        """Map canonical test values onto the tool's actual input schema names."""
        properties = (
            self.tools.get(tool, {})
            .get("inputSchema", {})
            .get("properties", {})
        )
        aliases = {
            "session_id": ["session_id", "sessionId"],
            "path": ["path_json", "path", "object_path_json", "object_path", "target_path_json", "target_path"],
            "target_path": ["target_path_json", "target_path", "path_json", "path"],
            "value": ["value_json", "value"],
            "arguments": ["arguments_json", "arguments", "args_json", "args"],
            "params": ["params_json", "params", "parameters_json", "parameters"],
            "plan_id": ["plan_id", "planId"],
            "plan_hash": ["plan_hash", "planHash"],
        }
        result: dict[str, object] = {}
        for key, value in values.items():
            candidates = aliases.get(key, [key])
            chosen = next((candidate for candidate in candidates if candidate in properties), candidates[0])
            if chosen.endswith("_json"):
                value = json.dumps(value, ensure_ascii=False)
            result[chosen] = value
        return result

    def call(self, tool: str, values: dict[str, object] | None = None) -> dict:
        response = self.request(
            "tools/call",
            {"name": tool, "arguments": self.args_for(tool, values or {})},
        )
        if "error" in response:
            return {"ok": False, "rpcError": response["error"]}
        result = response.get("result", {})
        content = result.get("content", [])
        text = ""
        for item in content:
            if item.get("type") == "text":
                text = item.get("text", "")
                break
        try:
            parsed = json.loads(text) if text else {}
        except json.JSONDecodeError:
            parsed = {"ok": False, "rawText": text}
        if isinstance(parsed, dict):
            parsed.setdefault("_mcpIsError", bool(result.get("isError")))
            return parsed
        return {"ok": False, "raw": parsed}


def result_of(envelope: dict) -> dict:
    result = envelope.get("result")
    return result if isinstance(result, dict) else envelope


def error_code(envelope: dict) -> str:
    error = envelope.get("error")
    if isinstance(error, dict):
        return str(error.get("code") or "")
    result = result_of(envelope)
    error = result.get("error")
    if isinstance(error, dict):
        return str(error.get("code") or "")
    return ""


def main() -> int:
    server = default_server()
    worker = default_worker()
    read_only = os.environ.get("TIA_MCP_TEST_READ_ONLY") == "1"
    client = McpClient(server, worker, {"TIA_MCP_READ_ONLY": "1" if read_only else "0"})
    try:
        init = client.initialize()
        check("initialize succeeds", "result" in init, init)
        tools = client.list_tools()
        names = {tool["name"] for tool in tools}
        expected = {
            "tia_env_check", "tia_capabilities", "tia_session_list", "tia_project_create",
            "tia_project_open", "tia_project_info", "tia_project_context", "tia_list_blocks",
            "tia_list_tags", "tia_list_types", "tia_list_hardware", "tia_list_networks",
            "tia_list_technology_objects", "tia_list_drives", "tia_list_hmi", "tia_list_libraries",
            "tia_create_tags", "tia_export_block", "tia_generate_from_scl", "tia_compile",
            "tia_project_save", "tia_project_close", "tia_object_browse", "tia_object_get",
            "tia_attribute_get", "tia_operation_plan", "tia_operation_apply",
            "tia_operation_status", "tia_operation_rollback",
        }
        check("tools/list contains v0.2 tool set", expected.issubset(names), sorted(expected - names))
        annotated = [t for t in tools if t.get("annotations")]
        check("tools carry MCP annotations", len(annotated) >= len(expected), len(annotated))

        prompts = client.request("prompts/list").get("result", {}).get("prompts", [])
        check("prompts/list is non-empty", len(prompts) >= 8, prompts)
        resources = client.request("resources/list").get("result", {}).get("resources", [])
        templates = client.request("resources/templates/list").get("result", {}).get("resourceTemplates", [])
        check("resources or templates are listed", len(resources) + len(templates) >= 4, (resources, templates))
        if resources:
            uri = resources[0]["uri"]
            read = client.request("resources/read", {"uri": uri})
            check("resource read succeeds", "result" in read, read)

        caps = client.call("tia_capabilities")
        caps_result = result_of(caps)
        check("capabilities labels mock mode", caps.get("mock") is True or caps_result.get("mock") is True, caps)
        check("capabilities does not claim V21 real support", "V21" not in str(caps_result.get("realSupport", "")), caps)

        created = client.call(
            "tia_project_create",
            {"name": "ProtocolTest", "directory": str(ROOT / "tests" / "_tmp_projects")},
        )
        if read_only:
            check("read-only mode denies project create", created.get("ok") is False, created)
            return 0 if FAIL == 0 else 1
        created_result = result_of(created)
        session_id = created.get("sessionId") or created_result.get("sessionId") or ""
        check("project_create returns 128-bit session id", len(str(session_id)) == 32, created)
        check("project_create envelope labels mock", created.get("mock") is True, created)

        context = client.call("tia_project_context", {"session_id": session_id, "limit": 20})
        check("project_context succeeds", context.get("ok") is True, context)
        for tool in [
            "tia_list_hardware", "tia_list_networks", "tia_list_technology_objects",
            "tia_list_drives", "tia_list_hmi", "tia_list_libraries",
        ]:
            listed = client.call(tool, {"session_id": session_id, "offset": 0, "limit": 20})
            check(f"{tool} succeeds", listed.get("ok") is True, listed)

        browse = client.call(
            "tia_object_browse",
            {"session_id": session_id, "path": ["Project"], "offset": 0, "limit": 50},
        )
        check("object_browse succeeds", browse.get("ok") is True, browse)
        obj = client.call("tia_object_get", {"session_id": session_id, "path": ["Project"]})
        check("object_get succeeds", obj.get("ok") is True, obj)

        traversal = client.call(
            "tia_generate_from_scl",
            {
                "session_id": session_id,
                "source_name": "../escape",
                "scl": "FUNCTION_BLOCK FB_Escape\nBEGIN\nEND_FUNCTION_BLOCK",
                "overwrite": False,
            },
        )
        check("source_name path traversal rejected", traversal.get("ok") is False, traversal)

        safety = client.call(
            "tia_generate_from_scl",
            {
                "session_id": session_id,
                "source_name": "AI_Safety",
                "scl": "FUNCTION_BLOCK F_EStop\nBEGIN\nEND_FUNCTION_BLOCK",
                "overwrite": True,
            },
        )
        check("safety block generation denied", safety.get("ok") is False and error_code(safety) in {"SAFETY_DENIED", "POLICY_DENIED"}, safety)

        generated = client.call(
            "tia_generate_from_scl",
            {
                "session_id": session_id,
                "source_name": "AI_Motor",
                "scl": "FUNCTION_BLOCK FB_ProtocolMotor\nVAR_INPUT\n Start : Bool;\nEND_VAR\nBEGIN\nEND_FUNCTION_BLOCK",
                "overwrite": False,
            },
        )
        check("generate_from_scl succeeds", generated.get("ok") is True, generated)
        compiled = client.call("tia_compile", {"session_id": session_id, "block_name": "FB_ProtocolMotor"})
        compiled_result = result_of(compiled)
        check("compile succeeds for generated block", compiled.get("ok") is True and compiled_result.get("errorCount", 0) == 0, compiled)

        plan = client.call(
            "tia_operation_plan",
            {
                "session_id": session_id,
                "kind": "attribute_set",
                "target_path": ["Project"],
                "member": "Comment",
                "value": "v0.2 protocol test",
            },
        )
        plan_result = result_of(plan)
        plan_id = plan.get("planId") or plan_result.get("planId")
        plan_hash = plan.get("planHash") or plan_result.get("planHash")
        check("operation_plan returns id/hash", bool(plan_id and plan_hash), plan)
        if plan_id and plan_hash:
            applied = client.call(
                "tia_operation_apply",
                {"session_id": session_id, "plan_id": plan_id, "plan_hash": plan_hash, "confirm": True},
            )
            check("operation_apply succeeds", applied.get("ok") is True, applied)
            status = client.call("tia_operation_status", {"session_id": session_id, "plan_id": plan_id})
            check("operation_status succeeds", status.get("ok") is True, status)
            rollback = client.call(
                "tia_operation_rollback",
                {"session_id": session_id, "plan_id": plan_id, "confirm": True},
            )
            check("operation_rollback succeeds or is structured unsupported", rollback.get("ok") is True or error_code(rollback) == "UNSUPPORTED", rollback)

        def plan_and_apply(values: dict[str, object]) -> dict:
            planned = client.call("tia_operation_plan", values)
            planned_result = result_of(planned)
            pid = planned.get("planId") or planned_result.get("planId")
            phash = planned.get("planHash") or planned_result.get("planHash")
            if not pid or not phash:
                return planned
            return client.call(
                "tia_operation_apply",
                {"session_id": session_id, "plan_id": pid, "plan_hash": phash, "confirm": True},
            )

        hw_applied = plan_and_apply({
            "session_id": session_id, "kind": "curated", "domain": "hardware",
            "action": "create_device",
            "params": {"name": "ET200_Test", "typeIdentifier": "OrderNumber:6ES7 155-6AU01-0BN0"},
        })
        check("curated hardware create_device plan/apply succeeds (mock)", hw_applied.get("ok") is True, hw_applied)

        to_applied = plan_and_apply({
            "session_id": session_id, "kind": "curated", "domain": "technology",
            "action": "create_technology_object",
            "params": {"name": "Axis_Test", "type": "PositioningAxis", "version": "V8.0", "plc": "PLC_1"},
        })
        check("curated technology object create plan/apply succeeds (mock)", to_applied.get("ok") is True, to_applied)

        duplicate_scl = client.call(
            "tia_generate_from_scl",
            {
                "session_id": session_id, "source_name": "AI_Duplicate",
                "scl": "FUNCTION_BLOCK FB_Dup\nBEGIN\nEND_FUNCTION_BLOCK\nFUNCTION_BLOCK FB_Dup\nBEGIN\nEND_FUNCTION_BLOCK",
                "overwrite": False,
            },
        )
        check("duplicate SCL declarations rejected", duplicate_scl.get("ok") is False, duplicate_scl)

        multi = client.call(
            "tia_project_create",
            {"name": "MultiPLC_Test", "directory": str(ROOT / "tests" / "_tmp_projects")},
        )
        multi_result = result_of(multi)
        multi_sid = multi.get("sessionId") or multi_result.get("sessionId") or ""
        ambiguous = client.call("tia_compile", {"session_id": multi_sid})
        check("multi-PLC compile without plc is ambiguous", ambiguous.get("ok") is False and error_code(ambiguous) == "AMBIGUOUS_TARGET", ambiguous)
        if multi_sid:
            client.call("tia_project_close", {"session_id": multi_sid, "save": False})

        closed = client.call("tia_project_close", {"session_id": session_id, "save": False})
        check("project_close succeeds", closed.get("ok") is True, closed)
    finally:
        client.close()

    print(f"\n{PASS} passed, {FAIL} failed")
    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
