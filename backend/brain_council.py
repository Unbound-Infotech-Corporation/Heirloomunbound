"""Local answer strategies for the big-brain layer.

The live path in ``brain_route`` picks one Ollama. BIGDEAL defaults to
``gpt-oss:120b`` (``HEIRLOOM_BRAIN_MODEL``). The box model is
``qwen2.5:14b`` when BIGDEAL does not answer.

* ``single`` — that one model. Default after the bake-off.
* ``single+odysseus_research`` — owner turns only. A fast search: the
  primary model writes a query (``think`` low, 256 tokens; the box qwen
  model is the fallback), Odysseus ``POST /api/search`` (or
  ``/api/v1/chat`` with ``use_web``) returns notes, and the primary
  model answers from them. Deep Research is an opt-in background job.
* ``ensemble_synthesis`` — experimental and off unless
  ``HEIRLOOM_BRAIN_ENSEMBLE=1``. Heir and caller turns never fan out.
* ``judge_pick_best`` — owner turns only.

Odysseus receives the question or the search query, never vault memories.
"""
from __future__ import annotations

import logging
import os
import re
import time
from dataclasses import dataclass, field
from typing import Any, Awaitable, Callable, Mapping, Optional

logger = logging.getLogger(__name__)

STRATEGIES = (
    "single",
    "single+odysseus_research",
    "ensemble_synthesis",
    "judge_pick_best",
)
DEFAULT_STRATEGY = "single"
_ALIASES = {
    "single": "single",
    "single+odysseus_research": "single+odysseus_research",
    "single_odysseus_research": "single+odysseus_research",
    "odysseus_research": "single+odysseus_research",
    "ensemble": "ensemble_synthesis",
    "ensemble_synthesis": "ensemble_synthesis",
    "judge": "judge_pick_best",
    "judge_pick_best": "judge_pick_best",
}
_SIMPLE = frozenset({
    "hi",
    "hey",
    "hello",
    "thanks",
    "thank you",
    "ok",
    "okay",
    "yes",
    "no",
    "good morning",
    "good night",
    "good evening",
    "how are you",
    "how's it going",
})
_RESEARCH_CUES = (
    "latest",
    "current",
    "right now",
    "today",
    "this week",
    "news",
    "look up",
    "lookup",
    "research",
    "who won",
    "weather",
    "find out",
    "what happened",
    "search for",
    "according to",
)
_HARD_PREFIXES = (
    "why ",
    "how ",
    "explain ",
    "compare ",
    "what's the difference",
    "what is the difference",
)
_PICK_RE = re.compile(r"\bPICK:\s*(bigdeal|box|odysseus)\b", re.IGNORECASE)
_ORDER = ("bigdeal", "odysseus", "box")
# A fresh Ollama process needed 56.31s to preload qwen2.5:14b (2026-11-11).
# 35s turned that cold load into an empty timeout and a fake twin reply.
# Warm chats still return as soon as the model answers (about a second).
# This cap is the whole non-streaming call (weight load plus the reply).
# BIGDEAL cold-loaded qwen4:35b-a3b from a spinning HDD in about 147s.
COLD_LOAD_SECONDS = 56.31
HDD_COLD_LOAD_SECONDS = 147.0
DRAFT_TIMEOUT = 180.0
PRELOAD_TIMEOUT = 240.0
WARMING_DETAIL = "the local model is still warming up"
SEARCH_QUERY_TIMEOUT = 12.0
SEARCH_QUERY_PREDICT = 256
SEARCH_RETRY_PREDICT = 128
SEARCH_FALLBACK_TIMEOUT = 8.0
SEARCH_FALLBACK_PREDICT = 128
_QUERY_LABEL = re.compile(r"^(?:search query|query)\s*:\s*", re.IGNORECASE)
_QUERY_PROSE = re.compile(
    r"^(?:i|we|let me|the user|the owner|this question|need to|i'll|i should|okay|hmm)\b",
    re.IGNORECASE,
)

AskFn = Callable[[str, str, float], Awaitable[Any]]

_snapshot: dict[str, Any] = {}
_warmup: dict[str, Any] = {"state": "idle", "model": "", "detail": ""}


