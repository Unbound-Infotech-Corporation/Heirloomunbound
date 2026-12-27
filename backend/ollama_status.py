"""Whether Ollama is actually answering, including on this machine.

The Models Studio test used to look only at the companion PC. A box or
desktop whose own Ollama is serving twin turns then said "Start Ollama".
"""
from __future__ import annotations

import json
import urllib.error
import urllib.request
from typing import Callable, Iterable, Optional, Sequence

# Share Screen / Twin Box local vision tags. Chat models such as qwen2.5:14b
# are not vision models even though some names share a family prefix.
_VISION_PREFIXES = (
    "qwen2.5vl",
    "qwen2.5-vl",
    "qwen3-vl",
    "qwen3vl",
    "llava",
    "bakllava",
    "llama3.2-vision",
    "llama3.2vision",
    "moondream",
    "minicpm-v",
)
_VISION_PREFERENCE = (
    "qwen2.5vl:7b",
    "qwen2.5vl:3b",
    "qwen3-vl:8b",
    "llava",
    "llama3.2-vision",
    "moondream",
)


def _block(source: object) -> dict | None:
    if not isinstance(source, dict):
        return None
    row = source.get("ollama")
    return row if isinstance(row, dict) else None


def describe_ollama(
    probe: Optional[dict],
    companion: Optional[dict],
    *,
    live_ready: Optional[Callable[[], bool]] = None,
    live_url: str = "",
) -> dict:
    """Prefer a ready probe. Otherwise ask the Ollama this process uses."""
    for source in (probe, companion):
        row = _block(source)
        if row and row.get("ready"):
            detail = str(row.get("detail") or "").strip()
            if not detail or "start ollama" in detail.lower():
                detail = "Ollama is answering"
            return {"ready": True, "detail": detail, "url": row.get("url") or live_url}
    if live_ready is not None:
        try:
            answering = bool(live_ready())
        except Exception:  # noqa: BLE001
            answering = False
        if answering:
            where = live_url or "this machine"
            return {
                "ready": True,
                "detail": f"Ollama is answering ({where})",
                "url": live_url,
            }
    return {
        "ready": False,
        "detail": "Start Ollama on the dedicated PC",
        "url": live_url,
    }


def _tag_name(raw: object) -> str:
    if isinstance(raw, dict):
        return str(raw.get("name") or raw.get("model") or "").strip()
    return str(raw or "").strip()


def is_local_vision_model(name: str) -> bool:
    """True for an installed Ollama tag that can describe a screenshot."""
    tag = (name or "").strip().lower()
    if not tag:
        return False
    base = tag.split("/", 1)[-1]
    return any(base.startswith(prefix) for prefix in _VISION_PREFIXES)


def pick_local_vision_model(
    models: Optional[Iterable[object]],
    *,
    preferred: str = "",
) -> str:
    """Choose the Share Screen vision tag when it is installed, else the next best."""
    names = [_tag_name(item) for item in (models or [])]
    vision = [name for name in names if is_local_vision_model(name)]
    if not vision:
        return ""
    want = (preferred or "").strip()
    if want:
        lowered = want.lower()
        for name in vision:
            if name.lower() == lowered or name.lower().startswith(lowered + ":"):
                return name
        for name in vision:
            if name.lower().startswith(lowered):
                return name
    ranked = {item.lower(): index for index, item in enumerate(_VISION_PREFERENCE)}
    vision.sort(key=lambda name: (ranked.get(name.lower(), len(ranked)), name.lower()))
    return vision[0]


def list_ollama_models(base_url: str, timeout: float = 1.5) -> list[str]:
    """Installed tags from ``GET /api/tags``. Empty when Ollama is down."""
    host = (base_url or "").strip().rstrip("/")
    if not host:
        return []
    request = urllib.request.Request(f"{host}/api/tags", method="GET")
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read()
    except (urllib.error.URLError, TimeoutError, OSError, ValueError):
        return []
    try:
        loaded = json.loads(raw.decode("utf-8") or "{}")
    except (UnicodeError, json.JSONDecodeError):
        return []
    rows = loaded.get("models") if isinstance(loaded, dict) else None
    if not isinstance(rows, list):
        return []
    return [name for name in (_tag_name(row) for row in rows) if name]


def local_vision_status(
    models: Optional[Sequence[object]] = None,
    *,
    preferred: str = "",
    ollama_ready: bool = False,
    ollama_detail: str = "",
) -> dict[str, object]:
    """Ready when a local vision tag is installed. Names the actual model."""
    chosen = pick_local_vision_model(models, preferred=preferred)
    if chosen:
        return {
            "ready": True,
            "model": chosen,
            "detail": f"Local Ollama vision ({chosen})",
        }
    if ollama_ready:
        return {
            "ready": False,
            "model": "",
            "detail": "Ollama is answering, but no local vision model is installed",
        }
    return {
        "ready": False,
        "model": "",
        "detail": ollama_detail or "Start Ollama on the dedicated PC",
    }
