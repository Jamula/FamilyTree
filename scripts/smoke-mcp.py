#!/usr/bin/env python3
"""Local CI handshake and tool smoke for the fictional stdio MCP server.

No family data, remote services, secrets, or network connections involved.
"""
from __future__ import annotations

import json
from pathlib import Path
import selectors
import subprocess
import time

ROOT = Path(__file__).resolve().parents[1]
COMMAND = [
    "dotnet", "run",
    "--project", "src/FamilyTree.Mcp/FamilyTree.Mcp.csproj",
    "--configuration", "Release",
    "--no-build", "--no-restore"
]
PROBE_NAME = "Fictional Restart Probe"


class StdioSession:
    def __init__(self) -> None:
        self.process = subprocess.Popen(
            COMMAND, cwd=ROOT, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL, text=True, bufsize=1
        )
        assert self.process.stdin is not None and self.process.stdout is not None
        self.selector = selectors.DefaultSelector()
        self.selector.register(self.process.stdout, selectors.EVENT_READ)
        self.next_id = 1

    def send(self, message: dict) -> None:
        assert self.process.stdin is not None
        self.process.stdin.write(json.dumps(message, separators=(",", ":")) + "\n")
        self.process.stdin.flush()

    def response(self, request_id: int, timeout: float = 30.0) -> dict:
        assert self.process.stdout is not None
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                raise RuntimeError("MCP server exited before completing JSON-RPC handshake")
            if not self.selector.select(timeout=0.5):
                continue
            line = self.process.stdout.readline()
            if not line:
                raise RuntimeError("MCP stdout closed before the expected response")
            item = json.loads(line)
            if item.get("id") == request_id:
                if "error" in item:
                    raise RuntimeError(f"MCP request {request_id} failed")
                return item["result"]
        raise TimeoutError(f"MCP response {request_id} timed out")

    def request(self, method: str, params: dict) -> dict:
        request_id = self.next_id
        self.next_id += 1
        self.send({"jsonrpc": "2.0", "id": request_id, "method": method, "params": params})
        return self.response(request_id)

    def close(self) -> None:
        self.selector.close()
        self.process.terminate()
        try:
            self.process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=5)


def tool_json(reply: dict):
    """Decode the MCP text block instead of searching escaped JSON output."""
    for block in reply.get("content", []):
        if block.get("type") == "text" and isinstance(block.get("text"), str):
            try:
                return json.loads(block["text"])
            except json.JSONDecodeError:
                continue
    structured = reply.get("structuredContent")
    if isinstance(structured, (dict, list)):
        return structured
    raise AssertionError("Tool did not return structured demo JSON")


def normalize(value: str) -> str:
    return "".join(ch for ch in value.lower() if ch.isalnum())


def handshake(session: StdioSession) -> dict[str, str]:
    initialized = session.request("initialize", {
        "protocolVersion": "2025-06-18",
        "capabilities": {},
        "clientInfo": {"name": "familytree-ci", "version": "0.1.0"}
    })
    if "serverInfo" not in initialized:
        raise AssertionError("MCP initialize response missing serverInfo")
    session.send({"jsonrpc": "2.0", "method": "notifications/initialized"})
    tools = session.request("tools/list", {})["tools"]
    names = {tool["name"] for tool in tools}
    by_normalized = {normalize(name): name for name in names}
    required = {"familyoverview", "listdemopeople", "inspectdemoperson",
                "proposedemoperson", "listdemodrafts"}
    if not required.issubset(by_normalized):
        raise AssertionError(f"Expected fictional MCP tools missing; found: {sorted(names)}")
    return by_normalized


def call_tool(session: StdioSession, tools: dict[str, str], normalized_name: str, arguments: dict):
    return tool_json(session.request("tools/call", {
        "name": tools[normalized_name],
        "arguments": arguments
    }))


def check_people(people) -> None:
    if not isinstance(people, list) or not 1 <= len(people) <= 32:
        raise AssertionError("ListDemoPeople did not return a bounded fictional list")
    for person in people:
        if not isinstance(person, dict) or "id" not in person or "name" not in person:
            raise AssertionError("ListDemoPeople omitted a fictional id or name")
        if "Jamula" in str(person.get("name")):
            raise AssertionError("ListDemoPeople returned a non-synthetic name")


def main() -> None:
    first = StdioSession()
    try:
        tools = handshake(first)
        overview = call_tool(first, tools, "familyoverview", {})
        if not isinstance(overview, dict) or overview.get("syntheticOnly") is not True:
            raise AssertionError("MCP overview did not confirm synthetic-only scope")
        check_people(call_tool(first, tools, "listdemopeople", {}))
        staged = call_tool(first, tools, "proposedemoperson", {"displayName": "Fictional Proposal"})
        if staged.get("Status") != "pending" or staged.get("Persisted") is not False or staged.get("Approved") is not False:
            raise AssertionError("MCP proposal must remain unapproved, pending and in memory")
        probe = call_tool(first, tools, "proposedemoperson", {"displayName": PROBE_NAME})
        if probe.get("Status") != "pending" or probe.get("Approved") is not False or probe.get("Persisted") is not False:
            raise AssertionError("Restart probe was not pending and unpersisted")
        listed = call_tool(first, tools, "listdemodrafts", {})
        if not isinstance(listed, list) or not any(draft.get("Summary") == PROBE_NAME for draft in listed):
            raise AssertionError("In-memory staged proposal was not discoverable")
    finally:
        first.close()

    second = StdioSession()
    try:
        tools = handshake(second)
        listed = call_tool(second, tools, "listdemodrafts", {})
        if not isinstance(listed, list) or any(draft.get("Summary") == PROBE_NAME for draft in listed):
            raise AssertionError("An in-memory draft survived process restart")
        check_people(call_tool(second, tools, "listdemopeople", {}))
    finally:
        second.close()
    print("PASS MCP stdio handshake, ListDemoPeople, and restart drops in-memory drafts")


if __name__ == "__main__":
    main()
