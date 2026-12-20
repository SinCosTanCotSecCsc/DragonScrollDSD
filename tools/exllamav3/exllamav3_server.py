#!/usr/bin/env python3
"""
Minimal OpenAI-compatible HTTP server for exllamav3 (standard library only).

Designed for DragonScrollDSD's local LLM settings:
  - GET  /v1/models
  - POST /v1/chat/completions   (non-streaming; accepts system/user/assistant messages)
  - GET  /health  and  /v1/health

It loads one EXL3 model with exllamav3 and serves requests sequentially.
For Qwen3 / Qwen3.5 models the prompt uses ChatML with a pre-filled empty
thinking block so the model answers directly (no <think> reasoning), which is
what translation with strict JSON output expects.
"""

from __future__ import annotations

import argparse
import json
import sys
import threading
import time
import traceback
import uuid
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

# Keep stdout/stderr usable on Windows consoles with non-UTF-8 code pages.
for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace", line_buffering=True)
    except Exception:
        pass


def log(msg: str) -> None:
    print(f"[{datetime.now().strftime('%H:%M:%S')}] {msg}", flush=True)


def build_arg_parser() -> argparse.ArgumentParser:
    # Imported lazily so --help still works without CUDA initialization.
    from exllamav3 import model_init

    parser = argparse.ArgumentParser(description="OpenAI-compatible server for exllamav3")
    model_init.add_args(
        parser,
        cache=True,
        default_cache_size=12288,
        default_recurrent_cache_size=1.0,
        add_sampling_args=True,
        default_sampling_args={
            "temperature": 0.2,
            "repetition_penalty": 1.0,
            "presence_penalty": 0.0,
            "frequency_penalty": 0.0,
            "penalty_range": 1024,
            "min_p": 0.05,
            "top_k": 0,
            "top_p": 0.95,
        },
        default_chunk_size=2048,
    )
    parser.add_argument("--host", default="127.0.0.1", help="Bind address (default: 127.0.0.1)")
    parser.add_argument("--port", type=int, default=8100, help="Listen port (default: 8100)")
    parser.add_argument("--served-name", default=None, help="Model id shown by /v1/models (default: model folder name)")
    parser.add_argument("--default-max-tokens", type=int, default=2048, help="Default max output tokens (default: 2048)")
    parser.add_argument("--chat-format", choices=["qwen", "chatml"], default="qwen",
                        help="'qwen' = ChatML with empty think block (Qwen3/Qwen3.5); 'chatml' = plain ChatML")
    parser.add_argument("--think", action="store_true", help="Enable thinking (off by default)")
    parser.add_argument("--log-file", default=None, help="Also append log lines to this file")
    return parser


class ServerState:
    model = None
    config = None
    cache = None
    tokenizer = None
    generator = None
    args = None
    served_name = ""
    gen_lock = threading.Lock()
    stop_conditions: list = []


def start_log_file(path: str | None) -> None:
    if not path:
        return
    log_path = Path(path)
    log_path.parent.mkdir(parents=True, exist_ok=True)
    orig_log = log

    def tee(msg: str) -> None:
        line = f"[{datetime.now().strftime('%Y-%m-%d %H:%M:%S')}] {msg}"
        try:
            with log_path.open("a", encoding="utf-8") as f:
                f.write(line + "\n")
        except Exception:
            pass
        orig_log(msg)

    globals()["log"] = tee


def format_prompt(messages: list[dict], args) -> str:
    """Build a Qwen3/Qwen3.5 ChatML prompt from OpenAI-style messages."""
    system_parts: list[str] = []
    turns: list[tuple[str, str]] = []
    for m in messages:
        role = m.get("role")
        content = m.get("content", "")
        if isinstance(content, list):
            texts = []
            for part in content:
                if isinstance(part, dict) and part.get("type") in (None, "text", "input_text"):
                    t = part.get("text")
                    if isinstance(t, str):
                        texts.append(t)
                elif isinstance(part, str):
                    texts.append(part)
            content = "".join(texts)
        elif content is None:
            content = ""
        if role == "system":
            if content.strip():
                system_parts.append(content)
        elif role in ("user", "assistant"):
            turns.append((role, content))
        else:
            # Treat unknown roles as user text so nothing is silently dropped.
            turns.append(("user", content))

    if not turns or turns[-1][0] != "user":
        # The app always ends with a user turn; allow a trailing assistant turn as a prefill.
        pass

    system_text = "\n\n".join(system_parts) if system_parts else "You are a helpful assistant."
    out = f"<|im_start|>system\n{system_text}<|im_end|>\n"
    for role, content in turns:
        out += f"<|im_start|>{role}\n{content}<|im_end|>\n"
    if turns and turns[-1][0] == "assistant":
        # Treat a trailing assistant message as a prefix to continue from.
        out = out[: -len("<|im_end|>\n")]
        return out
    out += "<|im_start|>assistant\n"
    if args.chat_format == "qwen":
        out += "<think>\n" if args.think else "<think>\n\n</think>\n\n"
    return out