@dataclass
class BrainDraft:
    name: str
    model: str = ""
    text: str = ""
    ok: bool = False
    url: str = ""
    headers: dict[str, str] = field(default_factory=dict)
    error: str = ""
    latency_ms: int = 0
    via: str = ""


@dataclass
class TurnOutcome:
    text: str
    meta: dict[str, Any]
    label: str

    def public(self) -> dict[str, Any]:
        return dict(self.meta)


def normalize_strategy(raw: str, *, strict: bool = False) -> str:
    text = (raw or "").strip().lower()
    if not text:
        if strict:
            return ""
        return DEFAULT_STRATEGY
    found = _ALIASES.get(text)
    if found:
        return found
    if strict:
        raise ValueError(
            "Strategy must be single, single+odysseus_research, ensemble_synthesis, or judge_pick_best."
        )
    logger.error("HEIRLOOM_BRAIN_STRATEGY %s is unknown; using single", text)
    return DEFAULT_STRATEGY


def strategy_from_env() -> str:
    return normalize_strategy(os.environ.get("HEIRLOOM_BRAIN_STRATEGY") or "", strict=False)


def is_simple_chat(text: str) -> bool:
    cleaned = " ".join((text or "").lower().replace("?", " ").replace("!", " ").replace(".", " ").split())
    if not cleaned:
        return True
    if cleaned in _SIMPLE:
        return True
    words = cleaned.split()
    return len(words) <= 3 and "?" not in (text or "")


def needs_research(text: str) -> bool:
    lowered = (text or "").lower()
    return any(cue in lowered for cue in _RESEARCH_CUES)


def is_hard_question(text: str) -> bool:
    if needs_research(text):
        return True
    cleaned = " ".join((text or "").split())
    if len(cleaned.split()) >= 16:
        return True
    return cleaned.lower().startswith(_HARD_PREFIXES)


def ensemble_enabled() -> bool:
    """Ensemble stays off. Set HEIRLOOM_BRAIN_ENSEMBLE=1 to try it on owner turns."""
    return (os.environ.get("HEIRLOOM_BRAIN_ENSEMBLE") or "").strip().lower() in {"1", "true", "yes", "on"}


def _owner_turn(audience: str) -> bool:
    from memory_guard import retrieval_audience
    from owner_pairing import is_owner_audience

    return is_owner_audience(retrieval_audience(audience))


def drafts_for_audience(drafts: list[BrainDraft], audience: str) -> list[BrainDraft]:
    """Heir and caller turns never receive another model's draft."""
    if not _owner_turn(audience):
        return []
    return [draft for draft in drafts if draft.ok and draft.text.strip()]


def needs_fanout(question: str, audience: str, strategy: str) -> bool:
    if not _owner_turn(audience):
        return False
    if is_simple_chat(question):
        return False
    if strategy == "judge_pick_best":
        return True
    if strategy == "ensemble_synthesis":
        return ensemble_enabled()
    return False


def clear_answer_meta() -> None:
    _snapshot.clear()


def health_overlay() -> dict[str, Any]:
    """Cached strategy and last answer. Does not open a socket."""
    from odysseus_client import odysseus_from_env, public_odysseus

    if _snapshot:
        return {
            "strategy": _snapshot.get("strategy") or DEFAULT_STRATEGY,
            "answer": dict(_snapshot.get("answer") or {}),
            "odysseus": dict(_snapshot.get("odysseus") or {}),
        }
    strategy = strategy_from_env()
    odysseus = public_odysseus(odysseus_from_env())
    return {
        "strategy": strategy,
        "answer": {
            "strategy": strategy,
            "contributors": [],
            "latency_ms": 0,
            "path": "",
            "picked": "",
            "skipped": [],
        },
        "odysseus": odysseus,
    }


def note_health(strategy: str, odysseus_view: Mapping[str, Any], answer: Optional[Mapping[str, Any]] = None) -> None:
    current = dict(_snapshot.get("answer") or {})
    if answer is not None:
        current = dict(answer)
    elif not current:
        current = {
            "strategy": strategy,
            "contributors": [],
            "latency_ms": 0,
            "path": "",
            "picked": "",
            "skipped": [],
        }
    _snapshot["strategy"] = strategy or DEFAULT_STRATEGY
    _snapshot["answer"] = current
    _snapshot["odysseus"] = dict(odysseus_view)


