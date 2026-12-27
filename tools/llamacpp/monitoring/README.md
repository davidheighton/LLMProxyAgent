# LLM request dashboard

Prometheus and Grafana for the agents' LLM requests: latency, where the time goes, tokens per second, prompt-cache
hits, failures, and GPU use, by agent, role and model.

```powershell
.\tools\llamacpp\monitoring\Monitoring.ps1 install   # once: downloads about 600 MB
.\tools\llamacpp\monitoring\Monitoring.ps1 start     # then open http://localhost:3000/d/twbot-llm
.\tools\llamacpp\monitoring\Monitoring.ps1 stop
```

Needs Python 3 on `PATH`. Everything listens on loopback only. Binaries, history (30 days) and logs live in `runtime\`,
which git ignores.

## Where the numbers come from

| Source | Port | What |
| --- | --- | --- |
| `llm_exporter.py` | 9471 | `trajectories.db` (each request with the model server's own timings), Ollama's `/api/ps`, `nvidia-smi` |
| llama.cpp brains | 8081, 8082 | llama-server's own `/metrics`; `start-brains` and the agent host start them with `--metrics` |

The exporter opens the database read-only and never exports prompt or response text. Counters begin at zero when it
starts, so the dashboard has no data from before then.

## Relation to flox/llamacpp-monitoring

This follows [flox/llamacpp-monitoring](https://github.com/flox/llamacpp-monitoring), with two differences:

- Flox does not run on Windows, and that repository's dashboard is in an unpublished package, so its panels are rebuilt
  here from its README. They are the last, collapsed row.
- Its panels read llama-server's `/metrics`. Ollama starts its own llama-server workers without that option, so they
  show nothing while a corp uses Ollama. The other panels work for both.

## Reading it

- **wait** is wall time the server does not account for: queueing for a slot, plus overhead. If it grows, too many
  requests share a model.
- **Model time by role** is the average number of open requests. The tallest role is the one worth making cheaper.
- Requests are sparse, so charts average over 15 minutes. Change that with *Averaged over*.

Tests: `python tools/llamacpp/monitoring/test_llm_exporter.py`
