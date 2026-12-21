#!/usr/bin/env python3
"""HTTP transport test for tia-openness-mcp P1 (Streamable HTTP + Bearer auth).

Build Server and MockWorker first, then run:
  python3 tests/test_http_transport.py

Covers: no-key / non-loopback refusal, 401 cases, Host allowlist,
initialize/tools-list/tools-call against MockWorker, remote policy forcing
(download/online/force off despite env=1), audit log shape, serial lock
non-overlap and queue timeout (via TIA_MCP_MOCK_DELAY_MS test hook).
"""
from __future__ import annotations

import http.client
import json
import os
import socket
import subprocess
import tempfile
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PASS = 0
FAIL = 0
API_KEY = "test-key-0123456789abcdef"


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


def free_port() -> int:
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def base_env(worker: Path) -> dict[str, str]:
    env = dict(os.environ)
    env.update(
        {
            "TIA_MCP_WORKER": str(worker),
            "TIA_MCP_ALLOW_MOCK": "1",
            "TIA_MCP_TIMEOUT_SEC": "30",
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        }
    )
    if "DOTNET_ROOT" not in env:
        for candidate in (Path.home() / "dotnet-sdk", Path("/usr/local/dotnet")):
            if (candidate / "dotnet").is_file():
                env["DOTNET_ROOT"] = str(candidate)
                break
    env.setdefault("DOTNET_ROLL_FORWARD", "LatestMajor")
    return env


class HttpServer:
    def __init__(self, server: Path, worker: Path, extra_env: dict[str, str]):
        self.port = free_port()
        env = base_env(worker)
        env.update(extra_env)
        env["TIA_MCP_HTTP_PORT"] = str(self.port)
        self.proc = subprocess.Popen(
            [str(server), "--http"],
            cwd=str(server.parent),
            env=env,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            encoding="utf-8",
        )
        self.output: list[str] = []
        self._thread = threading.Thread(target=self._pump, daemon=True)
        self._thread.start()
        self.next_id = 0

    def _pump(self) -> None:
        assert self.proc.stdout is not None
        for line in self.proc.stdout:
            self.output.append(line.rstrip())

    def wait_ready(self, timeout: float = 30) -> bool:
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.proc.poll() is not None:
                return False
            try:
                status, _ = self.raw("GET", "/healthz", key=API_KEY)
                if status == 200:
                    return True
            except OSError:
                pass
            time.sleep(0.2)
        return False

    def close(self) -> None:
        self.proc.terminate()
        try:
            self.proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait(timeout=5)

    def raw(
        self,
        method: str,
        path: str,
        body: dict | None = None,
        key: str | None = None,
        host: str | None = None,
    ) -> tuple[int, str]:
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=30)
        headers = {"Accept": "application/json, text/event-stream"}
        if body is not None:
            headers["Content-Type"] = "application/json"
        if key:
            headers["Authorization"] = f"Bearer {key}"
        payload = json.dumps(body) if body is not None else None
        if host:
            conn.putrequest(method, path, skip_host=True)
            conn.putheader("Host", host)
            for name, value in headers.items():
                conn.putheader(name, value)
            if payload:
                conn.putheader("Content-Length", str(len(payload.encode())))
            conn.endheaders(payload.encode() if payload else None)
        else:
            conn.request(method, path, body=payload, headers=headers)
        resp = conn.getresponse()
        text = resp.read().decode("utf-8", "replace")
        conn.close()
        return resp.status, text

    def rpc(self, method: str, params: dict | None = None) -> dict:
        self.next_id += 1
        status, text = self.raw(
            "POST",
            "/mcp",
            {"jsonrpc": "2.0", "id": self.next_id, "method": method, "params": params or {}},
            key=API_KEY,
        )
        if status != 200:
            return {"_httpStatus": status, "_body": text}
        # Streamable HTTP may answer JSON or SSE; take the last data: payload.
        payloads = [
            line[5:].strip() for line in text.splitlines() if line.startswith("data:")
        ]
        return json.loads(payloads[-1] if payloads else text)

    def call_tool(self, name: str, arguments: dict | None = None) -> dict:
        response = self.rpc("tools/call", {"name": name, "arguments": arguments or {}})
        content = response.get("result", {}).get("content", [])
        for item in content:
            if item.get("type") == "text":
                try:
                    return json.loads(item.get("text", ""))
                except json.JSONDecodeError:
                    return {"ok": False, "rawText": item.get("text", "")}
        return {"ok": False, "rpc": response}


def run_refusal(server: Path, worker: Path, extra_env: dict[str, str]) -> tuple[int, str]:
    env = base_env(worker)
    env.pop("TIA_MCP_API_KEY", None)
    env.update(extra_env)
    proc = subprocess.run(
        [str(server), "--http"],
        cwd=str(server.parent),
        env=env,
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=30,
    )
    return proc.returncode, proc.stdout + proc.stderr


