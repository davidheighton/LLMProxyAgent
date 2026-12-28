"""Prometheus exporter for the agents' LLM requests. Python standard library only.

Sources, all read-only:
  * trajectories.db  - every request an agent makes (agent, role, model, wall time, and the model server's own
                       timings inside the raw response). Works the same for Ollama and llama.cpp brains.
  * Ollama /api/ps   - which models are loaded and how much VRAM each holds.
  * nvidia-smi       - GPU load, memory, temperature and power.

Counters start at zero when the exporter starts; Prometheus keeps the history. Prompt and response text is never
exported.

  python llm_exporter.py [--port 9471] [--db PATH] [--ollama URL]
"""
import argparse
import json
import os
import sqlite3
import subprocess
import threading
import time
import urllib.request
from collections import defaultdict
from contextlib import closing
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

DEFAULT_DB = os.path.join(os.environ.get("LOCALAPPDATA", ""), "LLMSurvivingProxyAgent", "trajectories.db")
BUCKETS = (0.25, 0.5, 1, 1.5, 2, 3, 5, 8, 12, 20, 30, 45, 60, 100, 180, 300)
PHASES = ("wait", "load", "prompt", "generate")
OUTCOMES = ("ok", "timeout", "server_error", "rejected", "abandoned", "other")
# A request still marked in progress after this long belongs to a process that died; the HTTP timeout is 300 s.
ABANDONED_AFTER_SECONDS = 900
SEED_ROWS = 3000
SEED_SECONDS = 86400
BATCH_ROWS = 2000

COLUMNS = "rowid, agent_id, role, provider, model, attempt, started_at, completed_at, succeeded, in_progress, error"


def parse_time(text):
    """ISO 8601 with .NET's seven fractional digits, as a Unix timestamp."""
    main, dot, rest = text.partition(".")
    if dot:
        digits = "".join(c for c in rest[:9] if c.isdigit())[:6]
        zone = rest[len(rest) - 6:] if rest[-6:-5] in "+-" else "+00:00"
        text = f"{main}.{digits}{zone}"
    value = datetime.fromisoformat(text.replace("Z", "+00:00"))
    return (value if value.tzinfo else value.replace(tzinfo=timezone.utc)).timestamp()


def json_documents(text):
    """llama.cpp deliberation stores two responses one after the other, so read every JSON object in the text."""
    decoder, position, found = json.JSONDecoder(), 0, []
    text = text or ""
    while (position := text.find("{", position)) >= 0:
        try:
            value, position = decoder.raw_decode(text, position)
        except ValueError:
            break
        found.append(value)
    return found


def parse_usage(response):
    """Token counts and server-side seconds, or None when the response carries no timings (failed requests)."""
    usage = dict.fromkeys(("prompt_tokens", "cached_tokens", "output_tokens", "load", "prompt", "generate"), 0.0)
    measured = False
    for body in json_documents(response):
        if "eval_duration" in body or "prompt_eval_duration" in body:  # Ollama, nanoseconds
            measured = True
            usage["prompt_tokens"] += body.get("prompt_eval_count") or 0
            usage["cached_tokens"] += body.get("prompt_eval_cached_count") or 0
            usage["output_tokens"] += body.get("eval_count") or 0
            usage["load"] += (body.get("load_duration") or 0) / 1e9
            usage["prompt"] += (body.get("prompt_eval_duration") or 0) / 1e9
            usage["generate"] += (body.get("eval_duration") or 0) / 1e9
        elif isinstance(body.get("timings"), dict):  # llama-server, milliseconds
            measured = True
            timings = body["timings"]
            cached = timings.get("cache_n") or 0
            usage["prompt_tokens"] += cached + (timings.get("prompt_n") or 0)
            usage["cached_tokens"] += cached
            usage["output_tokens"] += timings.get("predicted_n") or 0
            usage["prompt"] += (timings.get("prompt_ms") or 0) / 1e3
            usage["generate"] += (timings.get("predicted_ms") or 0) / 1e3
    return usage if measured else None


def classify(succeeded, error):
    if succeeded:
        return "ok"
    text = (error or "").lower()
    if "timeout" in text or "timed out" in text:
        return "timeout"
    if "returned http" in text or "connection" in text or "actively refused" in text:
        return "server_error"
    # The model answered, but the agent refused the answer.
    return "rejected" if text else "other"


def escape(value):
    return str(value).replace("\\", "\\\\").replace("\n", "\\n").replace('"', '\\"')


def sample(name, labels, value):
    text = ",".join(f'{key}="{escape(item)}"' for key, item in labels)
    return f"{name}{{{text}}} {value:.10g}" if text else f"{name} {value:.10g}"