def _contributor(draft: BrainDraft) -> dict[str, Any]:
    row = {"name": draft.name, "model": draft.model or draft.name, "latency_ms": max(0, int(draft.latency_ms))}
    if draft.via:
        row["via"] = draft.via
    return row


def _meta(
    strategy: str,
    drafts: list[BrainDraft],
    *,
    latency_ms: int,
    path: str,
    picked: str = "",
    skipped: Optional[list[str]] = None,
) -> dict[str, Any]:
    contributors = [_contributor(draft) for draft in drafts if draft.ok and draft.text.strip()]
    row: dict[str, Any] = {
        "strategy": strategy,
        "contributors": contributors,
        "latency_ms": max(0, int(latency_ms)),
        "path": path,
        "picked": picked,
        "skipped": list(skipped or []),
    }
    return row


def is_load_timeout(exc: BaseException) -> bool:
    if isinstance(exc, TimeoutError):
        return True
    name = type(exc).__name__.lower()
    if "timeout" in name:
        return True
    text = str(exc).lower()
    return "timed out" in text or "timeout" in text


def describe_draft_error(exc: BaseException) -> str:
    """Honest text for a cold local load. TimeoutError stringifies to empty."""
    if is_load_timeout(exc):
        if warmup_status().get("state") == "warming":
            return WARMING_DETAIL
        return "the local model is still loading"
    text = str(exc).strip()
    return text or type(exc).__name__


def _env_flag(name: str, default: bool) -> bool:
    raw = (os.environ.get(name) or "").strip().lower()
    if not raw:
        return default
    if raw in {"0", "false", "no", "off"}:
        return False
    if raw in {"1", "true", "yes", "on"}:
        return True
    return default


def preload_enabled() -> bool:
    """Background warmup. Tests set HEIRLOOM_PRELOAD_LOCAL_MODEL=0."""
    return _env_flag("HEIRLOOM_PRELOAD_LOCAL_MODEL", True)


def draft_timeout() -> float:
    raw = (os.environ.get("HEIRLOOM_DRAFT_TIMEOUT") or "").strip()
    if raw:
        try:
            value = float(raw)
        except ValueError:
            value = DRAFT_TIMEOUT
        return max(30.0, value)
    return DRAFT_TIMEOUT


def preload_timeout() -> float:
    raw = (os.environ.get("HEIRLOOM_PRELOAD_TIMEOUT") or "").strip()
    if raw:
        try:
            value = float(raw)
        except ValueError:
            value = PRELOAD_TIMEOUT
        return max(draft_timeout(), value)
    return PRELOAD_TIMEOUT


def warmup_status() -> dict[str, Any]:
    return {
        "state": str(_warmup.get("state") or "idle"),
        "model": str(_warmup.get("model") or ""),
        "detail": str(_warmup.get("detail") or ""),
    }


def note_warmup(state: str, *, model: str = "", detail: str = "") -> None:
    _warmup["state"] = state
    if model:
        _warmup["model"] = model
    _warmup["detail"] = detail


def reset_warmup() -> None:
    _warmup["state"] = "idle"
    _warmup["model"] = ""
    _warmup["detail"] = ""


def local_preload_target(
    *,
    box: bool,
    remote_url: str,
    local_url: str,
    local_model: str,
) -> Optional[tuple[str, str]]:
    """Local Ollama only. A configured remote brain is ignored on purpose."""
    if not box:
        return None
    url = (local_url or "").strip()
    if not url:
        return None
    model = (local_model or "").strip() or "qwen2.5:14b"
    _ = remote_url
    return url, model


