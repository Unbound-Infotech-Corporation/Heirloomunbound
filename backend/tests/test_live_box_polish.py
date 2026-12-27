"""Live Twin Box polish: warmup health, local vision, quiet box speech, first turn."""
from __future__ import annotations

import json
import logging
import os
from datetime import datetime, timezone

os.environ.setdefault("MONGO_URL", "mongodb://127.0.0.1:27017")
os.environ.setdefault("DB_NAME", "heirloom")

from box_health import health_payload, overall_status, probe_local_chat  # noqa: E402
from brain_council import WARMING_DETAIL, note_warmup, reset_warmup  # noqa: E402
from ollama_status import (  # noqa: E402
    is_local_vision_model,
    local_vision_status,
    pick_local_vision_model,
)


NOW = datetime.now(timezone.utc)


def _box_env(monkeypatch, tmp_path) -> None:
    monkeypatch.setenv("HEIRLOOM_BOX", "1")
    monkeypatch.setenv("HEIRLOOM_OBSERVER", "0")
    monkeypatch.setenv("HEIRLOOM_OBSERVER_DIR", str(tmp_path))
    monkeypatch.setenv("OLLAMA_TWIN_MODEL", "qwen4:35b-a3b")
    reset_warmup()


def test_health_stays_ok_while_the_local_model_is_warming(tmp_path, monkeypatch):
    _box_env(monkeypatch, tmp_path)
    note_warmup("warming", model="qwen4:35b-a3b", detail=WARMING_DETAIL)
    monkeypatch.setattr("box_health.ollama_is_reachable", lambda *args, **kwargs: True)

    def boom():
        raise AssertionError("warming health must not run the 12s chat probe")

    monkeypatch.setattr("box_health.probe_local_chat", boom)
    payload = health_payload(now=NOW)
    assert payload["status"] == "ok"
    assert payload["warmup"]["state"] == "warming"
    assert payload["model"]["warming"] is True
    assert payload["model"]["ok"] is False
    assert "warming" in str(payload["model"]["error"]).lower() or "warming" in WARMING_DETAIL
    reset_warmup()


def test_health_warming_still_degrades_when_ollama_is_down(tmp_path, monkeypatch):
    _box_env(monkeypatch, tmp_path)
    note_warmup("warming", model="qwen4:35b-a3b", detail=WARMING_DETAIL)
    monkeypatch.setattr("box_health.ollama_is_reachable", lambda *args, **kwargs: False)
    payload = health_payload(now=NOW)
    assert payload["status"] == "degraded"
    assert payload["model"]["ollama_down"] is True
    reset_warmup()


def test_health_warmup_failure_still_reports_a_dead_model(tmp_path, monkeypatch):
    _box_env(monkeypatch, tmp_path)
    note_warmup("failed", model="qwen4:35b-a3b", detail="the local model is still loading")
    payload = health_payload(
        now=NOW,
        model_probe=lambda: {
            "ok": False,
            "model": "qwen4:35b-a3b",
            "reply": "",
            "checked_at": NOW.isoformat(),
            "error": "timed out",
        },
    )
    assert payload["status"] == "degraded"
    reset_warmup()


def test_overall_status_does_not_degrade_a_warming_box():
    status = overall_status(
        observer={"enabled": False, "signal": "off", "fresh": False, "unit": ""},
        model={"ok": False, "warming": True},
        box=True,
        warmup={"state": "warming"},
    )
    assert status == "ok"
    dead = overall_status(
        observer={"enabled": False, "signal": "off", "fresh": False, "unit": ""},
        model={"ok": False},
        box=True,
        warmup={"state": "failed"},
    )
    assert dead == "degraded"


