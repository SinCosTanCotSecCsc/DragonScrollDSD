#!/usr/bin/env python3
"""Tiny local mock LLM server for demos / manual end-to-end tests (not used in production).

It implements Ollama /api/tags + /api/chat and OpenAI-compatible /v1/models + /v1/chat/completions.
Translations are deterministic pseudo-translations that honour the glossary, preserve tags/newlines
and add a Chinese marker, which is enough to exercise the full GUI workflow without a real model.
"""
from __future__ import annotations

import argparse
import json
import re
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

MARKER = "【待翻译文本】"
DELAY_SECONDS = 0.0
LOG_FILE: str | None = None
PLACEHOLDER_RE = re.compile(r"<[^<>]+>|\{[^{}]*\}|%[A-Za-z0-9_]+%|%[sdif]|\$\w+|\\n")


def replace_prose(text: str, glossary: dict[str, str]) -> str:
    """Apply glossary terms only outside tags/placeholders, like a well-behaved model."""
    parts = []
    pos = 0
    for m in PLACEHOLDER_RE.finditer(text):
        chunk = text[pos:m.start()]
        for src in sorted(glossary, key=len, reverse=True):
            chunk = chunk.replace(src, glossary[src])
        parts.append(chunk)
        parts.append(m.group(0))
        pos = m.end()
    tail = text[pos:]
    for src in sorted(glossary, key=len, reverse=True):
        tail = tail.replace(src, glossary[src])
    parts.append(tail)
    return "".join(parts)


def mock_translate(user_prompt: str) -> str:
    glossary: dict[str, str] = {}
    for line in user_prompt.split("\n"):
        line = line.strip()
        if line.startswith("- ") and " => " in line:
            src, dst = line[2:].split(" => ", 1)
            glossary[src] = dst
    idx = user_prompt.rfind(MARKER)
    if idx < 0:
        return json.dumps({"translations": []}, ensure_ascii=False)
    rest = user_prompt[idx + len(MARKER):].lstrip("\r\n")
    line = rest.split("\n", 1)[0].strip()
    items = json.loads(line)
    out = []
    for item in items:
        text = item["text"]
        translated = replace_prose(text, glossary)
        out.append({"id": item["id"], "translation": "【模拟译文】" + translated})
    return json.dumps({"translations": out}, ensure_ascii=False)


class Handler(BaseHTTPRequestHandler):
    server_version = "MockLLM/1.0"

    def log_message(self, fmt, *args):  # noqa: A002
        pass

    def _json(self, status: int, payload: dict) -> None:
        raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self):  # noqa: N802
        if self.path.rstrip("/").endswith("/api/tags"):
            self._json(200, {"models": [{"name": "mock-qwen2.5:7b"}, {"name": "mock-llama3:8b"}]})
        elif self.path.rstrip("/").endswith("/v1/models"):
            self._json(200, {"object": "list", "data": [{"id": "mock-local-model", "object": "model"}]})
        else:
            self._json(404, {"error": "not found"})

    def do_POST(self):  # noqa: N802
        length = int(self.headers.get("Content-Length", "0") or 0)
        try:
            body = json.loads(self.rfile.read(length).decode("utf-8"))
        except Exception:
            self._json(400, {"error": {"message": "invalid json"}})
            return
        messages = body.get("messages", [])
        system = messages[0].get("content", "") if messages else ""
        user = messages[1].get("content", "") if len(messages) > 1 else ""
        if LOG_FILE:
            try:
                with open(LOG_FILE, "a", encoding="utf-8") as fh:
                    fh.write(json.dumps({"system": system, "user": user}, ensure_ascii=False) + "\n")
            except OSError:
                pass
        if "连通性测试" in system:
            content = "正常"
        else:
            if DELAY_SECONDS > 0:
                time.sleep(DELAY_SECONDS)
            content = mock_translate(user)
        if self.path.rstrip("/").endswith("/api/chat"):
            self._json(200, {"model": body.get("model", ""), "message": {"role": "assistant", "content": content}, "done": True})
        elif self.path.rstrip("/").endswith("/chat/completions"):
            self._json(200, {"id": "mock", "object": "chat.completion", "choices": [{"index": 0, "message": {"role": "assistant", "content": content}, "finish_reason": "stop"}]})
        else:
            self._json(404, {"error": {"message": "not found"}})


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=11439)
    parser.add_argument("--delay", type=float, default=0.0, help="artificial delay in seconds before each chat response")
    parser.add_argument("--log-file", default=None, help="optional JSONL file receiving every prompt for inspection")
    args = parser.parse_args()
    global DELAY_SECONDS, LOG_FILE
    DELAY_SECONDS = max(0.0, args.delay)
    LOG_FILE = args.log_file
    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    print(f"Mock LLM listening on http://127.0.0.1:{args.port}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
