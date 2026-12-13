"""Nightly self-learning for a clone.

Every turn is kept. When a reply is uncertain, ungrounded, or corrected, the
question becomes a knowledge gap. Once a day, at a quiet hour, the box reviews
the day's conversations, files reversible memories, and tries to close open
gaps. Local Ollama, the clone's own notes, and Odysseus run first. Outside
models stay off until the owner enables them. Personal questions and private
memories never leave the box.
"""
from __future__ import annotations

import json
import logging
import math
import os
import re
import uuid
import urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Awaitable, Callable, Optional
from zoneinfo import ZoneInfo

logger = logging.getLogger(__name__)

RETENTIONS = ("forever", "365d", "90d", "30d", "7d")
AUTONOMY = ("ask", "autonomous")
GAP_STATUS = ("open", "researching", "answered", "needs_user")
ANSWER_AT = 0.70
SELF_RATING_AT = 0.45
GROUNDING_AT = 0.35
SIMILAR_AT = 0.45
MAX_GAPS = 20
MAX_EXPORT = 2000

_STOP = frozenset(
    "a an the of to for and or is are was were what when where who why how my our "
    "your their in on at it that this with from about into".split()
)
_UNCERTAIN = re.compile(
    r"\b(?:"
    r"i don'?t know|i do not know|"
    r"i'?m not sure|i am not sure|i'?m unsure|\bnot sure\b|"
    r"i don'?t have (?:it|that|a memory|an answer|enough|anything)|"
    r"i do not have (?:it|that|a memory|an answer|enough|anything)|"
    r"can(?:not|'t) answer|could(?: not|n't) find|"
    r"no idea|unable to answer|"
    r"isn'?t answering|is not answering|"
    r"don'?t have anything to add|nothing to add"
    r")\b",
    re.I,
)
_RATING = re.compile(r"\[confidence:\s*(0(?:\.\d+)?|1(?:\.0+)?)\]", re.I)
_QUESTION = re.compile(
    r"^(who|what|when|where|why|how|which|did|does|is|are|can|could|where)\b",
    re.I,
)
_PERSONAL = re.compile(
    r"\b(?:my|our)\s+(?:mom|mother|dad|father|wife|husband|partner|son|daughter|"
    r"child|children|kids|family|birthday|address|password|heir|will|doctor|"
    r"diagnosis|bank|account)\b"
    r"|\b(?:heirs?|vault|social security|ssn|credit card|date of birth)\b",
    re.I,
)
_EMAIL = re.compile(r"\b[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}\b")
_PHONE = re.compile(r"\b(?:\+?\d{1,2}[\s.-])?(?:\(\d{3}\)|\d{3})[\s.-]\d{3}[\s.-]\d{4}\b")
_SSN = re.compile(r"\b\d{3}-\d{2}-\d{4}\b")
_CARD = re.compile(r"\b(?:\d{4}[ -]){3}\d{4}\b")
_ADDRESS = re.compile(
    r"\b\d{1,5}\s+[A-Z][A-Za-z0-9]+(?:\s+[A-Z][A-Za-z0-9]+){0,3}\s+"
    r"(?:Street|St|Avenue|Ave|Road|Rd|Drive|Dr|Lane|Ln|Boulevard|Blvd)\b\.?",
    re.I,
)
_FACT = re.compile(
    r"\b(?:i prefer|i like|i always|i never|remember that|my favorite|please call me)\b",
    re.I,
)
_STYLE = re.compile(
    r"\b(?:don'?t say|do not say|stop saying|call me|be more|be less|be brief|shorter)\b",
    re.I,
)
_CORRECTION = re.compile(
    r"^(?:no[,!]|no\s+(?:that|it|you)|that(?:'s| is) wrong\b|incorrect\b|actually\b|you(?:'re| are) wrong\b)",
    re.I,
)

SYSTEM_LINE = (
    "Answer in one or two sentences. If you do not know, say you do not know. "
    "Do not invent personal facts."
)


class Provider:
    def __init__(
        self,
        pid: str,
        label: str,
        kind: str,
        *,
        wire: str,
        url: str,
        model: str,
        cents_per_1k: int,
        default_daily: int,
        default_monthly: int,
    ) -> None:
        self.id = pid
        self.label = label
        self.kind = kind
        self.wire = wire
        self.url = url
        self.model = model
        self.cents_per_1k = cents_per_1k
        self.default_daily = default_daily
        self.default_monthly = default_monthly

    @property
    def local(self) -> bool:
        return self.kind == "local"


def _provider(pid, label, kind, wire, url, model, cents) -> Provider:
    daily = 0 if cents == 0 else 50
    monthly = 0 if cents == 0 else 500
    return Provider(
        pid, label, kind, wire=wire, url=url, model=model,
        cents_per_1k=cents, default_daily=daily, default_monthly=monthly,
    )


# Outside providers are present so the owner can opt in. Nothing here turns
# them on. Costs are estimates used for the spend cap, not a bill.
CATALOG: tuple[Provider, ...] = (
    _provider("ollama", "Local Ollama", "local", "ollama", "http://127.0.0.1:11434/api/chat", "llama3.1", 0),
    _provider("openai", "OpenAI", "paid", "openai", "https://api.openai.com/v1/chat/completions", "gpt-4o-mini", 2),
    _provider("anthropic", "Anthropic", "paid", "anthropic", "https://api.anthropic.com/v1/messages", "claude-3-5-haiku-latest", 3),
    _provider("gemini", "Google Gemini", "paid", "gemini", "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.0-flash:generateContent", "gemini-2.0-flash", 1),
    _provider("xai", "xAI Grok", "paid", "openai", "https://api.x.ai/v1/chat/completions", "grok-2-latest", 2),
    _provider("groq", "Groq", "paid", "openai", "https://api.groq.com/openai/v1/chat/completions", "llama-3.3-70b-versatile", 1),
    _provider("openrouter", "OpenRouter", "paid", "openai", "https://openrouter.ai/api/v1/chat/completions", "openai/gpt-4o-mini", 2),
    _provider("mistral", "Mistral", "paid", "openai", "https://api.mistral.ai/v1/chat/completions", "mistral-small-latest", 2),
    _provider("perplexity", "Perplexity", "paid", "openai", "https://api.perplexity.ai/chat/completions", "sonar", 3),
    _provider("openrouter_free", "OpenRouter free models", "free", "openai", "https://openrouter.ai/api/v1/chat/completions", "meta-llama/llama-3.2-3b-instruct:free", 0),
    _provider("groq_free", "Groq free tier", "free", "openai", "https://api.groq.com/openai/v1/chat/completions", "llama-3.1-8b-instant", 0),
)
PROVIDER_BY_ID = {item.id: item for item in CATALOG}


def stamp(clock: Optional[Callable[[], datetime]] = None) -> str:
    moment = clock() if clock else datetime.now(timezone.utc)
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    return moment.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def new_id(prefix: str) -> str:
    return f"{prefix}_{uuid.uuid4().hex[:12]}"


def parse_time(value: Any) -> Optional[datetime]:
    text = str(value or "").strip()
    if not text:
        return None
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    try:
        moment = datetime.fromisoformat(text)
    except ValueError:
        return None
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    return moment.astimezone(timezone.utc)