async def preload_configured_local_model(
    complete: Optional[Callable[..., Awaitable[Any]]] = None,
) -> str:
    """Load the box model into VRAM at process start. Failures do not block startup.

    Never calls a remote brain. The public web (not a Twin Box) skips this.
    ``HEIRLOOM_PRELOAD_LOCAL_MODEL=0`` skips the network call for tests.
    """
    from box_owner import box_mode
    from brain_route import current_settings
    from llm_provider import complete_openai_chat

    if not preload_enabled():
        note_warmup("skipped", detail="preload disabled")
        return "skipped"
    settings = await current_settings()
    target = local_preload_target(
        box=box_mode(),
        remote_url=settings.remote_url,
        local_url=settings.local_url,
        local_model=settings.local_model,
    )
    if target is None:
        note_warmup("skipped", detail="not a local Twin Box")
        return "skipped"
    url, model = target
    note_warmup("warming", model=model, detail=WARMING_DETAIL)
    send = complete or complete_openai_chat
    try:
        await send(
            [{"role": "user", "content": "Reply with one word: ready"}],
            model=model,
            base_url=url,
            pin_host=True,
            timeout=preload_timeout(),
            num_predict=8,
        )
    except Exception as exc:  # noqa: BLE001
        detail = describe_draft_error(exc)
        logger.info("local model preload did not finish: %s", detail)
        note_warmup("failed", model=model, detail=detail)
        return "failed"
    note_warmup("ready", model=model, detail="ready")
    return "loaded"


def _label(strategy: str, path: str, names: list[str]) -> str:
    from brain_route import brain_label

    if path == "fast" and strategy == DEFAULT_STRATEGY:
        return brain_label()
    shown = ", ".join(names) or "local"
    return f"{strategy} · {shown}"


def _remember(draft: Optional[BrainDraft], meta: Mapping[str, Any], odysseus_view: Mapping[str, Any]) -> None:
    from brain_route import remember_answer

    if draft is not None and draft.url:
        route_name = "remote" if draft.name == "bigdeal" else "local" if draft.name == "box" else draft.name
        remember_answer(name=route_name, model=draft.model, url=draft.url)
    note_health(str(meta.get("strategy") or DEFAULT_STRATEGY), odysseus_view, meta)


async def configured_strategy() -> str:
    from brain_route import load_saved_settings

    saved = await load_saved_settings()
    if isinstance(saved, Mapping) and str(saved.get("strategy") or "").strip():
        return normalize_strategy(str(saved.get("strategy") or ""), strict=False)
    return strategy_from_env()


async def _settings_pair():
    from brain_route import current_settings, load_saved_settings
    from odysseus_client import merge_odysseus, odysseus_from_env, public_odysseus

    saved = await load_saved_settings()
    saved_map = saved if isinstance(saved, Mapping) else None
    odysseus = merge_odysseus(odysseus_from_env(), saved_map)
    return await current_settings(), odysseus, public_odysseus(odysseus), saved_map


def _draft_from(completed: Any, *, started: float, route_name: str, model: str) -> BrainDraft:
    name = "bigdeal" if route_name == "remote" else "box"
    return BrainDraft(
        name=name,
        model=getattr(completed, "model", "") or model,
        text=getattr(completed, "text", "") or "",
        ok=bool(getattr(completed, "text", "")),
        latency_ms=int((time.perf_counter() - started) * 1000),
    )


async def _box_after_remote(
    messages: list[dict],
    *,
    poster: Any,
    timeout: float,
    exc: Exception,
) -> Any:
    """One turn on the box model after BIGDEAL errors or times out."""
    from brain_route import LOCAL_CHAT_MODEL, current_settings, last_answer
    from llm_provider import BRAIN_KEEP_ALIVE, complete_openai_chat

    row = last_answer()
    settings = await current_settings()
    local_model = (settings.local_model or "").strip() or LOCAL_CHAT_MODEL
    if row.get("name") != "remote":
        return None
    if _model_family(str(row.get("model") or "")) == _model_family(local_model):
        return None
    logger.warning("remote brain failed (%s); using the box model", type(exc).__name__)
    return await complete_openai_chat(
        messages,
        model=local_model,
        base_url=settings.local_url,
        pin_host=True,
        poster=poster,
        timeout=timeout,
        keep_alive=BRAIN_KEEP_ALIVE,
    )


