"""Public health payload for the Twin Box and ``GET /api/health``.

No secrets. The product version string matches the existing 0.5.1 titlebar.
A Twin Box does not report ok from a stale file, a crash-looping unit, or a
chat model that will not answer.
"""
from __future__ import annotations

import json
import os
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from typing import Any, Callable, Optional

from ai_disclosure import disclosure_enabled
from lab_mode import box_mode_enabled, lab_mode_enabled
from llm_provider import BRAIN_KEEP_ALIVE, ollama_num_ctx, resolve_llm_provider
from product_info import PRODUCT_VERSION
from hardware_detect import detect_hardware
from observer_store import status_public
from presence_store import status_public as presence_status_public

MODEL_FRESH_S = 180
OLLAMA_TAGS_TIMEOUT_S = 2.0
_PROBE_CACHE: dict[str, Any] = {"at": 0.0, "probe": None}


def _compute() -> dict[str, str]:
    """GPU name and twin model when the installer wrote them. Empty when unset."""
    gpu = (os.environ.get("HEIRLOOM_GPU_NAME") or "").strip()
    model = (os.environ.get("OLLAMA_TWIN_MODEL") or "").strip()
    found: dict[str, str] = {}
    if gpu:
        found["gpu"] = gpu
    if model:
        found["model"] = model
    return found


def assess_model_probe(probe: Optional[dict], *, now: Optional[datetime] = None, fresh_s: int = MODEL_FRESH_S) -> dict[str, Any]:
    """A tiny local reply counts only while the check itself is fresh."""
    moment = now or datetime.now(timezone.utc)
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    body = probe if isinstance(probe, dict) else {}
    reply = str(body.get("reply") or "").strip()
    checked = _parse_iso(str(body.get("checked_at") or ""))
    age_s = int((moment - checked).total_seconds()) if checked is not None else None
    age_ok = age_s is not None and age_s <= fresh_s
    ok = bool(body.get("ok")) and bool(reply) and age_ok
    reason = ""
    if not body.get("ok") or not reply:
        reason = str(body.get("error") or "the chat model did not answer")
    elif not age_ok:
        reason = "the model check is stale"
    return {
        "ok": ok,
        "model": str(body.get("model") or ""),
        "reply": reply[:80],
        "checked_at": str(body.get("checked_at") or ""),
        "age_s": age_s,
        "error": "" if ok else reason[:200],
    }


def _warmup_view() -> dict[str, str]:
    try:
        from brain_council import warmup_status

        row = warmup_status()
    except Exception:
        row = {"state": "idle", "model": "", "detail": ""}
    return {
        "state": str(row.get("state") or "idle"),
        "model": str(row.get("model") or ""),
        "detail": str(row.get("detail") or ""),
    }


def ollama_is_reachable(base_url: str, timeout: float = OLLAMA_TAGS_TIMEOUT_S) -> bool:
    """Cheap tags check. Does not load or ping the chat model."""
    host = (base_url or "").strip().rstrip("/")
    if not host:
        return False
    request = urllib.request.Request(f"{host}/api/tags", method="GET")
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            return int(getattr(response, "status", 200) or 200) == 200
    except (urllib.error.URLError, TimeoutError, OSError, ValueError):
        return False


def overall_status(
    *,
    observer: dict,
    model: Optional[dict],
    box: bool,
    warmup: Optional[dict] = None,
) -> str:
    """No false green. Observer off is fine. A stale signal or a dead model is not.

    A Twin Box that is still warming the local model is healthy: the 12s chat
    probe is expected to miss while weights load from disk.
    """
    if observer.get("enabled") and (
        str(observer.get("signal") or "") == "failing" or str(observer.get("unit") or "") == "failing"
    ):
        return "failing"
    if observer.get("enabled") and not observer.get("fresh"):
        return "degraded"
    if box:
        warming = str((warmup or {}).get("state") or "") == "warming" and bool((model or {}).get("warming"))
        if warming:
            if model and model.get("ollama_down"):
                return "degraded"
            return "ok"
        if not model or not model.get("ok"):
            return "degraded"
    return "ok"