def as_local(moment: datetime, timezone_name: str) -> datetime:
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    try:
        zone = ZoneInfo((timezone_name or "UTC").strip() or "UTC")
    except Exception:
        zone = ZoneInfo("UTC")
    return moment.astimezone(zone)


def tokens(text: str) -> set[str]:
    return {
        word for word in re.findall(r"[a-z0-9']+", (text or "").lower())
        if word not in _STOP and len(word) > 2
    }


def relevant(question: str, text: str) -> bool:
    wanted = tokens(question)
    if not wanted:
        return False
    overlap = len(wanted & tokens(text))
    need = 1 if len(wanted) == 1 else 2
    return overlap >= need


def is_uncertain(reply: str) -> bool:
    return bool(_UNCERTAIN.search(reply or ""))


def parse_self_rating(reply: str) -> Optional[float]:
    match = _RATING.search(reply or "")
    if not match:
        return None
    try:
        value = float(match.group(1))
    except ValueError:
        return None
    return max(0.0, min(1.0, value))


def looks_like_question(text: str) -> bool:
    body = " ".join((text or "").split())
    if not body:
        return False
    if "?" in body:
        return True
    return bool(_QUESTION.match(body))


def grounding_confidence(question: str, grounding: str) -> float:
    if not looks_like_question(question):
        return 0.8
    wanted = tokens(question)
    found = tokens(grounding)
    if not found or not wanted:
        return 0.15
    overlap = len(wanted & found) / max(1, len(wanted))
    return round(min(0.95, 0.25 + overlap), 2)


def is_personal(question: str) -> bool:
    text = question or ""
    if _PERSONAL.search(text):
        return True
    if _EMAIL.search(text) or _PHONE.search(text) or _SSN.search(text) or _CARD.search(text):
        return True
    return False


def is_correction(text: str) -> bool:
    return bool(_CORRECTION.match(" ".join((text or "").split())))


def detect_gap(
    question: str,
    reply: str,
    *,
    self_rating: Optional[float] = None,
    grounding: Optional[float] = None,
    signal: str = "",
) -> list[str]:
    """Reasons this reply did not settle the question. Empty means no gap."""
    reasons: list[str] = []
    rating = self_rating if self_rating is not None else parse_self_rating(reply)
    if rating is not None and rating < SELF_RATING_AT:
        reasons.append("self_rating")
    if grounding is not None and grounding < GROUNDING_AT and looks_like_question(question):
        reasons.append("low_grounding")
    if is_uncertain(reply) or not (reply or "").strip():
        reasons.append("uncertain_reply")
    kind = (signal or "").strip().lower()
    if kind in {"down", "thumbs_down"}:
        reasons.append("thumbs_down")
    if kind in {"correction"} or is_correction(question):
        reasons.append("correction")
    return reasons


def redact_pii(text: str) -> tuple[str, list[str]]:
    kinds: list[str] = []

    def swap(pattern: re.Pattern[str], label: str, token: str, source: str) -> str:
        if pattern.search(source):
            kinds.append(label)
            return pattern.sub(token, source)
        return source

    out = text or ""
    out = swap(_EMAIL, "email", "[email]", out)
    out = swap(_PHONE, "phone", "[phone]", out)
    out = swap(_SSN, "ssn", "[ssn]", out)
    out = swap(_CARD, "card", "[card]", out)
    out = swap(_ADDRESS, "address", "[address]", out)
    return out, kinds


def _replace_ci(haystack: str, needle: str, token: str) -> str:
    if len(needle) < 8:
        return haystack
    return re.sub(re.escape(needle), token, haystack, flags=re.I)


class Outbound:
    def __init__(self, *, blocked: bool, reason: str, text: str, redactions: list[str]) -> None:
        self.blocked = blocked
        self.reason = reason
        self.text = text
        self.redactions = redactions


def prepare_outbound(question: str, private_texts: list[str], public_notes: Optional[list[str]] = None) -> Outbound:
    """The only payload an outside model or Odysseus may see.

    Personal questions are blocked. Private memories are removed. What remains
    is the redacted question plus notes that were already public.
    """
    secrets = [" ".join(str(item or "").split()) for item in private_texts if str(item or "").strip()]
    secrets = [item for item in secrets if len(item) >= 8]
    if is_personal(question):
        return Outbound(blocked=True, reason="personal", text="", redactions=["personal"])

    redacted, kinds = redact_pii(question)
    for secret in secrets:
        if secret.lower() in redacted.lower():
            redacted = _replace_ci(redacted, secret, "[private]")
            kinds.append("private_memory")
    if "[private]" in redacted and tokens(redacted) == set():
        return Outbound(blocked=True, reason="private_memory", text="", redactions=sorted(set(kinds)))

    notes: list[str] = []
    for note in public_notes or []:
        cleaned, more = redact_pii(str(note or ""))
        kinds.extend(more)
        hidden = False
        for secret in secrets:
            if secret.lower() in cleaned.lower():
                hidden = True
                break
        if hidden or not cleaned.strip():
            continue
        notes.append(cleaned.strip()[:400])

    for secret in secrets:
        if secret.lower() in redacted.lower():
            return Outbound(blocked=True, reason="private_memory", text="", redactions=sorted(set(kinds or ["private_memory"])))

    text = " ".join(redacted.split())
    if notes:
        text = text + "\nPublic context:\n" + "\n".join(notes)
    return Outbound(blocked=False, reason="", text=text[:4000], redactions=sorted(set(kinds)))