def clean_output(text: str) -> str:
    """Strip any leaked reasoning block; translation expects the answer only."""
    if not text:
        return ""
    # Some sampling paths may still emit a leading <think> ... </think> block.
    if "<think>" in text or "</think>" in text:
        idx = text.rfind("</think>")
        if idx >= 0:
            text = text[idx + len("</think>"):]
        else:
            idx = text.find("<think>")
            if idx >= 0:
                text = text[:idx] + text[idx + len("<think>"):]
    return text.lstrip("\r\n")


def make_sampler(args, temperature: float):
    from exllamav3.generator.sampler import ComboSampler

    return ComboSampler(
        rep_p=args.repetition_penalty,
        pres_p=args.presence_penalty,
        freq_p=args.frequency_penalty,
        rep_sustain_range=args.penalty_range,
        rep_decay_range=args.penalty_range,
        temperature=temperature,
        min_p=args.min_p,
        top_k=args.top_k,
        top_p=args.top_p,
        temp_last=not args.temperature_first,
        adaptive_target=args.adaptive_target,
        adaptive_decay=args.adaptive_decay,
    )


def complete_chat(messages: list[dict], temperature: float, max_tokens: int | None, top_p: float | None, top_k: int | None) -> dict:
    state = ServerState
    args = state.args

    prompt = format_prompt(messages, args)
    input_ids = state.tokenizer.encode(prompt, add_bos=False, encode_special_tokens=True)
    prompt_tokens = int(input_ids.shape[-1])
    cache_limit = int(state.cache.max_num_tokens)

    want = int(max_tokens) if max_tokens else int(args.default_max_tokens)
    want = max(1, min(want, cache_limit))
    if prompt_tokens >= cache_limit - 32:
        raise ValueError(
            f"Prompt is too long for the configured cache ({prompt_tokens} tokens, limit {cache_limit}). "
            "Lower the batch size / mod background length, or start the server with a larger -cs value."
        )
    if prompt_tokens + want > cache_limit:
        want = cache_limit - prompt_tokens

    # Per-request sampling overrides (temperature comes from the app).
    sampler = make_sampler(args, max(0.0, float(temperature)))
    t0 = time.time()
    with state.gen_lock:
        content, last = state.generator.generate(
            prompt=prompt,
            max_new_tokens=want,
            completion_only=True,
            encode_special_tokens=True,
            stop_conditions=state.stop_conditions,
            sampler=sampler,
            return_last_results=True,
        )
    elapsed = time.time() - t0
    content = clean_output(content or "")
    out_ids = state.tokenizer.encode(content, add_bos=False, encode_special_tokens=False)
    completion_tokens = int(out_ids.shape[-1]) if content else 0
    tps = completion_tokens / elapsed if elapsed > 0 else 0.0
    log(f"chat: prompt={prompt_tokens} tok, out={completion_tokens} tok, {elapsed:.2f}s ({tps:.1f} tok/s)")

    finish_reason = "stop"
    if isinstance(last, dict) and not last.get("eos", False) and completion_tokens >= want:
        finish_reason = "length"

    return {
        "id": "chatcmpl-" + uuid.uuid4().hex[:24],
        "object": "chat.completion",
        "created": int(time.time()),
        "model": state.served_name,
        "choices": [
            {
                "index": 0,
                "message": {"role": "assistant", "content": content},
                "finish_reason": finish_reason,
            }
        ],
        "usage": {
            "prompt_tokens": prompt_tokens,
            "completion_tokens": completion_tokens,
            "total_tokens": prompt_tokens + completion_tokens,
        },
    }


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "exllamav3-openai/1.0"

    # ---------- helpers ----------
    def _send_json(self, status: int, payload: dict) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _read_json(self) -> dict:
        length = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(length) if length > 0 else b""
        if not raw:
            return {}
        return json.loads(raw.decode("utf-8"))

    def log_message(self, fmt, *args):  # silence default per-request stderr noise
        pass

    # ---------- routes ----------
    def do_OPTIONS(self):
        self.send_response(204)
        self.send_header("Allow", "GET, POST, OPTIONS")
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_GET(self):
        path = self.path.split("?", 1)[0].rstrip("/") or "/"
        if path in ("/health", "/v1/health", "/"):
            self._send_json(200, {
                "status": "ok",
                "model": ServerState.served_name,
                "context_length": int(ServerState.cache.max_num_tokens),
            })
            return
        if path in ("/v1/models", "/models"):
            self._send_json(200, {
                "object": "list",
                "data": [
                    {
                        "id": ServerState.served_name,
                        "object": "model",
                        "created": int(getattr(ServerState, "loaded_at", time.time())),
                        "owned_by": "exllamav3",
                    }
                ],
            })
            return
        self._send_json(404, {"error": {"message": f"Unknown endpoint: {path}", "type": "invalid_request_error"}})

    def do_POST(self):
        path = self.path.split("?", 1)[0].rstrip("/") or "/"
        if path not in ("/v1/chat/completions", "/chat/completions"):
            self._send_json(404, {"error": {"message": f"Unknown endpoint: {path}", "type": "invalid_request_error"}})
            return
        try:
            req = self._read_json()
        except Exception as e:
            self._send_json(400, {"error": {"message": f"Invalid JSON body: {e}", "type": "invalid_request_error"}})
            return

        if req.get("stream"):
            self._send_json(400, {"error": {"message": "Streaming is not supported by this server; send stream=false.", "type": "invalid_request_error"}})
            return

        messages = req.get("messages")
        if not isinstance(messages, list) or not messages:
            self._send_json(400, {"error": {"message": "'messages' must be a non-empty array.", "type": "invalid_request_error"}})
            return

        temperature = req.get("temperature")
        if temperature is None:
            temperature = ServerState.args.temperature
        try:
            result = complete_chat(
                messages,
                float(temperature),
                req.get("max_tokens") or req.get("max_completion_tokens"),
                req.get("top_p"),
                req.get("top_k"),
            )
        except ValueError as e:
            self._send_json(400, {"error": {"message": str(e), "type": "invalid_request_error"}})
            return
        except Exception as e:
            log("ERROR during generation:\n" + traceback.format_exc())
            self._send_json(500, {"error": {"message": f"{type(e).__name__}: {e}", "type": "server_error"}})
            return
        self._send_json(200, result)