def main() -> int:
    server = default_server()
    worker = default_worker()
    audit_fd, audit_name = tempfile.mkstemp(prefix="tia-mcp-http-audit-", suffix=".log")
    os.close(audit_fd)
    audit_path = Path(audit_name)
    audit_path.unlink()

    code, out = run_refusal(server, worker, {})
    check("HTTP without API key refuses to start", code != 0 and "TIA_MCP_API_KEY" in out, (code, out[-500:]))
    code, out = run_refusal(
        server, worker, {"TIA_MCP_API_KEY": API_KEY, "TIA_MCP_HTTP_BIND": "0.0.0.0"}
    )
    check("non-loopback bind refused", code != 0 and "127.0.0.1" in out, (code, out[-500:]))

    srv = HttpServer(
        server,
        worker,
        {
            "TIA_MCP_API_KEY": API_KEY,
            "TIA_MCP_AUDIT_LOG": str(audit_path),
            "TIA_MCP_ALLOWED_HOSTS": "127.0.0.1",
            # Remote mode must force these off even when env says 1.
            "TIA_MCP_ALLOW_DOWNLOAD": "1",
            "TIA_MCP_ALLOW_ONLINE": "1",
            "TIA_MCP_ALLOW_FORCE": "1",
        },
    )
    try:
        check("HTTP server becomes ready", srv.wait_ready(), srv.output[-20:])
        status, _ = srv.raw("GET", "/healthz")
        check("healthz without key is 401", status == 401, status)
        status, _ = srv.raw("GET", "/healthz", key="wrong-key-0123456789")
        check("healthz with wrong key is 401", status == 401, status)
        status, body = srv.raw("GET", "/healthz", key=API_KEY)
        health = json.loads(body) if status == 200 else {}
        check(
            "healthz with key reports http transport",
            status == 200 and health.get("ok") is True and health.get("transport") == "http",
            (status, body),
        )
        status, _ = srv.raw("GET", "/healthz", key=API_KEY, host="evil.example.com")
        check("disallowed Host is 403", status == 403, status)
        status, _ = srv.raw(
            "POST", "/mcp", {"jsonrpc": "2.0", "id": 99, "method": "tools/list", "params": {}}
        )
        check("tools/list without key is 401", status == 401, status)

        init = srv.rpc(
            "initialize",
            {
                "protocolVersion": "2025-06-18",
                "capabilities": {},
                "clientInfo": {"name": "tia-mcp-http-test", "version": "0.2.0-dev"},
            },
        )
        check("initialize succeeds over HTTP", "result" in init, init)
        tools = srv.rpc("tools/list").get("result", {}).get("tools", [])
        names = {tool["name"] for tool in tools}
        check("tools/list contains tia_capabilities", "tia_capabilities" in names, sorted(names))

        caps = srv.call_tool("tia_capabilities")
        result = caps.get("result") if isinstance(caps.get("result"), dict) else caps
        policy = result.get("policy", {}) if isinstance(result, dict) else {}
        check("capabilities labels mock mode", caps.get("mock") is True, caps)
        check(
            "remote policy forces download/online/force off",
            policy.get("transport") == "http"
            and policy.get("remoteMode") is True
            and policy.get("allowDownload") is False
            and policy.get("allowOnline") is False
            and policy.get("allowForce") is False,
            policy,
        )
    finally:
        srv.close()

    audit_text = audit_path.read_text(encoding="utf-8-sig") if audit_path.exists() else ""
    entries = [json.loads(line) for line in audit_text.splitlines() if line.strip()]
    tool_entries = [e for e in entries if e.get("tool") == "tia_capabilities"]
    check("audit log records tool call", len(tool_entries) >= 1, entries)
    check("audit log never contains the API key", API_KEY not in audit_text, audit_text[:500])
    check(
        "audit entries carry status and duration",
        all("status" in e and "durationMs" in e for e in entries) and len(entries) >= 5,
        entries,
    )

    # Serial lock: two concurrent calls against a 700ms-delay mock must not overlap.
    srv = HttpServer(
        server,
        worker,
        {"TIA_MCP_API_KEY": API_KEY, "TIA_MCP_MOCK_DELAY_MS": "700"},
    )
    try:
        check("serial-test server ready", srv.wait_ready(), srv.output[-20:])
        srv.call_tool("tia_capabilities")  # warm up worker handshake
        results: list[dict] = []
        start = time.time()
        threads = [
            threading.Thread(target=lambda: results.append(srv.call_tool("tia_capabilities")))
            for _ in range(2)
        ]
        for t in threads:
            t.start()
        for t in threads:
            t.join(timeout=30)
        elapsed = time.time() - start
        check(
            "concurrent tool calls are serialized",
            len(results) == 2 and all(r.get("ok") is True for r in results) and elapsed >= 1.2,
            (elapsed, results),
        )
    finally:
        srv.close()

    # Queue timeout: second caller waits at most TIA_MCP_QUEUE_TIMEOUT_SEC.
    srv = HttpServer(
        server,
        worker,
        {
            "TIA_MCP_API_KEY": API_KEY,
            "TIA_MCP_MOCK_DELAY_MS": "1600",
            "TIA_MCP_QUEUE_TIMEOUT_SEC": "1",
        },
    )
    try:
        check("queue-test server ready", srv.wait_ready(), srv.output[-20:])
        srv.call_tool("tia_capabilities")
        results = []
        threads = [
            threading.Thread(target=lambda: results.append(srv.call_tool("tia_capabilities")))
            for _ in range(2)
        ]
        for t in threads:
            t.start()
        for t in threads:
            t.join(timeout=30)
        codes = [
            (r.get("error") or {}).get("code") if isinstance(r.get("error"), dict) else None
            for r in results
        ]
        check(
            "queue wait beyond limit returns QUEUE_TIMEOUT",
            len(results) == 2
            and sum(1 for r in results if r.get("ok") is True) == 1
            and "QUEUE_TIMEOUT" in codes,
            results,
        )
    finally:
        srv.close()

    print(f"\n{PASS} passed, {FAIL} failed")
    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
