#!/usr/bin/env python3
"""
An MCP server over the bridge, for clients that have no shell.

Speaks JSON-RPC 2.0 on stdio and exposes every command the connected Editor reports, plus a few
composites that need client-side polling (waiting out a domain reload, recompiling and reporting).
Tool schemas come from the Editor itself, so a project that adds its own [BridgeCommand] methods
gets them as MCP tools with no change here.

No SDK dependency: the wire format is small enough to implement directly, and a zero-dependency
server is one less thing to install inside a Unity project.
"""

from __future__ import annotations

import json
import sys
from typing import Any, Dict, List, Optional

PROTOCOL_VERSION = "2024-11-05"
SERVER_NAME = "unity-bridge"
SERVER_VERSION = "0.1.0"

JSON_TYPES = {"string", "number", "integer", "boolean", "array", "object"}


def tool_name(command: str) -> str:
    """MCP tool names allow no dots, so scene.open becomes unity_scene_open."""
    return "unity_" + command.replace(".", "_").replace("-", "_")


def command_name(tool: str) -> str:
    return tool[len("unity_"):].replace("_", ".") if tool.startswith("unity_") else tool


class Server:
    def __init__(self, bridge):
        self.bridge = bridge
        self.initialised = False
        self.tools: Dict[str, Dict[str, Any]] = {}
        self.command_for_tool: Dict[str, str] = {}

    # ------------------------------------------------------------------ tool catalogue

    def refresh_tools(self) -> None:
        self.tools = {}
        self.command_for_tool = {}

        try:
            listing = self.bridge.result("bridge.commands", timeout=30.0, retry_seconds=30.0)
            commands = listing.get("commands") or []
        except Exception:
            commands = []

        for entry in commands:
            command = entry.get("name")
            if not command:
                continue

            properties: Dict[str, Any] = {}
            required: List[str] = []
            for argument in entry.get("args") or []:
                kind = argument.get("type", "string")
                if kind not in JSON_TYPES:
                    kind = "string"
                schema: Dict[str, Any] = {"type": kind}
                if argument.get("summary"):
                    schema["description"] = argument["summary"]
                if kind == "array":
                    schema["items"] = {"type": "string"}
                properties[argument["name"]] = schema
                if argument.get("required"):
                    required.append(argument["name"])

            description = entry.get("summary") or ("The Unity Editor command %s." % command)
            if entry.get("mutating"):
                description += " Changes project or Editor state."

            name = tool_name(command)
            self.tools[name] = {
                "name": name,
                "description": description,
                "inputSchema": {
                    "type": "object",
                    "properties": properties,
                    "required": required,
                    "additionalProperties": True,
                },
            }
            self.command_for_tool[name] = command

        for name, definition in self.composite_tools().items():
            self.tools[name] = definition

    @staticmethod
    def composite_tools() -> Dict[str, Dict[str, Any]]:
        return {
            "unity_wait_until_ready": {
                "name": "unity_wait_until_ready",
                "description": (
                    "Wait until the Editor has finished compiling, importing and reloading its domain, "
                    "then report its state. Use this after anything that triggers a recompile, because a "
                    "reload drops the connection and commands fail until it finishes."
                ),
                "inputSchema": {
                    "type": "object",
                    "properties": {"timeoutSeconds": {"type": "number", "description": "Default 300."}},
                    "required": [],
                },
            },
            "unity_recompile_and_report": {
                "name": "unity_recompile_and_report",
                "description": (
                    "Recompile the project's scripts, wait out the domain reload, and return the compile "
                    "errors and warnings. The one call to use after editing C# files."
                ),
                "inputSchema": {
                    "type": "object",
                    "properties": {"timeoutSeconds": {"type": "number", "description": "Default 600."}},
                    "required": [],
                },
            },
            "unity_refresh_and_report": {
                "name": "unity_refresh_and_report",
                "description": (
                    "Refresh the asset database so files changed outside the Editor are imported, wait for "
                    "the import to finish, and report anything the import logged."
                ),
                "inputSchema": {
                    "type": "object",
                    "properties": {"timeoutSeconds": {"type": "number", "description": "Default 600."}},
                    "required": [],
                },
            },
        }

    # ---------------------------------------------------------------------- dispatch

    def handle(self, message: Dict[str, Any]) -> Optional[Dict[str, Any]]:
        method = message.get("method")
        request_id = message.get("id")
        params = message.get("params") or {}

        if method is None:
            return None

        # Notifications carry no id and must not be answered.
        if request_id is None:
            return None

        try:
            if method == "initialize":
                return self.ok(request_id, self.initialize(params))
            if method == "ping":
                return self.ok(request_id, {})
            if method == "tools/list":
                if not self.tools:
                    self.refresh_tools()
                return self.ok(request_id, {"tools": list(self.tools.values())})
            if method == "tools/call":
                return self.ok(request_id, self.call_tool(params))
            if method in ("resources/list", "prompts/list"):
                return self.ok(request_id, {"resources": [], "prompts": []})
            return self.error(request_id, -32601, "Unknown method '%s'." % method)
        except Exception as error:
            return self.error(request_id, -32603, "%s: %s" % (type(error).__name__, error))

    def initialize(self, params: Dict[str, Any]) -> Dict[str, Any]:
        self.initialised = True
        requested = params.get("protocolVersion") or PROTOCOL_VERSION
        self.refresh_tools()

        instructions = (
            "Drives a running Unity Editor for the project at %s.\n"
            "Tools map one to one onto the Editor's own bridge commands: unity_scene_open is scene.open.\n"
            "unity_script_eval compiles and runs arbitrary C# inside the Editor and is the escape hatch "
            "for anything the typed tools do not cover.\n"
            "Anything that recompiles scripts or enters Play mode reloads the Editor's domain, which drops "
            "the connection for a few seconds: follow those calls with unity_wait_until_ready.\n"
            "unity_console_read answers even while the Editor is busy, because the console is mirrored to "
            "a file."
        ) % self.bridge.project

        return {
            "protocolVersion": requested if requested == PROTOCOL_VERSION else PROTOCOL_VERSION,
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": SERVER_NAME, "version": SERVER_VERSION},
            "instructions": instructions,
        }

    def call_tool(self, params: Dict[str, Any]) -> Dict[str, Any]:
        name = params.get("name") or ""
        arguments = params.get("arguments") or {}

        if not self.tools:
            self.refresh_tools()

        if name in self.composite_tools():
            return self.call_composite(name, arguments)

        command = self.command_for_tool.get(name)
        if not command:
            # The Editor may have reloaded with a different command set.
            self.refresh_tools()
            command = self.command_for_tool.get(name)
        if not command:
            return self.text_result("No tool named '%s'." % name, is_error=True)

        timeout = float(arguments.pop("timeoutSeconds", 120.0))
        try:
            result = self.bridge.result(command, arguments, timeout=timeout, retry_seconds=15.0)
            return self.text_result(json.dumps(result, indent=2, ensure_ascii=False))
        except Exception as error:
            detail = getattr(error, "detail", None)
            message = str(error)
            if detail:
                message += "\n" + json.dumps(detail, indent=2, ensure_ascii=False)
            return self.text_result(message, is_error=True)

    def call_composite(self, name: str, arguments: Dict[str, Any]) -> Dict[str, Any]:
        try:
            if name == "unity_wait_until_ready":
                status = self.bridge.wait_until_ready(timeout=float(arguments.get("timeoutSeconds", 300)))
                return self.text_result(json.dumps(status, indent=2, ensure_ascii=False))

            if name == "unity_recompile_and_report":
                timeout = float(arguments.get("timeoutSeconds", 600))
                before = int(self.bridge.result("console.read", {"afterSeq": 0, "limit": 1},
                                                timeout=30.0).get("sequence", 0))
                self.bridge.result("editor.recompile", timeout=60.0, retry_seconds=30.0)
                status = self.bridge.wait_until_ready(timeout=timeout)
                logs = self.bridge.console_since(before)
                entries = logs.get("entries") or []
                errors = [item for item in entries
                          if item.get("level") in ("error", "exception", "assert")]
                return self.text_result(json.dumps({
                    "state": status.get("state"),
                    "errorCount": len(errors),
                    "errors": errors,
                    "entries": entries,
                }, indent=2, ensure_ascii=False), is_error=bool(errors))

            if name == "unity_refresh_and_report":
                timeout = float(arguments.get("timeoutSeconds", 600))
                before = int(self.bridge.result("console.read", {"afterSeq": 0, "limit": 1},
                                                timeout=30.0).get("sequence", 0))
                self.bridge.result("editor.refresh", {"synchronous": True}, timeout=timeout,
                                   retry_seconds=30.0)
                status = self.bridge.wait_until_ready(timeout=timeout)
                logs = self.bridge.console_since(before)
                return self.text_result(json.dumps({
                    "state": status.get("state"),
                    "entries": logs.get("entries") or [],
                }, indent=2, ensure_ascii=False))
        except Exception as error:
            return self.text_result("%s: %s" % (type(error).__name__, error), is_error=True)

        return self.text_result("Unhandled composite tool '%s'." % name, is_error=True)

    # ----------------------------------------------------------------------- framing

    @staticmethod
    def text_result(text: str, is_error: bool = False) -> Dict[str, Any]:
        return {"content": [{"type": "text", "text": text}], "isError": is_error}

    @staticmethod
    def ok(request_id: Any, result: Any) -> Dict[str, Any]:
        return {"jsonrpc": "2.0", "id": request_id, "result": result}

    @staticmethod
    def error(request_id: Any, code: int, message: str) -> Dict[str, Any]:
        return {"jsonrpc": "2.0", "id": request_id, "error": {"code": code, "message": message}}


def serve(bridge) -> None:
    server = Server(bridge)
    stdin = sys.stdin
    stdout = sys.stdout

    while True:
        line = stdin.readline()
        if not line:
            return
        line = line.strip()
        if not line:
            continue

        try:
            message = json.loads(line)
        except Exception:
            stdout.write(json.dumps(Server.error(None, -32700, "Parse error.")) + "\n")
            stdout.flush()
            continue

        if isinstance(message, list):
            responses = [server.handle(item) for item in message]
            responses = [item for item in responses if item is not None]
            if responses:
                stdout.write(json.dumps(responses, ensure_ascii=False) + "\n")
                stdout.flush()
            continue

        response = server.handle(message)
        if response is not None:
            stdout.write(json.dumps(response, ensure_ascii=False) + "\n")
            stdout.flush()


if __name__ == "__main__":
    import os

    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    from ub import Bridge  # noqa: E402

    serve(Bridge())