def estimate_cents(provider_id: str, text: str) -> int:
    spec = PROVIDER_BY_ID.get(provider_id)
    if spec is None or spec.cents_per_1k <= 0:
        return 0
    count = max(1, (len(text or "") + 3) // 4)
    raw = count / 1000 * spec.cents_per_1k
    return max(1, math.ceil(raw))


def default_settings() -> dict[str, Any]:
    return {
        "retention": "forever",
        "quiet_hour": 3,
        "timezone": "UTC",
        "autonomy": "ask",
        "global_daily_cents": 100,
        "global_monthly_cents": 1000,
        "last_run_at": "",
        "providers": {
            item.id: {
                "enabled": item.local,
                "key": "",
                "daily_cents": item.default_daily,
                "monthly_cents": item.default_monthly,
                "clones": None,
            }
            for item in CATALOG
        },
    }


def merge_settings(stored: Optional[dict]) -> dict[str, Any]:
    base = default_settings()
    if not stored:
        return base
    retention = str(stored.get("retention") or "forever")
    base["retention"] = retention if retention in RETENTIONS else "forever"
    try:
        hour = int(stored.get("quiet_hour") if stored.get("quiet_hour") is not None else 3)
    except (TypeError, ValueError):
        hour = 3
    base["quiet_hour"] = min(23, max(0, hour))
    zone = str(stored.get("timezone") or "UTC").strip()[:64] or "UTC"
    base["timezone"] = zone
    autonomy = str(stored.get("autonomy") or "ask").strip().lower()
    base["autonomy"] = autonomy if autonomy in AUTONOMY else "ask"
    base["global_daily_cents"] = _cents(stored.get("global_daily_cents"), 100)
    base["global_monthly_cents"] = _cents(stored.get("global_monthly_cents"), 1000)
    base["last_run_at"] = str(stored.get("last_run_at") or "")
    incoming = stored.get("providers") if isinstance(stored.get("providers"), dict) else {}
    for item in CATALOG:
        raw = incoming.get(item.id) if isinstance(incoming.get(item.id), dict) else {}
        base["providers"][item.id] = {
            "enabled": True if item.local else bool(raw.get("enabled")),
            "key": str(raw.get("key") or ""),
            "daily_cents": _cents(raw.get("daily_cents"), item.default_daily),
            "monthly_cents": _cents(raw.get("monthly_cents"), item.default_monthly),
            "clones": _clone_list(raw.get("clones")),
        }
    return base


def _cents(value: Any, fallback: int) -> int:
    try:
        number = int(value)
    except (TypeError, ValueError):
        return fallback
    return min(1_000_000, max(0, number))


def _clone_list(value: Any) -> Optional[list[str]]:
    if value is None:
        return None
    if not isinstance(value, list):
        return None
    out: list[str] = []
    for item in value:
        text = str(item or "").strip()
        if text and text not in out:
            out.append(text[:40])
        if len(out) >= 13:
            break
    return out


def provider_allowed(state: dict, clone_id: str) -> bool:
    clones = state.get("clones")
    if clones is None:
        return True
    return clone_id in clones


def public_settings(stored: Optional[dict]) -> dict[str, Any]:
    """Settings for a screen. The sealed key is not included."""
    doc = merge_settings(stored)
    providers = []
    for item in CATALOG:
        state = doc["providers"][item.id]
        sealed = state.get("key") or ""
        preview = ""
        if sealed:
            try:
                from byo_secrets import preview_key

                preview = preview_key(sealed)
            except Exception:
                preview = ""
        providers.append({
            "id": item.id,
            "label": item.label,
            "kind": item.kind,
            "enabled": True if item.local else bool(state.get("enabled")),
            "has_key": bool(sealed),
            "key_preview": preview,
            "daily_cents": state["daily_cents"],
            "monthly_cents": state["monthly_cents"],
            "clones": state.get("clones"),
            "cents_per_1k": item.cents_per_1k,
        })
    return {
        "retention": doc["retention"],
        "quiet_hour": doc["quiet_hour"],
        "timezone": doc["timezone"],
        "autonomy": doc["autonomy"],
        "global_daily_cents": doc["global_daily_cents"],
        "global_monthly_cents": doc["global_monthly_cents"],
        "last_run_at": doc["last_run_at"],
        "providers": providers,
    }


def apply_settings_patch(stored: Optional[dict], patch: dict, sealer: Callable[[str], str]) -> dict[str, Any]:
    """Merge a settings form. `api_key` is write-only and sealed before it is stored."""
    doc = merge_settings(stored)
    if patch.get("retention") is not None:
        retention = str(patch.get("retention") or "")
        if retention not in RETENTIONS:
            raise ValueError("Retention must be forever, 365d, 90d, 30d, or 7d")
        doc["retention"] = retention
    if patch.get("quiet_hour") is not None:
        doc["quiet_hour"] = min(23, max(0, _cents(patch.get("quiet_hour"), 3)))
    if patch.get("timezone") is not None:
        zone = str(patch.get("timezone") or "UTC").strip()[:64] or "UTC"
        try:
            ZoneInfo(zone)
        except Exception as exc:
            raise ValueError("Unknown timezone") from exc
        doc["timezone"] = zone
    if patch.get("autonomy") is not None:
        autonomy = str(patch.get("autonomy") or "").strip().lower()
        if autonomy not in AUTONOMY:
            raise ValueError("Choose ask or autonomous")
        doc["autonomy"] = autonomy
    if patch.get("global_daily_cents") is not None:
        doc["global_daily_cents"] = _cents(patch.get("global_daily_cents"), doc["global_daily_cents"])
    if patch.get("global_monthly_cents") is not None:
        doc["global_monthly_cents"] = _cents(patch.get("global_monthly_cents"), doc["global_monthly_cents"])
    incoming = patch.get("providers")
    if isinstance(incoming, list):
        incoming = {str(row.get("id") or ""): row for row in incoming if isinstance(row, dict)}
    if isinstance(incoming, dict):
        for item in CATALOG:
            raw = incoming.get(item.id)
            if not isinstance(raw, dict):
                continue
            state = doc["providers"][item.id]
            if item.local:
                state["enabled"] = True
            elif "enabled" in raw:
                state["enabled"] = bool(raw.get("enabled"))
            if "daily_cents" in raw:
                state["daily_cents"] = _cents(raw.get("daily_cents"), state["daily_cents"])
            if "monthly_cents" in raw:
                state["monthly_cents"] = _cents(raw.get("monthly_cents"), state["monthly_cents"])
            if "clones" in raw:
                state["clones"] = _clone_list(raw.get("clones"))
            if "api_key" in raw and raw.get("api_key") is not None and not item.local:
                plain = str(raw.get("api_key") or "")
                if not plain.strip():
                    state["key"] = ""
                else:
                    try:
                        state["key"] = sealer(plain.strip())
                    except Exception as exc:
                        raise ValueError("Set HEIRLOOM_BYO_KEY before saving an API key.") from exc
    return doc


def learning_due(last_run: str, quiet_hour: int, now: datetime, timezone_name: str) -> bool:
    local = as_local(now, timezone_name)
    if local.hour < int(quiet_hour):
        return False
    if not last_run:
        return True
    last = parse_time(last_run)
    if last is None:
        return True
    quiet_today = local.replace(hour=int(quiet_hour), minute=0, second=0, microsecond=0)
    return as_local(last, timezone_name) < quiet_today


def retention_days(policy: str) -> Optional[int]:
    return {"7d": 7, "30d": 30, "90d": 90, "365d": 365}.get(policy or "forever")


def is_expired(created_at: Any, policy: str, now: datetime) -> bool:
    days = retention_days(policy)
    if days is None:
        return False
    moment = parse_time(created_at)
    if moment is None:
        return False
    if now.tzinfo is None:
        now = now.replace(tzinfo=timezone.utc)
    return moment < now.astimezone(timezone.utc) - timedelta(days=days)


def spend_used(rows: list[dict], *, provider_id: str = "", day: str = "", month: str = "") -> int:
    total = 0
    for row in rows:
        if provider_id and row.get("provider_id") != provider_id:
            continue
        if day and row.get("day") != day:
            continue
        if month and row.get("month") != month:
            continue
        try:
            total += int(row.get("cents") or 0)
        except (TypeError, ValueError):
            continue
    return total


def budget_block(settings: dict, rows: list[dict], provider_id: str, cents: int, now: datetime) -> str:
    if cents <= 0:
        return ""
    spec = PROVIDER_BY_ID.get(provider_id)
    if spec is None or spec.local:
        return ""
    state = (settings.get("providers") or {}).get(provider_id) or {}
    day = now.astimezone(timezone.utc).strftime("%Y-%m-%d")
    month = now.astimezone(timezone.utc).strftime("%Y-%m")
    if spend_used(rows, provider_id=provider_id, day=day) + cents > int(state.get("daily_cents") or 0):
        return "provider_daily"
    if spend_used(rows, provider_id=provider_id, month=month) + cents > int(state.get("monthly_cents") or 0):
        return "provider_monthly"
    if spend_used(rows, day=day) + cents > int(settings.get("global_daily_cents") or 0):
        return "global_daily"
    if spend_used(rows, month=month) + cents > int(settings.get("global_monthly_cents") or 0):
        return "global_monthly"
    return ""


def similar(left: str, right: str) -> bool:
    a = tokens(left)
    b = tokens(right)
    if not a or not b:
        return False
    if " ".join(sorted(a)) == " ".join(sorted(b)):
        return True
    return len(a & b) / len(a | b) >= SIMILAR_AT


def score_answers(answers: list[dict]) -> dict[str, Any]:
    usable = [row for row in answers if (row.get("text") or "").strip() and not is_uncertain(row.get("text") or "")]
    if not usable:
        return {"text": "", "confidence": 0.0, "citations": [], "sources": [], "cluster": []}
    clusters: list[list[dict]] = []
    for row in usable:
        placed = False
        for cluster in clusters:
            if similar(cluster[0]["text"], row["text"]):
                cluster.append(row)
                placed = True
                break
        if not placed:
            clusters.append([row])
    best = max(clusters, key=len)
    sources = []
    citations = []
    for row in best:
        source = str(row.get("source") or "")
        if source and source not in sources:
            sources.append(source)
        cite = str(row.get("citation") or source)
        if cite and cite not in citations:
            citations.append(cite)
    if len(best) >= 2:
        confidence = min(0.93, 0.62 + 0.12 * len(best))
    elif "vault" in sources:
        confidence = 0.78
    elif sources == ["ollama"]:
        confidence = 0.60
    else:
        confidence = 0.50
    return {
        "text": " ".join(str(best[0].get("text") or "").split())[:800],
        "confidence": round(confidence, 2),
        "citations": citations,
        "sources": sources,
        "cluster": best,
    }


def extract_facts(messages: list[dict], now: datetime) -> list[dict]:
    window = now.astimezone(timezone.utc) - timedelta(hours=24)
    found: list[dict] = []
    seen: set[str] = set()
    for row in messages:
        if row.get("role") != "user":
            continue
        moment = parse_time(row.get("created_at"))
        if moment is not None and moment < window:
            continue
        text = " ".join(str(row.get("text") or "").split())
        if not text or text.endswith("?") or not _FACT.search(text):
            continue
        clipped = text[:240]
        key = clipped.lower()
        if key in seen:
            continue
        seen.add(key)
        found.append({
            "text": clipped,
            "message_id": row.get("message_id") or "",
            "at": row.get("created_at") or "",
        })
    return found


def propose_instruction(current: str, utterance: str) -> str:
    text = " ".join((utterance or "").split())
    if not text or text.endswith("?") or not _STYLE.search(text):
        return ""
    line = f"Owner preference: {text[:240]}"
    if line.lower() in (current or "").lower():
        return ""
    return line


def history_row(doc: dict) -> dict[str, Any]:
    return {
        "message_id": doc.get("message_id") or "",
        "clone_id": doc.get("clone_id") or "",
        "role": doc.get("role") or "",
        "channel": doc.get("channel") or "",
        "text": doc.get("text") or "",
        "tool": doc.get("tool") or "",
        "approval_id": doc.get("approval_id") or "",
        "status": doc.get("status") or "",
        "created_at": doc.get("created_at") or "",
    }


def export_history(rows: list[dict], fmt: str) -> str:
    public = [history_row(row) for row in rows[:MAX_EXPORT]]
    if (fmt or "json").lower() == "text":
        lines = []
        for row in public:
            channel = f" ({row['channel']})" if row["channel"] else ""
            tool = f" {row['tool']}" if row["tool"] else ""
            lines.append(f"[{row['created_at']}] {row['role']}{channel}{tool}: {row['text']}")
        return "\n".join(lines)
    return json.dumps(public, indent=2)


def metrics_for(gaps: list[dict], now: Optional[datetime] = None) -> dict[str, Any]:
    moment = now or datetime.now(timezone.utc)
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    opened = len(gaps)
    answered = [row for row in gaps if row.get("status") == "answered"]
    recent_cut = moment - timedelta(days=7)
    recent = []
    prior = []
    for row in answered:
        when = parse_time(row.get("updated_at") or row.get("created_at"))
        try:
            score = float(row.get("confidence") or 0)
        except (TypeError, ValueError):
            score = 0.0
        if when is not None and when >= recent_cut:
            recent.append(score)
        else:
            prior.append(score)
    avg = sum(float(row.get("confidence") or 0) for row in answered) / len(answered) if answered else 0.0
    recent_avg = sum(recent) / len(recent) if recent else avg
    prior_avg = sum(prior) / len(prior) if prior else recent_avg
    return {
        "opened": opened,
        "answered": len(answered),
        "open": sum(1 for row in gaps if row.get("status") == "open"),
        "researching": sum(1 for row in gaps if row.get("status") == "researching"),
        "needs_user": sum(1 for row in gaps if row.get("status") == "needs_user"),
        "confidence_avg": round(avg, 2),
        "confidence_trend": round(recent_avg - prior_avg, 2),
    }


def digest_summary(digest: dict) -> str:
    lines = ["What I learned"]
    clones = digest.get("clones") or []
    empty = True
    for clone in clones:
        name = clone.get("name") or "Clone"
        for fact in clone.get("facts") or []:
            empty = False
            lines.append(f"{name} remembered: {fact}")
        for row in clone.get("answered") or []:
            empty = False
            lines.append(f"{name} answered: {row.get('question')} — {row.get('answer')}")
        for row in clone.get("needs_user") or []:
            empty = False
            lines.append(f"{name} will ask you: {row.get('question')}")
        for row in clone.get("proposals") or []:
            empty = False
            lines.append(f"{name} suggested a voice change: {row.get('line')}")
    if empty:
        lines.append("Nothing new overnight.")
    return "\n".join(lines)


def search_folder(folder: str, question: str) -> list[dict]:
    """Read text files inside the clone's folder. Stays on this PC."""
    if not folder:
        return []
    root = Path(folder)
    try:
        if not root.is_dir():
            return []
        root_resolved = root.resolve()
    except OSError:
        return []
    hits: list[dict] = []
    seen = 0
    try:
        paths = list(root.rglob("*"))
    except OSError:
        return []
    for path in paths:
        if seen >= 40 or len(hits) >= 3:
            break
        if not path.is_file() or path.suffix.lower() not in {".md", ".txt"}:
            continue
        try:
            path.resolve().relative_to(root_resolved)
        except (OSError, ValueError):
            continue
        seen += 1
        try:
            text = path.read_text(encoding="utf-8", errors="ignore")[:4000]
        except OSError:
            continue
        if not relevant(question, text):
            continue
        hits.append({
            "text": " ".join(text.split())[:500],
            "citation": f"file:{path.name}",
            "source": "vault",
        })
    return hits


def _parse_provider_body(wire: str, payload: Any) -> str:
    if not isinstance(payload, dict):
        return ""
    if wire == "anthropic":
        parts = payload.get("content") or []
        if parts and isinstance(parts[0], dict):
            return str(parts[0].get("text") or "")
        return ""
    if wire == "gemini":
        candidates = payload.get("candidates") or []
        if not candidates or not isinstance(candidates[0], dict):
            return ""
        parts = ((candidates[0].get("content") or {}).get("parts") or [])
        if parts and isinstance(parts[0], dict):
            return str(parts[0].get("text") or "")
        return ""
    choices = payload.get("choices") or []
    if not choices or not isinstance(choices[0], dict):
        return ""
    message = choices[0].get("message") or {}
    return str(message.get("content") or "")


def http_provider_sync(provider_id: str, prompt: str, key: str) -> str:
    """Call one opted-in provider. The key is a header, never part of the URL or the result."""
    spec = PROVIDER_BY_ID.get(provider_id)
    secret = (key or "").strip()
    if spec is None or spec.local or not secret:
        return ""
    user = " ".join((prompt or "").split())[:4000]
    if spec.wire == "anthropic":
        body = {
            "model": spec.model,
            "max_tokens": 400,
            "system": SYSTEM_LINE,
            "messages": [{"role": "user", "content": user}],
        }
        headers = {
            "x-api-key": secret,
            "anthropic-version": "2023-06-01",
            "content-type": "application/json",
        }
    elif spec.wire == "gemini":
        body = {"contents": [{"parts": [{"text": SYSTEM_LINE + "\n" + user}]}]}
        headers = {"x-goog-api-key": secret, "content-type": "application/json"}
    else:
        body = {
            "model": spec.model,
            "max_tokens": 400,
            "messages": [
                {"role": "system", "content": SYSTEM_LINE},
                {"role": "user", "content": user},
            ],
        }
        headers = {"Authorization": f"Bearer {secret}", "content-type": "application/json"}
    if secret and secret in spec.url:
        return ""
    data = json.dumps(body).encode("utf-8")
    request = urllib.request.Request(spec.url, data=data, headers=headers, method="POST")
    try:
        with urllib.request.urlopen(request, timeout=20) as response:
            payload = json.loads(response.read().decode("utf-8", "replace"))
        text = _parse_provider_body(spec.wire, payload)
    except Exception:
        return ""
    if secret and secret in text:
        text = text.replace(secret, "[redacted]")
    return " ".join(text.split())[:2000]


def ollama_sync(prompt: str) -> str:
    try:
        from llm_provider import ollama_base_url
    except Exception:
        return ""
    model = (os.environ.get("OLLAMA_TWIN_MODEL") or "llama3.1").strip() or "llama3.1"
    url = ollama_base_url().rstrip("/") + "/api/chat"
    body = {
        "model": model,
        "stream": False,
        "messages": [
            {"role": "system", "content": SYSTEM_LINE},
            {"role": "user", "content": (prompt or "")[:4000]},
        ],
    }
    request = urllib.request.Request(
        url,
        data=json.dumps(body).encode("utf-8"),
        headers={"content-type": "application/json"},
        method="POST",
    )
    try:
        with urllib.request.urlopen(request, timeout=40) as response:
            payload = json.loads(response.read().decode("utf-8", "replace"))
    except Exception:
        return ""
    message = payload.get("message") if isinstance(payload, dict) else None
    if isinstance(message, dict):
        return " ".join(str(message.get("content") or "").split())[:2000]
    return ""


class LearningDesk:
    def __init__(
        self,
        repo: Any,
        *,
        asker: Optional[Callable[[str, str], Awaitable[str]]] = None,
        web: Optional[Callable[[str], Awaitable[list[dict]]]] = None,
        search: Optional[Callable[..., Awaitable[list[dict]]]] = None,
        clock: Optional[Callable[[], datetime]] = None,
        sealer: Optional[Callable[[str], str]] = None,
    ) -> None:
        self.repo = repo
        self.asker = asker
        self.web = web
        self.search = search
        self.clock = clock
        self.sealer = sealer or _default_sealer

    def _now(self) -> datetime:
        moment = self.clock() if self.clock else datetime.now(timezone.utc)
        if moment.tzinfo is None:
            moment = moment.replace(tzinfo=timezone.utc)
        return moment.astimezone(timezone.utc)

    async def settings_for(self, user_id: str) -> dict[str, Any]:
        stored = await self.repo.get_settings(user_id)
        doc = merge_settings(stored)
        doc["user_id"] = user_id
        return doc

    async def view_settings(self, user_id: str) -> dict[str, Any]:
        return public_settings(await self.repo.get_settings(user_id))

    async def save(self, user_id: str, patch: dict) -> dict[str, Any]:
        stored = await self.repo.get_settings(user_id)
        doc = apply_settings_patch(stored, patch or {}, self.sealer)
        doc["user_id"] = user_id
        if stored and stored.get("last_run_at"):
            doc["last_run_at"] = stored.get("last_run_at") or ""
        await self.repo.save_settings(doc)
        return public_settings(doc)

    async def record_input(self, user_id: str, clone_id: str, text: str, *, channel: str) -> dict:
        kind = "mic" if channel == "mic" else "text"
        doc = {
            "message_id": new_id("msg"),
            "user_id": user_id,
            "clone_id": clone_id,
            "role": "transcript" if kind == "mic" else "user",
            "channel": kind,
            "text": " ".join((text or "").split())[:4000],
            "created_at": stamp(lambda: self._now()),
        }
        if not doc["text"]:
            raise ValueError("Say something first")
        await self.repo.add_message(doc)
        return history_row(doc)

    async def search_history(self, user_id: str, clone_id: str, query: str = "", limit: int = 50) -> list[dict]:
        settings = await self.settings_for(user_id)
        rows = await self._visible_messages(user_id, clone_id, settings)
        needle = " ".join((query or "").lower().split())
        if needle:
            rows = [
                row for row in rows
                if needle in str(row.get("text") or "").lower()
                or needle in str(row.get("tool") or "").lower()
                or needle in str(row.get("channel") or "").lower()
                or needle in str(row.get("role") or "").lower()
            ]
        cap = min(MAX_EXPORT, max(1, int(limit or 50)))
        return [history_row(row) for row in rows[-cap:]]

    async def export(self, user_id: str, clone_id: str, fmt: str = "json") -> str:
        settings = await self.settings_for(user_id)
        rows = await self._visible_messages(user_id, clone_id, settings)
        return export_history(rows, fmt)

    async def _visible_messages(self, user_id: str, clone_id: str, settings: dict) -> list[dict]:
        rows = await self.repo.list_messages(user_id, clone_id or None)
        now = self._now()
        return [row for row in rows if not is_expired(row.get("created_at"), settings["retention"], now)]

    async def apply_retention(self, user_id: str, now: Optional[datetime] = None) -> int:
        settings = await self.settings_for(user_id)
        moment = now or self._now()
        rows = await self.repo.list_messages(user_id, None)
        stale = [
            row["message_id"] for row in rows
            if row.get("message_id") and is_expired(row.get("created_at"), settings["retention"], moment)
        ]
        if stale:
            await self.repo.delete_messages(user_id, stale)
        return len(stale)

    async def observe_turn(
        self,
        user_id: str,
        clone_id: str,
        question: str,
        reply: str,
        *,
        channel: str = "text",
        tools: Optional[list[str]] = None,
        grounding: Optional[float] = None,
        signal: str = "",
    ) -> Optional[dict]:
        del channel, tools
        reasons = detect_gap(question, reply, grounding=grounding, signal=signal)
        if not reasons:
            return None
        asked = question
        if is_correction(question) or "correction" in reasons:
            rows = await self.repo.list_messages(user_id, clone_id)
            earlier = [
                row for row in rows
                if row.get("role") == "user" and " ".join(str(row.get("text") or "").split()) != " ".join(question.split())
            ]
            if earlier:
                asked = str(earlier[-1].get("text") or question)
                if "correction" not in reasons:
                    reasons.append("correction")
        return await self._open_gap(user_id, clone_id, asked, reply, reasons)

    async def feedback(self, user_id: str, clone_id: str, message_id: str, signal: str, note: str = "") -> dict:
        rows = await self.repo.list_messages(user_id, clone_id)
        target = next((row for row in rows if row.get("message_id") == message_id), None)
        if target is None:
            raise LookupError("Message not found")
        question = ""
        reply = str(target.get("text") or "")
        if target.get("role") == "user":
            question = reply
            reply = ""
        else:
            seen = False
            for row in reversed(rows):
                if not seen:
                    if row.get("message_id") == message_id:
                        seen = True
                    continue
                if row.get("role") == "user" and row.get("text"):
                    question = str(row.get("text") or "")
                    break
        kind = "correction" if (signal or "").strip().lower() == "correction" or note else "thumbs_down"
        if (signal or "").strip().lower() in {"up", "thumbs_up"}:
            return {"ok": True, "gap": None}
        reasons = ["correction" if kind == "correction" and note else "thumbs_down"]
        if note and is_correction(note):
            reasons = ["correction"]
        gap = await self._open_gap(user_id, clone_id, question or note or reply, reply, reasons, note=note)
        return {"ok": True, "gap": _public_gap(gap)}

    async def _open_gap(
        self,
        user_id: str,
        clone_id: str,
        question: str,
        reply: str,
        reasons: list[str],
        note: str = "",
    ) -> dict:
        text = " ".join((question or "").split())[:500]
        if not text:
            text = " ".join((reply or "").split())[:500] or "Untitled question"
        key = " ".join(text.lower().split())
        existing = await self.repo.list_gaps(user_id, clone_id)
        for gap in existing:
            if gap.get("status") == "answered":
                continue
            if " ".join(str(gap.get("question") or "").lower().split()) == key:
                merged = list(dict.fromkeys([*(gap.get("reasons") or []), *reasons]))
                gap["reasons"] = merged
                gap["reply"] = reply or gap.get("reply") or ""
                gap["personal"] = is_personal(text)
                if note:
                    gap["note"] = note[:500]
                gap["updated_at"] = stamp(lambda: self._now())
                await self.repo.save_gap(gap)
                return gap
        doc = {
            "gap_id": new_id("gap"),
            "user_id": user_id,
            "clone_id": clone_id,
            "question": text,
            "reply": " ".join((reply or "").split())[:800],
            "status": "open",
            "reasons": list(dict.fromkeys(reasons)),
            "personal": is_personal(text),
            "attempts": [],
            "sources": [],
            "citations": [],
            "answer": "",
            "confidence": 0.0,
            "note": (note or "")[:500],
            "created_at": stamp(lambda: self._now()),
            "updated_at": stamp(lambda: self._now()),
        }
        await self.repo.add_gap(doc)
        return doc

    async def run(self, user_id: str, *, clone_id: str = "", force: bool = False, now: Optional[datetime] = None) -> dict:
        moment = now or self._now()
        settings = await self.settings_for(user_id)
        if not force and not learning_due(settings.get("last_run_at") or "", settings["quiet_hour"], moment, settings["timezone"]):
            return {"ok": True, "skipped": True, "reason": "not_due"}
        removed = await self.apply_retention(user_id, moment)
        clones = await self.repo.list_clones(user_id)
        if clone_id:
            clones = [row for row in clones if clone_id in {row.get("clone_id"), row.get("assistant_id")}]
        sections = []
        for clone in clones:
            cid = clone.get("clone_id") or clone.get("assistant_id") or ""
            if not cid:
                continue
            sections.append(await self._learn_clone(user_id, clone, settings, moment))
        digest = {
            "digest_id": new_id("dig"),
            "user_id": user_id,
            "created_at": stamp(lambda: moment),
            "title": "What I learned",
            "clones": sections,
            "retention_removed": removed,
            "metrics": metrics_for(await self.repo.list_gaps(user_id, None), moment),
        }
        digest["summary"] = digest_summary(digest)
        await self.repo.add_digest(digest)
        settings["last_run_at"] = stamp(lambda: moment)
        settings["user_id"] = user_id
        await self.repo.save_settings(settings)
        logger.info(
            "clone learning finished user=%s clones=%s removed=%s",
            user_id,
            len(sections),
            removed,
        )
        return {"ok": True, "skipped": False, "digest": _public_digest(digest)}

    async def _learn_clone(self, user_id: str, clone: dict, settings: dict, moment: datetime) -> dict:
        cid = clone.get("clone_id") or clone.get("assistant_id") or ""
        name = str(clone.get("name") or "Clone")
        messages = await self.repo.list_messages(user_id, cid)
        facts = []
        for fact in extract_facts(messages, moment):
            if await self._remember(user_id, cid, fact["text"], {
                "message_id": fact["message_id"],
                "at": fact["at"],
                "kind": "preference",
            }, visibility="private", kind="preference"):
                facts.append(fact["text"])
        proposals = []
        instructions = str(clone.get("instructions") or "")
        for row in messages:
            if row.get("role") != "user":
                continue
            moment_row = parse_time(row.get("created_at"))
            if moment_row is not None and moment_row < moment - timedelta(hours=24):
                continue
            line = propose_instruction(instructions, str(row.get("text") or ""))
            if not line:
                continue
            prior = await self.repo.list_proposals(user_id)
            if any(
                item.get("clone_id") == cid and item.get("line") == line and item.get("status") == "pending"
                for item in prior
            ):
                continue
            proposal = {
                "proposal_id": new_id("prop"),
                "user_id": user_id,
                "clone_id": cid,
                "before": instructions[:2000],
                "after": (instructions + "\n" + line).strip()[:2000],
                "line": line,
                "status": "pending",
                "created_at": stamp(lambda: moment),
            }
            await self.repo.add_proposal(proposal)
            proposals.append({"proposal_id": proposal["proposal_id"], "line": line, "status": "pending"})
        gaps = [row for row in await self.repo.list_gaps(user_id, cid) if row.get("status") in {"open", "researching"}]
        gaps.sort(key=lambda row: str(row.get("created_at") or ""))
        answered = []
        needs = []
        for gap in gaps[:MAX_GAPS]:
            updated = await self.research_gap(user_id, clone, gap, settings, moment)
            row = {
                "gap_id": updated.get("gap_id"),
                "question": updated.get("question"),
                "answer": updated.get("answer") or "",
                "confidence": updated.get("confidence") or 0,
                "citations": updated.get("citations") or [],
                "status": updated.get("status"),
            }
            if updated.get("status") == "answered":
                answered.append(row)
            elif updated.get("status") == "needs_user":
                needs.append(row)
        return {
            "clone_id": cid,
            "name": name,
            "facts": facts,
            "answered": answered,
            "needs_user": needs,
            "proposals": proposals,
        }

    async def research_gap(self, user_id: str, clone: dict, gap: dict, settings: dict, moment: datetime) -> dict:
        cid = clone.get("clone_id") or clone.get("assistant_id") or ""
        question = str(gap.get("question") or "")
        personal = bool(gap.get("personal") or is_personal(question))
        gap["status"] = "researching"
        gap["personal"] = personal
        gap["updated_at"] = stamp(lambda: moment)
        attempts = list(gap.get("attempts") or [])
        answers: list[dict] = []
        memories = await self.repo.list_memories(user_id, cid)
        private_texts = _private_texts(memories)
        hits: list[dict] = []
        if self.search is not None:
            try:
                found = await self.search(question, clone)
            except Exception:
                found = []
            for hit in found or []:
                text = " ".join(str(hit.get("text") or "").split())
                if text and relevant(question, text):
                    hits.append({
                        "text": text[:500],
                        "citation": str(hit.get("citation") or "vault"),
                        "source": "vault",
                    })
        if hits:
            answers.append(hits[0])
            attempts.append(_attempt("vault", "hit", moment))
        else:
            attempts.append(_attempt("vault", "miss", moment))
        if self.asker is not None:
            local_prompt = question
            if hits:
                local_prompt += "\n\nNotes already on this PC:\n" + "\n".join(hit["text"][:300] for hit in hits[:3])
            local_reply = await self._ask("ollama", local_prompt)
            if local_reply and not is_uncertain(local_reply):
                answers.append({"text": local_reply, "citation": "ollama", "source": "ollama"})
                attempts.append(_attempt("ollama", "hit", moment))
            else:
                attempts.append(_attempt("ollama", "miss" if not local_reply else "uncertain", moment))
        outbound = prepare_outbound(question, private_texts)
        if personal or outbound.blocked:
            await self._audit(user_id, gap, "outside", "", True, outbound.reason or "personal", outbound.redactions, moment)
            attempts.append(_attempt("outside", "blocked", moment, outbound.reason or "personal"))
        else:
            if self.web is not None:
                try:
                    web_hits = await self.web(outbound.text)
                except Exception:
                    web_hits = []
                await self._audit(user_id, gap, "odysseus", outbound.text, False, "", outbound.redactions, moment)
                kept = False
                for hit in web_hits or []:
                    text = " ".join(str(hit.get("text") or "").split())
                    if not text or is_uncertain(text):
                        continue
                    if any(secret.lower() in text.lower() for secret in private_texts if len(secret) >= 8):
                        continue
                    answers.append({
                        "text": text[:800],
                        "citation": str(hit.get("citation") or "odysseus"),
                        "source": "web",
                    })
                    kept = True
                    break
                attempts.append(_attempt("odysseus", "hit" if kept else "miss", moment))
            if settings.get("autonomy") != "autonomous":
                attempts.append(_attempt("outside", "blocked", moment, "ask_first"))
                await self._audit(user_id, gap, "outside", "", True, "ask_first", outbound.redactions, moment)
            else:
                spend = await self.repo.list_spend(user_id)
                for spec in CATALOG:
                    if spec.local:
                        continue
                    state = (settings.get("providers") or {}).get(spec.id) or {}
                    if not state.get("enabled") or not provider_allowed(state, cid):
                        continue
                    if not state.get("key"):
                        attempts.append(_attempt(spec.id, "blocked", moment, "no_key"))
                        continue
                    cents = estimate_cents(spec.id, outbound.text)
                    block = budget_block(settings, spend, spec.id, cents, moment)
                    if block:
                        attempts.append(_attempt(spec.id, "blocked", moment, block))
                        await self._audit(user_id, gap, spec.id, "", True, block, outbound.redactions, moment)
                        continue
                    reply = await self._ask(spec.id, outbound.text)
                    await self._audit(user_id, gap, spec.id, outbound.text, False, "", outbound.redactions, moment)
                    if cents > 0:
                        spent = {
                            "spend_id": new_id("spd"),
                            "user_id": user_id,
                            "provider_id": spec.id,
                            "cents": cents,
                            "day": moment.strftime("%Y-%m-%d"),
                            "month": moment.strftime("%Y-%m"),
                            "created_at": stamp(lambda: moment),
                        }
                        await self.repo.add_spend(spent)
                        spend.append(spent)
                    if reply and not is_uncertain(reply):
                        answers.append({"text": reply, "citation": spec.id, "source": spec.id})
                        attempts.append(_attempt(spec.id, "hit", moment))
                    else:
                        attempts.append(_attempt(spec.id, "miss", moment))
        scored = score_answers(answers)
        gap["attempts"] = attempts[-40:]
        gap["answer"] = scored["text"]
        gap["confidence"] = scored["confidence"]
        gap["citations"] = scored["citations"]
        gap["sources"] = scored["sources"]
        settled = (
            not personal
            and scored["confidence"] >= ANSWER_AT
            and bool(scored["text"])
            and not is_uncertain(scored["text"])
        )
        gap["status"] = "answered" if settled else "needs_user"
        gap["updated_at"] = stamp(lambda: moment)
        await self.repo.save_gap(gap)
        if settled:
            visibility = "private" if "vault" in scored["sources"] else "learned"
            await self._remember(user_id, cid, scored["text"], {
                "gap_id": gap.get("gap_id"),
                "citations": scored["citations"],
                "sources": scored["sources"],
                "kind": "learned",
            }, visibility=visibility, kind="learned")
        return gap

    async def _ask(self, provider_id: str, prompt: str) -> str:
        if self.asker is None:
            return ""
        try:
            reply = await self.asker(provider_id, prompt)
        except Exception:
            return ""
        return " ".join(str(reply or "").split())[:2000]

    async def _remember(self, user_id, clone_id, text, provenance, *, visibility: str, kind: str) -> bool:
        cleaned = " ".join((text or "").split())[:500]
        if not cleaned:
            return False
        rows = await self.repo.list_memories(user_id, clone_id)
        for row in rows:
            if row.get("status") == "reverted":
                continue
            if " ".join(str(row.get("text") or "").split()).lower() == cleaned.lower():
                return False
        await self.repo.add_memory({
            "memory_id": new_id("mem"),
            "user_id": user_id,
            "clone_id": clone_id,
            "text": cleaned,
            "kind": kind,
            "visibility": visibility,
            "status": "active",
            "reversible": True,
            "provenance": provenance,
            "created_at": stamp(lambda: self._now()),
        })
        return True

    async def _audit(self, user_id, gap, provider, sent, blocked, reason, redactions, moment) -> None:
        await self.repo.add_audit({
            "audit_id": new_id("aud"),
            "user_id": user_id,
            "clone_id": gap.get("clone_id") or "",
            "gap_id": gap.get("gap_id") or "",
            "provider": provider,
            "sent": sent if not blocked else "",
            "blocked": bool(blocked),
            "reason": reason or "",
            "redactions": list(redactions or []),
            "created_at": stamp(lambda: moment),
        })

    async def accept_gap(self, user_id: str, gap_id: str) -> dict:
        gaps = await self.repo.list_gaps(user_id, None)
        gap = next((row for row in gaps if row.get("gap_id") == gap_id), None)
        if gap is None:
            raise LookupError("Gap not found")
        answer = " ".join(str(gap.get("answer") or "").split())
        if not answer:
            raise ValueError("There isn't an answer to keep yet")
        gap["status"] = "answered"
        gap["updated_at"] = stamp(lambda: self._now())
        await self.repo.save_gap(gap)
        await self._remember(
            user_id,
            gap.get("clone_id") or "",
            answer,
            {"gap_id": gap_id, "citations": gap.get("citations") or [], "kind": "learned", "accepted": True},
            visibility="learned",
            kind="learned",
        )
        return _public_gap(gap)

    async def revert_memory(self, user_id: str, memory_id: str) -> dict:
        rows = await self.repo.list_memories(user_id, None)
        row = next((item for item in rows if item.get("memory_id") == memory_id), None)
        if row is None:
            raise LookupError("Memory not found")
        row["status"] = "reverted"
        row["reverted_at"] = stamp(lambda: self._now())
        await self.repo.save_memory(row)
        return {"memory_id": memory_id, "status": "reverted"}

    async def decide_proposal(self, user_id: str, proposal_id: str, decision: str) -> dict:
        rows = await self.repo.list_proposals(user_id)
        row = next((item for item in rows if item.get("proposal_id") == proposal_id), None)
        if row is None:
            raise LookupError("Proposal not found")
        choice = "approved" if (decision or "").strip().lower() == "approve" else "rejected"
        row["status"] = choice
        row["updated_at"] = stamp(lambda: self._now())
        await self.repo.save_proposal(row)
        if choice == "approved":
            await self.repo.update_clone(user_id, row.get("clone_id") or "", {"instructions": row.get("after") or ""})
        return {"proposal_id": proposal_id, "status": choice}

    async def digest(self, user_id: str) -> Optional[dict]:
        doc = await self.repo.latest_digest(user_id)
        return _public_digest(doc) if doc else None

    async def gaps(self, user_id: str, clone_id: str = "", status: str = "") -> list[dict]:
        rows = await self.repo.list_gaps(user_id, clone_id or None)
        if status:
            rows = [row for row in rows if row.get("status") == status]
        return [_public_gap(row) for row in rows]

    async def audit(self, user_id: str, limit: int = 50) -> list[dict]:
        rows = await self.repo.list_audit(user_id)
        public = []
        for row in rows[-max(1, min(200, limit)):]:
            public.append({
                "audit_id": row.get("audit_id"),
                "clone_id": row.get("clone_id") or "",
                "gap_id": row.get("gap_id") or "",
                "provider": row.get("provider") or "",
                "sent": row.get("sent") or "",
                "blocked": bool(row.get("blocked")),
                "reason": row.get("reason") or "",
                "redactions": row.get("redactions") or [],
                "created_at": row.get("created_at") or "",
            })
        return public

    async def metrics(self, user_id: str, clone_id: str = "") -> dict:
        return metrics_for(await self.repo.list_gaps(user_id, clone_id or None), self._now())


def _attempt(source: str, status: str, moment: datetime, reason: str = "") -> dict:
    return {
        "at": stamp(lambda: moment),
        "source": source,
        "status": status,
        "reason": reason,
    }


def _private_texts(rows: list[dict]) -> list[str]:
    texts = []
    for row in rows:
        if row.get("status") == "reverted":
            continue
        if row.get("visibility") == "learned":
            continue
        text = " ".join(str(row.get("text") or "").split())
        if text:
            texts.append(text)
    return texts


def _public_gap(gap: dict) -> dict:
    return {
        "gap_id": gap.get("gap_id"),
        "clone_id": gap.get("clone_id"),
        "question": gap.get("question") or "",
        "reply": gap.get("reply") or "",
        "status": gap.get("status") or "open",
        "reasons": gap.get("reasons") or [],
        "personal": bool(gap.get("personal")),
        "attempts": gap.get("attempts") or [],
        "sources": gap.get("sources") or [],
        "citations": gap.get("citations") or [],
        "answer": gap.get("answer") or "",
        "confidence": gap.get("confidence") or 0,
        "note": gap.get("note") or "",
        "created_at": gap.get("created_at") or "",
        "updated_at": gap.get("updated_at") or "",
    }


def _public_digest(digest: dict) -> dict:
    return {
        "digest_id": digest.get("digest_id"),
        "created_at": digest.get("created_at") or "",
        "title": digest.get("title") or "What I learned",
        "summary": digest.get("summary") or digest_summary(digest),
        "clones": digest.get("clones") or [],
        "metrics": digest.get("metrics") or {},
        "retention_removed": digest.get("retention_removed") or 0,
    }


def _default_sealer(plain: str) -> str:
    from byo_secrets import store_key

    return store_key(plain)


async def production_web(redacted: str) -> list[dict]:
    text = " ".join((redacted or "").split())[:4000]
    if not text:
        return []
    try:
        from odysseus_client import OdysseusClient, context_for_odysseus, current_odysseus

        safe = context_for_odysseus(text, audience="owner")
        client = OdysseusClient(await current_odysseus())
        draft = await client.web_search(safe)
    except Exception:
        return []
    if not getattr(draft, "ok", False):
        return []
    body = " ".join(str(getattr(draft, "text", "") or "").split())
    if not body:
        return []
    return [{"text": body[:800], "citation": "odysseus", "source": "web"}]


def make_asker(repo: Any, user_id: str) -> Callable[[str, str], Awaitable[str]]:
    async def ask(provider_id: str, prompt: str) -> str:
        import asyncio

        if provider_id == "ollama":
            return await asyncio.to_thread(ollama_sync, prompt)
        stored = await repo.get_settings(user_id)
        settings = merge_settings(stored)
        state = (settings.get("providers") or {}).get(provider_id) or {}
        sealed = str(state.get("key") or "")
        if not sealed:
            return ""
        try:
            from byo_secrets import read_key

            key = read_key(sealed)
        except Exception:
            return ""
        if not key:
            return ""
        return await asyncio.to_thread(http_provider_sync, provider_id, prompt, key)

    return ask


def make_search(repo: Any, user_id: str) -> Callable[..., Awaitable[list[dict]]]:
    async def search(question: str, clone: dict) -> list[dict]:
        cid = clone.get("clone_id") or clone.get("assistant_id") or ""
        rows = await repo.list_memories(user_id, cid)
        hits = []
        for row in rows:
            if row.get("status") == "reverted":
                continue
            text = " ".join(str(row.get("text") or "").split())
            if not relevant(question, text):
                continue
            hits.append({
                "text": text[:500],
                "citation": f"memory:{row.get('memory_id') or 'note'}",
                "source": "vault",
            })
        hits.extend(search_folder(str(clone.get("documents_folder") or ""), question))
        return hits[:6]

    return search