class Requests:
    """Follows llm_interactions by rowid. The recorder upserts, so a request keeps its rowid when it completes."""

    def __init__(self, path):
        self.path = path
        self.last = None
        self.pending = {}
        self.requests = defaultdict(float)  # (agent, role, model, outcome)
        self.totals = defaultdict(float)  # (metric, agent, role, model, extra label or None)
        self.buckets = {}  # (role, model) -> counts per bucket, last one is +Inf
        self.sums = defaultdict(float)  # (role, model)
        self.known = set()
        self.deferred = []

    def connect(self):
        uri = "file:" + self.path.replace("\\", "/").replace("?", "%3f").replace("#", "%23") + "?mode=ro"
        return closing(sqlite3.connect(uri, uri=True, timeout=2))

    def introduce(self, agent, role, model):
        """Expose a new series at zero first; otherwise rate() and increase() never see its first request."""
        if (agent, role, model) in self.known:
            return False
        self.known.add((agent, role, model))
        for outcome in OUTCOMES:
            self.requests[agent, role, model, outcome] += 0
        for metric in ("duration", "prompt_tokens", "cached_tokens", "output_tokens", "retries"):
            self.totals[metric, agent, role, model, None] += 0
        for phase in PHASES:
            self.totals["phase", agent, role, model, phase] += 0
        self.buckets.setdefault((role, model), [0] * (len(BUCKETS) + 1))
        self.sums[role, model] += 0
        return True

    def seed(self, db, now):
        self.last = db.execute("SELECT COALESCE(MAX(rowid), 0) FROM llm_interactions").fetchone()[0]
        for row in db.execute(
                f"SELECT {COLUMNS} FROM llm_interactions WHERE rowid > ? AND rowid <= ?",
                (self.last - SEED_ROWS, self.last)):
            age = now - parse_time(row[6])
            if age < SEED_SECONDS:
                self.introduce(row[1], row[2], row[4])
            if row[9] and age < ABANDONED_AFTER_SECONDS:
                self.pending[row[0]] = row

    def poll(self, now):
        ready, self.deferred = self.deferred, []
        for event in ready:
            self.count(*event)
        with self.connect() as db:
            if self.last is None:
                self.seed(db, now)
                return
            rows = db.execute(
                f"SELECT {COLUMNS}, response FROM llm_interactions WHERE rowid > ? ORDER BY rowid LIMIT ?",
                (self.last, BATCH_ROWS)).fetchall()
            waiting = list(self.pending)
            for start in range(0, len(waiting), 500):
                part = waiting[start:start + 500]
                marks = ",".join("?" * len(part))
                rows += db.execute(
                    f"SELECT {COLUMNS}, response FROM llm_interactions WHERE rowid IN ({marks})", part).fetchall()
        for row in rows:
            self.last = max(self.last, row[0])
            self.observe(row, now)

    def observe(self, row, now):
        rowid, agent, role, _, model, attempt, started, completed, succeeded, in_progress, error, response = row
        begun = parse_time(started)
        if in_progress and now - begun < ABANDONED_AFTER_SECONDS:
            self.pending[rowid] = row[:-1]
            self.introduce(agent, role, model)
            return
        self.pending.pop(rowid, None)
        if in_progress:
            event = (agent, role, model, attempt, "abandoned", None, None)
        else:
            event = (agent, role, model, attempt, classify(succeeded, error),
                     max(0.0, parse_time(completed) - begun), parse_usage(response))
        if self.introduce(agent, role, model):
            self.deferred.append(event)
        else:
            self.count(*event)

    def count(self, agent, role, model, attempt, outcome, duration, usage):
        key = (agent, role, model)
        self.requests[(*key, outcome)] += 1
        if attempt > 1:
            self.totals[("retries", *key, None)] += 1
        if duration is None:
            return
        self.totals[("duration", *key, None)] += duration
        self.sums[role, model] += duration
        counts = self.buckets[role, model]
        for index, bound in enumerate(BUCKETS):
            if duration <= bound:
                counts[index] += 1
        counts[-1] += 1
        if usage is None:
            return
        for metric in ("prompt_tokens", "cached_tokens", "output_tokens"):
            self.totals[(metric, *key, None)] += usage[metric]
        for phase in ("load", "prompt", "generate"):
            self.totals[("phase", *key, phase)] += usage[phase]
        # Wall time the server does not account for: queueing for a free slot, plus HTTP and JSON overhead.
        busy = usage["load"] + usage["prompt"] + usage["generate"]
        self.totals[("phase", *key, "wait")] += max(0.0, duration - busy)

    def render(self):
        def base(agent, role, model):
            return [("agent", agent), ("role", role), ("model", model)]

        def family(name, kind, text):
            lines.extend((f"# HELP {name} {text}", f"# TYPE {name} {kind}"))

        lines = []
        family("twbot_llm_requests_total", "counter", "Finished LLM requests by outcome.")
        for (agent, role, model, outcome), value in sorted(self.requests.items()):
            lines.append(sample("twbot_llm_requests_total", base(agent, role, model) + [("outcome", outcome)], value))
        for metric, name, text in (
                ("duration", "twbot_llm_request_seconds_total", "Wall time agents spent on requests."),
                ("retries", "twbot_llm_retries_total", "Requests that were a second or later attempt."),
                ("prompt_tokens", "twbot_llm_prompt_tokens_total", "Prompt tokens, including cached ones."),
                ("cached_tokens", "twbot_llm_cached_prompt_tokens_total", "Prompt tokens reused from the cache."),
                ("output_tokens", "twbot_llm_output_tokens_total", "Generated tokens."),
                ("phase", "twbot_llm_phase_seconds_total", "Request time by phase, for requests with timings.")):
            family(name, "counter", text)
            for (kind, agent, role, model, extra), value in sorted(self.totals.items(), key=str):
                if kind == metric:
                    labels = base(agent, role, model) + ([("phase", extra)] if extra else [])
                    lines.append(sample(name, labels, value))
        name = "twbot_llm_request_duration_seconds"
        family(name, "histogram", "Wall time per request.")
        for (role, model), counts in sorted(self.buckets.items()):
            labels = [("role", role), ("model", model)]
            for bound, value in zip([*map(str, BUCKETS), "+Inf"], counts):
                lines.append(sample(name + "_bucket", labels + [("le", bound)], value))
            lines.append(sample(name + "_sum", labels, self.sums[role, model]))
            lines.append(sample(name + "_count", labels, counts[-1]))
        family("twbot_llm_requests_in_progress", "gauge", "Requests waiting for a model right now.")
        active = dict.fromkeys(self.known, 0)
        for row in self.pending.values():
            active[row[1], row[2], row[4]] = active.get((row[1], row[2], row[4]), 0) + 1
        for key, value in sorted(active.items()):
            lines.append(sample("twbot_llm_requests_in_progress", base(*key), value))
        return lines