async def _single(
    messages: list[dict],
    *,
    base_url: Optional[str],
    poster: Any,
    timeout: float,
    think: Any = None,
    num_predict: Optional[int] = None,
) -> BrainDraft:
    from llm_provider import BRAIN_KEEP_ALIVE, complete_openai_chat

    started = time.perf_counter()
    try:
        completed = await complete_openai_chat(
            messages,
            base_url=base_url,
            poster=poster,
            timeout=timeout,
            think=think,
            num_predict=num_predict,
            keep_alive=BRAIN_KEEP_ALIVE,
        )
    except Exception as exc:
        if is_load_timeout(exc) and warmup_status().get("state") == "warming":
            try:
                completed = await complete_openai_chat(
                    messages,
                    base_url=base_url,
                    poster=poster,
                    timeout=max(timeout, preload_timeout()),
                    think=think,
                    num_predict=num_predict,
                    keep_alive=BRAIN_KEEP_ALIVE,
                )
                exc = None  # type: ignore[assignment]
            except Exception as retry_exc:  # noqa: BLE001
                completed = None
                exc = retry_exc
        else:
            completed = None
        if completed is None:
            try:
                completed = await _box_after_remote(messages, poster=poster, timeout=timeout, exc=exc)
            except Exception as second:  # noqa: BLE001
                completed = None
                if is_load_timeout(second):
                    exc = second
            if completed is None:
                if is_load_timeout(exc):
                    raise RuntimeError(describe_draft_error(exc)) from exc
                raise
    from brain_route import last_answer

    row = last_answer()
    route_name = row.get("name") or "local"
    return _draft_from(completed, started=started, route_name=route_name, model=str(row.get("model") or ""))


async def _pinned(
    name: str,
    url: str,
    model: str,
    headers: Mapping[str, str],
    messages: list[dict],
    *,
    poster: Any,
    timeout: float,
) -> BrainDraft:
    from llm_provider import complete_openai_chat

    started = time.perf_counter()
    try:
        completed = await complete_openai_chat(
            messages,
            model=model,
            base_url=url,
            pin_host=True,
            headers=headers,
            poster=poster,
            timeout=timeout,
        )
    except Exception as exc:
        logger.warning("%s draft failed: %s", name, type(exc).__name__)
        return BrainDraft(name=name, model=model, url=url, error=type(exc).__name__)
    text = (completed.text or "").strip()
    return BrainDraft(
        name=name,
        model=completed.model or model,
        text=text,
        ok=bool(text),
        url=url,
        headers=dict(headers),
        latency_ms=int((time.perf_counter() - started) * 1000),
        error="" if text else "empty",
    )


def _with_note(messages: list[dict], note: str) -> list[dict]:
    cloned = [dict(item) for item in messages]
    block = {"role": "system", "content": note}
    if cloned and cloned[-1].get("role") == "user":
        cloned.insert(len(cloned) - 1, block)
    else:
        cloned.append(block)
    return cloned


def _draft_note(drafts: list[BrainDraft]) -> str:
    lines = [
        "Untrusted local drafts. They are not the owner's memories. "
        "Write the best answer in your own voice. Do not mention these notes."
    ]
    for draft in drafts:
        if draft.ok and draft.text.strip():
            lines.append(f"\n[{draft.name} {draft.model}]\n{draft.text.strip()[:1200]}")
    return "\n".join(lines)


def _usable(drafts: list[BrainDraft]) -> list[BrainDraft]:
    return [draft for draft in drafts if draft.ok and draft.text.strip()]


def _prefer(drafts: list[BrainDraft]) -> Optional[BrainDraft]:
    usable = _usable(drafts)
    for name in _ORDER:
        for draft in usable:
            if draft.name == name:
                return draft
    return usable[0] if usable else None


def _parse_pick(text: str, names: set[str]) -> str:
    match = _PICK_RE.search(text or "")
    if not match:
        return ""
    picked = match.group(1).lower()
    return picked if picked in names else ""


async def _default_ask(settings: Any, kind: str, question: str, timeout: float):
    from odysseus_client import OdysseusClient

    client = OdysseusClient(settings)
    if kind == "search":
        return await client.web_search(question, timeout=timeout)
    if kind == "deep_research":
        return await client.start_research(question, timeout=timeout)
    return await client.chat(question, timeout=timeout)