def _probe_body(monkeypatch, *, model="qwen4:35b-a3b"):
    seen = {}

    class FakeResponse:
        def read(self):
            return b'{"message":{"content":"pong"}}'

        def __enter__(self):
            return self

        def __exit__(self, *args):
            return False

    def fake_open(request, timeout=None):
        seen["timeout"] = timeout
        seen["body"] = request.data
        return FakeResponse()

    monkeypatch.setattr("box_health.urllib.request.urlopen", fake_open)
    result = probe_local_chat(base_url="http://127.0.0.1:11434", model=model, now=NOW)
    assert result["ok"] is True
    assert seen["timeout"] == 12
    return json.loads(seen["body"].decode("utf-8"))


def test_health_probe_keeps_the_warm_model_loaded(monkeypatch):
    monkeypatch.delenv("OLLAMA_NUM_CTX", raising=False)
    body = _probe_body(monkeypatch)
    assert body["keep_alive"] == "30m"
    assert body["options"]["num_ctx"] == 8192
    assert body["options"]["num_predict"] == 8


def test_health_probe_honors_ollama_num_ctx_override(monkeypatch):
    monkeypatch.setenv("OLLAMA_NUM_CTX", "4096")
    body = _probe_body(monkeypatch)
    assert body["keep_alive"] == "30m"
    assert body["options"]["num_ctx"] == 4096


def test_local_ollama_vision_models_are_detected():
    installed = ["qwen4:35b-a3b", "qwen2.5vl:7b", "qwen2.5vl:3b", "nomic-embed-text"]
    assert is_local_vision_model("qwen2.5vl:7b") is True
    assert is_local_vision_model("llava:13b") is True
    assert is_local_vision_model("llama3.2-vision:11b") is True
    assert is_local_vision_model("qwen4:35b-a3b") is False
    assert pick_local_vision_model(installed, preferred="qwen2.5vl:7b") == "qwen2.5vl:7b"
    ready = local_vision_status(installed, preferred="qwen2.5vl:7b", ollama_ready=True)
    assert ready["ready"] is True
    assert ready["model"] == "qwen2.5vl:7b"
    assert "qwen2.5vl:7b" in str(ready["detail"])
    assert "llava" not in str(ready["detail"]).lower()
    missing = local_vision_status(["qwen4:35b-a3b"], ollama_ready=True)
    assert missing["ready"] is False
    assert "no local vision model" in str(missing["detail"]).lower()


def test_studio_models_source_reports_local_vision_not_hosted_key():
    from pathlib import Path

    studio = (Path(__file__).resolve().parents[1] / "routers" / "studio.py").read_text(encoding="utf-8")
    defaults = (Path(__file__).resolve().parents[1] / "studio_defaults.py").read_text(encoding="utf-8")
    assert "local_vision_status" in studio
    assert "pick_local_vision_model" in studio or "_local_vision_models" in studio
    assert "_vision_host_url" in studio
    assert "No hosted vision key" not in studio
    assert "Local Ollama vision is the Share Screen path" in studio
    assert "if pick == \"ollama\" or prefer_local():" in studio
    assert '"local_artifact": "llava"' not in defaults
    assert "Ollama vision (llava)" not in defaults


def test_box_speech_refusal_is_not_an_error_log():
    from box_logging import QuietBoxSpeechGuard

    guard = QuietBoxSpeechGuard()
    record = logging.LogRecord(
        name="model_router",
        level=logging.ERROR,
        pathname=__file__,
        lineno=1,
        msg="HEIRLOOM_BOX refused cloud speech provider %s; using a local voice",
        args=("openai_tts",),
        exc_info=None,
    )
    assert guard.filter(record) is True
    assert record.levelno == logging.DEBUG
    other = logging.LogRecord(
        name="model_router",
        level=logging.ERROR,
        pathname=__file__,
        lineno=1,
        msg="disk failed",
        args=(),
        exc_info=None,
    )
    assert guard.filter(other) is True
    assert other.levelno == logging.ERROR


def test_studio_models_resolves_tts_once():
    from pathlib import Path

    studio = (Path(__file__).resolve().parents[1] / "routers" / "studio.py").read_text(encoding="utf-8")
    assert "Resolve once" in studio
    assert 'effective = str(eff.get("tts") or "") or resolve_tts_backend(' in studio
