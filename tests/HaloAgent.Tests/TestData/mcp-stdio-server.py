#!/usr/bin/env python3
"""Minimal MCP stdio test server for transport integration tests.

Reads JSON-RPC 2.0 messages line by line from stdin, writes responses
line by line to stdout. Only the Python standard library is used.
"""

import json
import sys
import time

DEFAULT_PROTOCOL_VERSION = "2024-11-05"
SERVER_NAME = "mcp-stdio-test-server"
SERVER_VERSION = "0.0.1"
PAGE_SIZE = 2
SECOND_PAGE_CURSOR = "page2"

TOOL_ECHO = {
    "name": "echo",
    "description": "echo text back",
    "inputSchema": {
        "type": "object",
        "properties": {"text": {"type": "string"}},
        "required": ["text"],
    },
}

TOOL_READ_FILE = {
    "name": "read_file",
    "description": "read a file inside the sandbox root",
    "inputSchema": {
        "type": "object",
        "properties": {"path": {"type": "string"}},
        "required": ["path"],
    },
}

TOOL_BOOM = {
    "name": "boom",
    "description": "always fails",
    "inputSchema": {"type": "object", "properties": {}},
}

ALL_TOOLS = [TOOL_ECHO, TOOL_READ_FILE, TOOL_BOOM]


def write_response(message):
    data = json.dumps(message, ensure_ascii=False, separators=(",", ":"))
    sys.stdout.buffer.write((data + "\n").encode("utf-8"))
    sys.stdout.buffer.flush()


def make_result(request_id, result):
    return {"jsonrpc": "2.0", "id": request_id, "result": result}


def make_error(request_id, code, message):
    return {
        "jsonrpc": "2.0",
        "id": request_id,
        "error": {"code": code, "message": message},
    }


def handle_initialize(params):
    version = DEFAULT_PROTOCOL_VERSION
    if isinstance(params, dict) and isinstance(params.get("protocolVersion"), str):
        version = params["protocolVersion"]
    return {
        "protocolVersion": version,
        "capabilities": {"tools": {}},
        "serverInfo": {"name": SERVER_NAME, "version": SERVER_VERSION},
    }


def handle_tools_list(params):
    cursor = None
    if isinstance(params, dict):
        cursor = params.get("cursor")
    if cursor == SECOND_PAGE_CURSOR:
        return {"tools": [ALL_TOOLS[2]]}
    if cursor is None or cursor == "":
        return {"tools": [ALL_TOOLS[0], ALL_TOOLS[1]], "nextCursor": SECOND_PAGE_CURSOR}
    return {"tools": []}


def handle_tools_call(params):
    name = params.get("name") if isinstance(params, dict) else None
    arguments = params.get("arguments") if isinstance(params, dict) else None
    if not isinstance(arguments, dict):
        arguments = {}
    if name == "echo":
        text = arguments.get("text", "")
        if not isinstance(text, str):
            text = str(text)
        return ("result", {"content": [{"type": "text", "text": "echo:" + text}], "isError": False})
    if name == "read_file":
        path = arguments.get("path", "")
        try:
            with open(path, "r", encoding="utf-8") as handle:
                content = handle.read()
            return ("result", {"content": [{"type": "text", "text": content}], "isError": False})
        except FileNotFoundError:
            return ("result", {"content": [{"type": "text", "text": "file not found"}], "isError": True})
        except OSError as exc:
            return ("result", {"content": [{"type": "text", "text": str(exc)}], "isError": True})
    if name == "boom":
        return ("error", {"code": -32000, "message": "boom"})
    return ("error", {"code": -32602, "message": "unknown tool"})


def handle_message(message):
    if not isinstance(message, dict):
        return None
    method = message.get("method")
    if not isinstance(method, str):
        return None
    has_id = "id" in message
    request_id = message.get("id")
    params = message.get("params")

    if method == "notifications/initialized":
        return None

    if method == "shutdown":
        if has_id:
            return ("result", {}, True)
        return (None, None, True)

    if not has_id:
        return None

    if method == "initialize":
        return ("result", handle_initialize(params), False)
    if method == "ping":
        return ("result", {}, False)
    if method == "tools/list":
        return ("result", handle_tools_list(params), False)
    if method == "tools/call":
        kind, payload = handle_tools_call(params)
        return (kind, payload, False)
    if method == "slow":
        time.sleep(30)
        return ("result", {}, False)
    return ("error", {"code": -32601, "message": "method not found"}, False)


def serve():
    sys.stderr.write("mcp stdio test server ready\n")
    sys.stderr.flush()
    stdin_buffer = sys.stdin.buffer
    while True:
        raw = stdin_buffer.readline()
        if not raw:
            break
        try:
            text = raw.decode("utf-8-sig")
        except UnicodeDecodeError:
            continue
        if not text.strip():
            continue
        try:
            message = json.loads(text)
        except ValueError:
            continue
        try:
            outcome = handle_message(message)
        except Exception as exc:  # never crash on a single message
            sys.stderr.write("request handling failed: %s\n" % exc)
            sys.stderr.flush()
            continue
        if outcome is None:
            continue
        kind, payload, should_exit = outcome
        if kind is None:
            break
        request_id = message.get("id")
        if kind == "result":
            write_response(make_result(request_id, payload))
        else:
            write_response(make_error(request_id, payload["code"], payload["message"]))
        if should_exit:
            break


if __name__ == "__main__":
    serve()