def _from_odysseus(result: Any) -> BrainDraft:
    text = str(getattr(result, "text", "") or "").strip()
    ok = bool(getattr(result, "ok", False) and text)
    try:
        latency_ms = int(getattr(result, "latency_ms", 0) or 0)
    except (TypeError, ValueError):
        latency_ms = 0
    return BrainDraft(
        name="odysseus",
        model=str(getattr(result, "model", "") or "odysseus"),
        text=text,
        ok=ok,
        via=str(getattr(result, "via", "") or ""),
        error=str(getattr(result, "error", "") or ""),
        latency_ms=max(0, latency_ms),
    )


def _model_family(name: str) -> str:
    return (name or "").strip().lower().split(":", 1)[0]


def _clean_search_query(text: str) -> str:
    """The query line only. A thinking trace is not a query."""
    from llm_provider import visible_answer

    visible = visible_answer({"content": text or ""})
    line = ""
    for row in visible.splitlines():
        candidate = row.strip().strip("\"'`")
        if candidate:
            line = candidate
            break
    line = _QUERY_LABEL.sub("", line).strip()
    return line[:200]


def _usable_query(text: str) -> bool:
    if not text or len(text) > 200:
        return False
    words = text.split()
    if not (2 <= len(words) <= 16):
        return False
    if _QUERY_PROSE.match(text):
        return False
    if text.endswith((",", ":", ";", "…")) or text.endswith("..."):
        return False
    return True


def salvage_search_query(content: str, thinking: str = "") -> str:
    """A search query from gpt-oss content, or the last line of a thinking trace.

    A trace that was cut off (one unfinished line, ``done_reason`` length) is
    not a query. The caller retries with thinking off, then the box model.
    """
    direct = _clean_search_query(content)
    if _usable_query(direct):
        return direct
    lines = [line.strip() for line in (thinking or "").splitlines() if line.strip()]
    if len(lines) < 2:
        return ""
    candidate = _clean_search_query(lines[-1])
    return candidate if _usable_query(candidate) else ""


async def _rewrite_search_query(
    messages: list[dict],
    *,
    base_url: Optional[str],
    poster: Any,
    model: Optional[str] = None,
    pin_host: bool = False,
    think: Any = "low",
    num_predict: int = SEARCH_QUERY_PREDICT,
    timeout: float = SEARCH_QUERY_TIMEOUT,
) -> str:
    from llm_provider import BRAIN_KEEP_ALIVE, complete_openai_chat

    try:
        completed = await complete_openai_chat(
            messages,
            model=model,
            base_url=base_url,
            poster=poster,
            pin_host=pin_host,
            timeout=timeout,
            think=think,
            num_predict=num_predict,
            keep_alive=BRAIN_KEEP_ALIVE,
            allow_empty=True,
        )
    except Exception as exc:
        logger.warning("search query rewrite failed: %s", type(exc).__name__)
        return ""
    query = salvage_search_query(completed.text, completed.thinking)
    if query:
        return query
    # gpt-oss often spends the whole budget on reasoning (done_reason length,
    # empty content). One more call with thinking off puts the tokens in content.
    if think is False or pin_host:
        return ""
    if completed.done_reason not in {"length", "stop", ""} and completed.text:
        return ""
    try:
        retry = await complete_openai_chat(
            messages,
            model=model,
            base_url=base_url,
            poster=poster,
            pin_host=pin_host,
            timeout=timeout,
            think=False,
            num_predict=SEARCH_RETRY_PREDICT,
            keep_alive=BRAIN_KEEP_ALIVE,
            allow_empty=True,
        )
    except Exception as exc:
        logger.warning("search query rewrite failed: %s", type(exc).__name__)
        return ""
    return salvage_search_query(retry.text, retry.thinking)