def gpu_lines():
    fields = (("twbot_gpu_utilization_percent", "utilization.gpu", 1),
              ("twbot_gpu_memory_used_bytes", "memory.used", 1 << 20),
              ("twbot_gpu_memory_total_bytes", "memory.total", 1 << 20),
              ("twbot_gpu_temperature_celsius", "temperature.gpu", 1),
              ("twbot_gpu_power_watts", "power.draw", 1))
    output = subprocess.run(
        ["nvidia-smi", "--query-gpu=index," + ",".join(field for _, field, _ in fields),
         "--format=csv,noheader,nounits"],
        capture_output=True, text=True, timeout=5, check=True,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)).stdout
    rows = [[cell.strip() for cell in line.split(",")] for line in output.splitlines() if line.strip()]
    lines = []
    for column, (name, _, scale) in enumerate(fields, 1):
        lines.append(f"# TYPE {name} gauge")
        for row in rows:
            try:
                lines.append(sample(name, [("gpu", row[0])], float(row[column]) * scale))
            except ValueError:  # "[N/A]" on cards without that sensor
                pass
    return lines


def ollama_lines(url):
    with urllib.request.urlopen(url.rstrip("/") + "/api/ps", timeout=3) as reply:
        models = json.load(reply).get("models") or []
    lines = []
    for name, field in (("twbot_ollama_model_vram_bytes", "size_vram"),
                        ("twbot_ollama_model_context_tokens", "context_length")):
        lines.append(f"# TYPE {name} gauge")
        lines += [sample(name, [("model", m["name"])], m.get(field) or 0) for m in models]
    return lines


class Exporter:
    def __init__(self, db, ollama):
        self.requests, self.ollama, self.lock = Requests(db), ollama, threading.Lock()

    def requests_lines(self):
        try:
            self.requests.poll(time.time())
        finally:
            self.lines = self.requests.render()
        return self.lines

    def scrape(self):
        with self.lock:
            lines, health = [], ["# HELP twbot_exporter_source_up Whether each data source could be read.",
                                 "# TYPE twbot_exporter_source_up gauge"]
            for source, read in (("requests", self.requests_lines), ("gpu", gpu_lines),
                                 ("ollama", lambda: ollama_lines(self.ollama))):
                try:
                    lines += read()
                    up = 1
                except Exception as error:  # one broken source must not hide the others
                    print(f"{datetime.now():%H:%M:%S} {source}: {error}", flush=True)
                    up = 0
                    if source == "requests":  # keep counters visible while the database is busy
                        lines += self.lines
                health.append(sample("twbot_exporter_source_up", [("source", source)], up))
            return "\n".join(lines + health) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=9471)
    parser.add_argument("--db", default=DEFAULT_DB)
    parser.add_argument("--ollama", default="http://127.0.0.1:11434")
    options = parser.parse_args()
    exporter = Exporter(options.db, options.ollama)

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            path = self.path.split("?")[0]
            if path not in ("/metrics", "/health"):
                self.send_error(404)
                return
            body = (exporter.scrape() if path == "/metrics" else "ok\n").encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/plain; version=0.0.4; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *_):
            pass

    print(f"Exporting {options.db} on http://{options.host}:{options.port}/metrics", flush=True)
    ThreadingHTTPServer((options.host, options.port), Handler).serve_forever()


if __name__ == "__main__":
    main()
