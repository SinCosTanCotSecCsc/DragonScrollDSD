#!/usr/bin/env python3
"""Tiny mock of the Nexus Mods API v3 mod-page endpoints for offline GUI/API tests.

Endpoints:
  GET   /v3/games/{game_domain}/mods/{game_scoped_id}
  PATCH /v3/mods/{id}            (requires an `apikey` header)

Use with the app's DRAGONSCROLL_NEXUS_API_BASE environment variable, e.g.
  set DRAGONSCROLL_NEXUS_API_BASE=http://127.0.0.1:18089/v3
"""
from __future__ import annotations

import argparse
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

STATE = {
    "id": "7318624411518",
    "game_scoped_id": "139134",
    "game_domain": "skyrimspecialedition",
    "name": "Mock Nexus Mod Page",
    "author": "Demo Author",
    "uploader": "DemoUploader",
    "version": "1.0.0",
    "description": "[b]Mock Mod[/b]\n\nA small quest mod about a lighthouse keeper.<br />\nRead the [url=https://example.com]author notes[/url].",
    "summary": "A lighthouse mystery mod.",
}
STATE_FILE: str | None = None


def load_state() -> None:
    global STATE
    if STATE_FILE and os.path.exists(STATE_FILE):
        try:
            STATE.update(json.load(open(STATE_FILE, encoding="utf-8")))
        except (OSError, ValueError):
            pass


def save_state() -> None:
    if STATE_FILE:
        try:
            json.dump(STATE, open(STATE_FILE, "w", encoding="utf-8"), ensure_ascii=False, indent=2)
        except OSError:
            pass


def problem(status: int, title: str, detail: str) -> tuple[int, dict]:
    return status, {"type": "about:blank", "title": title, "status": status, "detail": detail}


class Handler(BaseHTTPRequestHandler):
    server_version = "MockNexus/1.0"

    def log_message(self, fmt, *args):  # noqa: A002
        pass

    def _send(self, status: int, payload: dict | None = None) -> None:
        raw = b"" if payload is None else json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        if raw:
            self.wfile.write(raw)

    def _parts(self) -> list[str]:
        return [p for p in self.path.split("?", 1)[0].split("/") if p]

    def do_GET(self):  # noqa: N802
        parts = self._parts()
        # /v3/games/{game}/mods/{scoped_id}
        if len(parts) == 5 and parts[:2] == ["v3", "games"] and parts[3] == "mods":
            state = STATE
            if parts[4] != state["game_scoped_id"]:
                self._send(*problem(404, "Not Found", "Unknown mock mod id"))
                return
            data = {
                "id": state["id"],
                "game_scoped_id": state["game_scoped_id"],
                "game_id": "1704",
                "name": state["name"],
                "description": state["description"],
                "version": state["version"],
                "author": state["author"],
                "uploader": {"id": "1", "name": state["uploader"]},
            }
            self._send(200, {"data": data})
            return
        self._send(*problem(404, "Not Found", "Unknown endpoint"))

    def do_PATCH(self):  # noqa: N802
        parts = self._parts()
        if not (len(parts) == 3 and parts[:2] == ["v3", "mods"]):
            self._send(*problem(404, "Not Found", "Unknown endpoint"))
            return
        api_key = self.headers.get("apikey", "")
        if not api_key:
            self._send(*problem(401, "Unauthorized", "Missing apikey header"))
            return
        if api_key == "forbidden-key":
            self._send(*problem(403, "Forbidden", "Not a member of the mod team"))
            return
        try:
            length = int(self.headers.get("Content-Length", "0") or 0)
            body = json.loads(self.rfile.read(length).decode("utf-8"))
        except (ValueError, UnicodeDecodeError):
            self._send(*problem(400, "Bad Request", "Invalid JSON body"))
            return
        if parts[2] != STATE["id"]:
            self._send(*problem(404, "Not Found", "Unknown mod id"))
            return
        if "summary" in body:
            if not isinstance(body["summary"], str) or not body["summary"].strip() or len(body["summary"]) > 350:
                self._send(*problem(422, "Validation Failed", "summary must be 1..350 characters"))
                return
            STATE["summary"] = body["summary"]
        if "description" in body:
            if not isinstance(body["description"], str) or not body["description"].strip():
                self._send(*problem(422, "Validation Failed", "description must not be blank"))
                return
            STATE["description"] = body["description"]
        save_state()
        self._send(204)


def main() -> None:
    global STATE_FILE
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=18089)
    parser.add_argument("--state", default=None, help="optional JSON file persisting mock page state")
    args = parser.parse_args()
    STATE_FILE = args.state
    load_state()
    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    print(f"Mock Nexus API listening on http://127.0.0.1:{args.port}/v3", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