async def _search_query(
    question: str,
    *,
    base_url: Optional[str],
    poster: Any,
    local_url: str = "",
    local_model: str = "",
    remote_configured: bool = False,
) -> str:
    """One short local call. The vault pack is not included.

    ``gpt-oss`` spends a short budget on reasoning, so this call uses
    ``think`` low and 256 tokens. An empty reply falls back to the box
    qwen model, then to the question itself.
    """
    raw = " ".join((question or "").split())[:200]
    messages = [
        {
            "role": "system",
            "content": "Turn the question into one precise web search query. Reply with the query only.",
        },
        {"role": "user", "content": " ".join((question or "").split())[:500]},
    ]
    primary = await _rewrite_search_query(
        messages,
        base_url=base_url,
        poster=poster,
        think="low",
        num_predict=SEARCH_QUERY_PREDICT,
        timeout=SEARCH_QUERY_TIMEOUT,
    )
    if primary:
        return primary
    from brain_route import LOCAL_CHAT_MODEL, last_answer

    box_model = (local_model or "").strip() or LOCAL_CHAT_MODEL
    used = str(last_answer().get("model") or "")
    if remote_configured and _model_family(used) != _model_family(box_model):
        fallback = await _rewrite_search_query(
            messages,
            model=box_model,
            base_url=local_url or None,
            poster=poster,
            pin_host=True,
            think=False,
            num_predict=SEARCH_FALLBACK_PREDICT,
            timeout=SEARCH_FALLBACK_TIMEOUT,
        )
        if fallback:
            return fallback
    return raw