def probe_local_chat(
    *,
    base_url: str,
    model: str,
    opener: Optional[Callable[..., Any]] = None,
    now: Optional[datetime] = None,
) -> dict[str, Any]:
    """Ask the configured local model for one word. Empty, error, and cloud hosts are not ok."""
    moment = now or datetime.now(timezone.utc)
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    host = (base_url or "").strip().rstrip("/")
    name = (model or "").strip()
    if not host or not name:
        return {"ok": False, "model": name, "reply": "", "checked_at": moment.isoformat(), "error": "chat model is not configured"}
    lowered = host.lower()
    if any(name in lowered for name in ("openai.com", "anthropic.com", "googleapis.com", "generativelanguage")):
        return {"ok": False, "model": name, "reply": "", "checked_at": moment.isoformat(), "error": "refusing a cloud model host"}
    probe_body: dict[str, Any] = {
        "model": name,
        "messages": [{"role": "user", "content": "Reply with the single word pong."}],
        "stream": False,
        "keep_alive": BRAIN_KEEP_ALIVE,
        "options": {"temperature": 0, "num_predict": 8, "num_ctx": ollama_num_ctx()},
    }
    lowered_model = name.lower()
    if lowered_model.startswith("qwen3") or lowered_model.startswith("qwen4") or lowered_model.startswith("gpt-oss"):
        probe_body["think"] = False
    payload = json.dumps(probe_body).encode("utf-8")
    request = urllib.request.Request(
        f"{host}/api/chat",
        data=payload,
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    send = opener or urllib.request.urlopen
    try:
        with send(request, timeout=12) as response:
            raw = response.read()
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        return {"ok": False, "model": name, "reply": "", "checked_at": moment.isoformat(), "error": str(exc)[:200]}
    try:
        loaded = json.loads(raw.decode("utf-8") or "{}")
    except (UnicodeError, json.JSONDecodeError):
        loaded = {}
    message = loaded.get("message") if isinstance(loaded, dict) else None
    reply = ""
    if isinstance(message, dict):
        reply = str(message.get("content") or "").strip()
    return {
        "ok": bool(reply),
        "model": name,
        "reply": reply[:80],
        "checked_at": moment.isoformat(),
        "error": "" if reply else "the chat model returned nothing",
    }


def _warming_probe(warmup: dict[str, str], *, now: Optional[datetime] = None) -> dict[str, Any]:
    """Health must not wait on a cold chat load. Tags tell us if Ollama is up."""
    from llm_provider import ollama_base_url, ollama_model

    moment = now or datetime.now(timezone.utc)
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    host = ollama_base_url()
    name = (warmup.get("model") or ollama_model() or "").strip()
    reachable = ollama_is_reachable(host)
    detail = warmup.get("detail") or "the local model is still warming up"
    return {
        "ok": False,
        "warming": True,
        "ollama_down": not reachable,
        "model": name,
        "reply": "",
        "checked_at": moment.isoformat(),
        "error": "Ollama is not answering" if not reachable else detail,
    }


def _cached_probe(
    box: bool,
    probe: Optional[Callable[[], dict]],
    *,
    warmup: Optional[dict] = None,
    now: Optional[datetime] = None,
) -> Optional[dict]:
    if probe is not None:
        return probe()
    if not box:
        return None
    warming = warmup if isinstance(warmup, dict) else _warmup_view()
    if str(warming.get("state") or "") == "warming":
        return _warming_probe(warming, now=now)
    now_s = time.monotonic()
    cached = _PROBE_CACHE.get("probe")
    if isinstance(cached, dict) and now_s - float(_PROBE_CACHE.get("at") or 0) < 60:
        if not cached.get("warming"):
            return cached
    from llm_provider import ollama_base_url, ollama_model

    fresh = probe_local_chat(base_url=ollama_base_url(), model=ollama_model())
    _PROBE_CACHE["at"] = now_s
    _PROBE_CACHE["probe"] = fresh
    return fresh


def _parse_iso(value: str) -> Optional[datetime]:
    if not value:
        return None
    try:
        moment = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return None
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    return moment.astimezone(timezone.utc)


def health_payload(
    *,
    now: Optional[datetime] = None,
    model_probe: Optional[Callable[[], dict]] = None,
) -> dict[str, object]:
    box = box_mode_enabled()
    observer = status_public(now=now)
    warmup = _warmup_view()
    raw_probe = _cached_probe(box, model_probe, warmup=warmup, now=now) if box else None
    model = assess_model_probe(raw_probe, now=now) if box else None
    if model is not None and isinstance(raw_probe, dict) and raw_probe.get("warming"):
        model["warming"] = True
        model["ollama_down"] = bool(raw_probe.get("ollama_down"))
        if raw_probe.get("error"):
            model["error"] = str(raw_probe.get("error") or "")[:200]
    payload: dict[str, object] = {
        "status": overall_status(observer=observer, model=model, box=box, warmup=warmup),
        "app": "digital-heirloom",
        "version": PRODUCT_VERSION,
        "llm_provider": resolve_llm_provider(),
        "lab_mode": lab_mode_enabled(),
        "box": box,
        "ai_disclosure": disclosure_enabled(),
        "observer": observer,
        "presence": presence_status_public(),
    }
    if model is not None:
        payload["model"] = model
    compute = _compute()
    try:
        hardware = detect_hardware()
        compute = {
            **compute,
            "ram_gb": str(hardware.get("ram_gb") or 0),
            "vram_gb": str(hardware.get("vram_gb") or 0),
        }
    except Exception:
        pass
    if compute:
        payload["compute"] = compute
    try:
        from brain_route import brain_status

        payload["brain"] = brain_status()
    except Exception:
        payload["brain"] = {"answered": "local", "remote_configured": False}
    payload["warmup"] = warmup
    return payload