def main() -> int:
    parser = build_arg_parser()
    args = parser.parse_args()
    start_log_file(args.log_file)

    if not Path(args.model_dir).is_dir():
        log(f"Model directory not found: {args.model_dir}")
        return 2

    # Avoid the user's system HTTP proxy for anything local. (Model loading does not use network.)
    ServerState.args = args
    ServerState.served_name = args.served_name or Path(args.model_dir.rstrip("\\/")).name

    import torch
    from exllamav3 import Generator, model_init

    log(f"Loading model: {args.model_dir}")
    log(f"cache_size={args.cache_size} tokens, cache_quant={args.cache_quant}, think={args.think}, chat_format={args.chat_format}")
    t0 = time.time()
    model, config, cache, tokenizer = model_init.init(args, progress=False)
    state = ServerState
    state.model = model
    state.config = config
    state.cache = cache
    state.tokenizer = tokenizer
    state.generator = Generator(
        model=model,
        cache=cache,
        tokenizer=tokenizer,
        max_batch_size=1,
        max_chunk_size=2048,
        cpu_cache_size=0,
        recurrent_cache_size=int(args.recurrent_cache_size * 1024 ** 3),
    )
    state.stop_conditions = [
        sc for sc in (tokenizer.eos_token_id, tokenizer.single_id("<|im_end|>"), "<|im_end|>") if sc is not None and sc != -1
    ]
    state.loaded_at = time.time()

    try:
        free, total = torch.cuda.mem_get_info()
        log(f"Model loaded in {time.time() - t0:.1f}s. CUDA free={free / 1024 ** 3:.2f} GiB / total={total / 1024 ** 3:.2f} GiB")
    except Exception:
        pass

    server = ThreadingHTTPServer((args.host, args.port), Handler)
    server.daemon_threads = True
    log(f"OpenAI-compatible endpoint ready: http://{args.host}:{args.port}/v1  (model id: {ServerState.served_name}, context: {cache.max_num_tokens} tokens)")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        log("Shutting down...")
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