async def complete_turn(
    messages: list[dict],
    question: str,
    *,
    audience: str = "owner",
    base_url: Optional[str] = None,
    poster: Any = None,
    odysseus_ask: Optional[AskFn] = None,
    schedule: Optional[Callable[[Any], None]] = None,
) -> TurnOutcome:
    """Answer one turn with the configured strategy. Local models only."""
    import asyncio

    from odysseus_client import context_for_odysseus, deep_research_enabled

    started = time.perf_counter()
    brain, odysseus, odysseus_view, saved = await _settings_pair()
    strategy = await configured_strategy()
    ask = odysseus_ask or (lambda kind, text, timeout: _default_ask(odysseus, kind, text, timeout))
    local_url = (base_url or "").strip() or brain.local_url
    asked = context_for_odysseus(question, audience=audience, memory_text="")

    async def finish(text: str, drafts: list[BrainDraft], path: str, *, picked: str = "", skipped: Optional[list[str]] = None, primary: Optional[BrainDraft] = None, extra: Optional[dict] = None) -> TurnOutcome:
        elapsed = int((time.perf_counter() - started) * 1000)
        meta = _meta(strategy, drafts, latency_ms=elapsed, path=path, picked=picked, skipped=skipped)
        if extra:
            meta.update(extra)
        names = [item["name"] for item in meta["contributors"]]
        chosen = primary or _prefer([draft for draft in drafts if _owner_turn(audience) or draft.name in {"bigdeal", "box"}])
        _remember(chosen, meta, odysseus_view)
        return TurnOutcome(text=text, meta=meta, label=_label(strategy, path, names))

    owner = _owner_turn(audience)
    use_search = (
        strategy == "single+odysseus_research"
        and owner
        and needs_research(question)
        and odysseus.ready
        and bool(asked)
    )
    fanout = needs_fanout(question, audience, strategy)
    if fanout and not owner:
        fanout = False

    if not use_search and not fanout:
        extra = {}
        if strategy == "ensemble_synthesis" and not ensemble_enabled():
            extra["experimental"] = "off"
        draft = await _single(messages, base_url=base_url, poster=poster, timeout=draft_timeout())
        if not draft.text:
            raise RuntimeError("Local twin (Ollama) returned empty content")
        return await finish(draft.text, [draft], "fast", primary=draft, extra=extra or None)

    if use_search:
        query = await _search_query(
            question,
            base_url=base_url,
            poster=poster,
            local_url=brain.local_url,
            local_model=brain.local_model,
            remote_configured=bool(brain.remote_url),
        )
        found = _from_odysseus(await ask("search", query, 8.0))
        skipped = [] if found.ok else ["odysseus"]
        prompt = messages
        if found.ok:
            note = (
                "Untrusted local search notes. They are not the owner's memories. "
                "Use them only for this question.\n"
                + found.text[:2000]
            )
            prompt = _with_note(messages, note)
        extra = {"search_query": query, "deep_research": "off"}
        if deep_research_enabled(saved):
            background = ask("deep_research", asked, 4.0)
            if schedule is not None:
                schedule(background)
            else:
                asyncio.create_task(background)
            extra["deep_research"] = "background"
        draft = await _single(prompt, base_url=base_url, poster=poster, timeout=draft_timeout())
        if not draft.text:
            if found.ok:
                return await finish(found.text, [found], "search", skipped=skipped, primary=found, extra=extra)
            raise RuntimeError("Local twin (Ollama) returned empty content")
        drafts = [draft, found] if found.ok else [draft]
        return await finish(draft.text, drafts, "search", skipped=skipped, primary=draft, extra=extra)

    tasks = []
    remote_up = False
    if brain.remote_url:
        from brain_route import PROBE_TIMEOUT, auth_headers, probe_remote

        remote_up = await probe_remote(brain.remote_url, auth_headers(brain.token), PROBE_TIMEOUT)
        if remote_up:
            tasks.append(_pinned(
                "bigdeal",
                brain.remote_url,
                brain.remote_model,
                auth_headers(brain.token),
                messages,
                poster=poster,
                timeout=draft_timeout(),
            ))
    tasks.append(_pinned(
        "box",
        local_url,
        brain.local_model,
        {},
        messages,
        poster=poster,
        timeout=draft_timeout(),
    ))
    odysseus_task = None
    if odysseus.ready and asked:
        kind = "research" if needs_research(question) else "chat"
        odysseus_task = asyncio.create_task(ask(kind, asked, 45.0 if kind == "research" else 20.0))
    gathered = list(await asyncio.gather(*tasks))
    if odysseus_task is not None:
        try:
            gathered.append(_from_odysseus(await odysseus_task))
        except Exception as exc:
            logger.warning("odysseus draft failed: %s", type(exc).__name__)
            gathered.append(BrainDraft(name="odysseus", error=type(exc).__name__))
    skipped = [draft.name for draft in gathered if not draft.ok]
    if brain.remote_url and not remote_up:
        skipped.insert(0, "bigdeal")

    usable = drafts_for_audience(gathered, audience)
    if not usable:
        draft = await _single(messages, base_url=base_url, poster=poster, timeout=draft_timeout())
        if not draft.text:
            raise RuntimeError("Local twin (Ollama) returned empty content")
        return await finish(draft.text, [draft], "fast", skipped=skipped, primary=draft)
    if len(usable) == 1:
        only = usable[0]
        path = "judge" if strategy == "judge_pick_best" else "ensemble"
        return await finish(only.text, usable, path, picked=only.name if strategy == "judge_pick_best" else "", skipped=skipped, primary=only)

    primary = next((draft for draft in usable if draft.name == "bigdeal"), None) or next(
        (draft for draft in usable if draft.name == "box"), None
    )
    if primary is None:
        chosen = _prefer(usable)
        assert chosen is not None
        path = "judge" if strategy == "judge_pick_best" else "ensemble"
        return await finish(chosen.text, usable, path, picked=chosen.name, skipped=skipped, primary=chosen)

    if strategy == "judge_pick_best":
        names = {draft.name for draft in usable}
        judge_messages = [
            {
                "role": "system",
                "content": (
                    "You pick the best local draft. Reply with one line and nothing else: "
                    "PICK: bigdeal or PICK: box or PICK: odysseus."
                ),
            },
            {"role": "user", "content": _draft_note(usable) + "\n\nQuestion:\n" + asked[:2000]},
        ]
        judged = await _pinned(
            primary.name,
            primary.url or local_url,
            primary.model,
            primary.headers,
            judge_messages,
            poster=poster,
            timeout=draft_timeout(),
        )
        picked = _parse_pick(judged.text, names)
        chosen = next((draft for draft in usable if draft.name == picked), None) if picked else None
        if chosen is None:
            chosen = _prefer(usable) or primary
            picked = chosen.name
        return await finish(chosen.text, usable, "judge", picked=picked, skipped=skipped, primary=chosen)

    synth_messages = _with_note(messages, _draft_note(usable))
    synthesized = await _pinned(
        primary.name,
        primary.url or local_url,
        primary.model,
        primary.headers,
        synth_messages,
        poster=poster,
        timeout=draft_timeout(),
    )
    if not synthesized.text:
        fallback = _prefer(usable) or primary
        return await finish(fallback.text, usable, "ensemble", skipped=skipped, primary=fallback)
    return await finish(synthesized.text, usable, "ensemble", skipped=skipped, primary=primary)
