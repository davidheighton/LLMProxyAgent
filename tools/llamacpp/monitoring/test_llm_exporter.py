"""Run: python tools/llamacpp/monitoring/test_llm_exporter.py"""
import json
import os
import sqlite3
import tempfile
import time
import unittest
from datetime import datetime, timezone

import llm_exporter as exporter

OLLAMA = json.dumps({
    "message": {"content": "{\"a\": 1}"}, "load_duration": 100_000_000, "prompt_eval_count": 1000,
    "prompt_eval_cached_count": 600, "prompt_eval_duration": 400_000_000, "eval_count": 50,
    "eval_duration": 500_000_000})
LLAMA = json.dumps({"choices": [], "timings": {
    "cache_n": 30, "prompt_n": 70, "prompt_ms": 200, "predicted_n": 10, "predicted_ms": 300}})


def stamp(seconds):
    return datetime.fromtimestamp(seconds, timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f") + "0+00:00"


class RequestsTests(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.path = os.path.join(self.folder.name, "t.db")
        self.now = time.time()
        self.db = sqlite3.connect(self.path)
        self.addCleanup(self.db.close)
        self.db.execute(
            "CREATE TABLE llm_interactions (interaction_id TEXT PRIMARY KEY, agent_id, role, provider, model, attempt,"
            " started_at, completed_at, response, succeeded, error, in_progress)")
        self.add("old", response=OLLAMA)
        self.requests = exporter.Requests(self.path)
        self.requests.poll(self.now)

    def add(self, key, age=10.0, duration=2.0, response="", succeeded=1, error=None, in_progress=0, attempt=1,
            agent="a1"):
        self.db.execute(
            "INSERT INTO llm_interactions VALUES (?,?,?,?,?,?,?,?,?,?,?,?) ON CONFLICT(interaction_id) DO UPDATE SET"
            " completed_at=excluded.completed_at, response=excluded.response, succeeded=excluded.succeeded,"
            " error=excluded.error, in_progress=excluded.in_progress",
            (key, agent, "Pilot", "Ollama", "m", attempt, stamp(self.now - age), stamp(self.now - age + duration),
             response, succeeded, error, in_progress))
        self.db.commit()

    def outcome(self, name, agent="a1"):
        return self.requests.requests[agent, "Pilot", "m", name]

    def total(self, name, extra=None):
        return self.requests.totals[name, "a1", "Pilot", "m", extra]

    def test_existing_history_only_creates_zero_series(self):
        self.assertEqual(0, self.outcome("ok"))
        self.assertIn('outcome="ok"} 0', "\n".join(self.requests.render()))

    def test_ollama_request_is_split_into_phases(self):
        self.add("new", response=OLLAMA)
        self.requests.poll(self.now)
        self.requests.poll(self.now)
        self.assertEqual(1, self.outcome("ok"))
        self.assertEqual((1000, 600, 50), tuple(map(self.total, ("prompt_tokens", "cached_tokens", "output_tokens"))))
        self.assertAlmostEqual(1.0, self.total("phase", "wait"), places=4)
        self.assertAlmostEqual(0.5, self.total("phase", "generate"), places=4)
        text = "\n".join(self.requests.render())
        self.assertIn('_bucket{role="Pilot",model="m",le="1.5"} 0', text)
        self.assertIn('_bucket{role="Pilot",model="m",le="+Inf"} 1', text)

    def test_in_progress_request_is_counted_once_when_it_completes(self):
        self.add("slow", in_progress=1, succeeded=0)
        self.requests.poll(self.now)
        self.assertIn('requests_in_progress{agent="a1",role="Pilot",model="m"} 1', "\n".join(self.requests.render()))
        self.add("later", response=OLLAMA)
        self.requests.poll(self.now)
        self.add("slow", response=OLLAMA)
        self.requests.poll(self.now)
        self.requests.poll(self.now)
        self.assertEqual(2, self.outcome("ok"))
        self.assertFalse(self.requests.pending)

    def test_dead_process_leaves_an_abandoned_request(self):
        self.add("dead", in_progress=1, succeeded=0)
        self.requests.poll(self.now)
        self.requests.poll(self.now + 1000)
        self.assertEqual(1, self.outcome("abandoned"))

    def test_new_agent_is_shown_at_zero_before_its_first_request_counts(self):
        self.add("first", agent="a2", response=OLLAMA)
        self.requests.poll(self.now)
        self.assertEqual(0, self.outcome("ok", "a2"))
        self.requests.poll(self.now)
        self.assertEqual(1, self.outcome("ok", "a2"))

    def test_failures_are_classified(self):
        self.assertEqual("timeout", exporter.classify(0, "canceled due to the configured HttpClient.Timeout of 180"))
        self.assertEqual("server_error", exporter.classify(0, "Ollama returned HTTP 500 for Fed comm banter"))
        self.assertEqual("rejected", exporter.classify(0, "non-movement action specified a target sector"))
        self.assertEqual("other", exporter.classify(0, None))

    def test_two_pass_llama_cpp_response_is_summed(self):
        usage = exporter.parse_usage(LLAMA + "\r\n" + LLAMA)
        self.assertEqual((200, 60, 20), (usage["prompt_tokens"], usage["cached_tokens"], usage["output_tokens"]))
        self.assertAlmostEqual(0.6, usage["generate"])
        self.assertIsNone(exporter.parse_usage("not json"))


if __name__ == "__main__":
    unittest.main()
