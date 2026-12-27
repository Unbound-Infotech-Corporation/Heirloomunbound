"""Chat-first capability routing for Heirloom Unbound.

Menu ids and natural-language cues resolve to the same guided Twin flow.
"""
from __future__ import annotations

import re
from typing import Any

from share_screen import is_negated_stop, is_stop_request

GROUPS: tuple[dict[str, Any], ...] = (
    {
        "id": "story",
        "label": "Tell Your Story (Biographer)",
        "items": (
            {
                "id": "story",
                "label": "Tell Your Story (Biographer)",
                "cue": "help me tell my story",
                "twin_lead": "I can sit with you as a biographer. We will go one memory at a time, and nothing is filed until you say so.",
                "document_id": "interviewer",
            },
        ),
    },
    {
        "id": "voice",
        "label": "Voice & Avatar",
        "items": (
            {
                "id": "voice",
                "label": "Voice & Avatar",
                "cue": "help me clone my voice",
                "twin_lead": "We can clone your voice and make a likeness. I will walk you through it here, step by step.",
                "document_id": "avatar",
            },
        ),
    },
    {
        "id": "vault",
        "label": "Memory Vault",
        "items": (
            {
                "id": "vault",
                "label": "Memory Vault",
                "cue": "record a memory",
                "twin_lead": "Your Memory Vault holds what you file. Ask does not file. I can help you record a memory now.",
                "document_id": "archive",
            },
        ),
    },
    {
        "id": "letters",
        "label": "Letters & Heir Portal",
        "items": (
            {
                "id": "letters",
                "label": "Letters & Heir Portal",
                "cue": "write a letter for my heirs",
                "twin_lead": "Letters and the heir portal stay in your hands. I can help you write, seal, and decide who receives them.",
                "document_id": "letters",
            },
        ),
    },
    {
        "id": "workstation",
        "label": "Workstation & Add-Ons",
        "items": (
            {
                "id": "workstation",
                "label": "Workstation & Add-Ons",
                "cue": "open workstation mode",
                "twin_lead": "Workstation Mode opens the full suite: Assist, Models, Mixer, and the rest. Chat stays here when you come back.",
                "document_id": None,
            },
            {
                "id": "grok-bot",
                "label": "Connect Grok Bot",
                "cue": "connect grok bot",
                "twin_lead": "Grok Bot is optional, with a free tier first. Your local Twin stays private and in charge until you confirm.",
                "document_id": None,
            },
            {
                "id": "cursor",
                "label": "Hand off to Cursor",
                "cue": "hand this off to cursor",
                "twin_lead": "Cursor is an optional workstation tool. I can prepare a task brief and a project folder for you.",
                "document_id": "code",
            },
            {
                "id": "byo-ai",
                "label": "Ask another AI",
                "cue": "ask another ai",
                "twin_lead": "Bring Your Own AI is optional. Your local Twin stays private and in charge until you confirm.",
                "document_id": None,
            },
            {
                "id": "share-screen",
                "label": "Share Screen",
                "cue": "share my screen",
                "twin_lead": "Share Screen stays off until you opt in. The picture stays on this computer.",
                "document_id": None,
            },
        ),
    },
)

_STOP_SHARE_PHRASES = frozenset({"stop sharing", "please stop sharing", "stop share screen"})

_PHRASES: tuple[tuple[str, tuple[str, ...]], ...] = (
    ("settings", ("open settings", "open setting", "go to settings", "show settings")),
    ("models", ("models and storage", "models storage", "open models", "choose a model tier")),
    ("backup", ("open backup", "backup my vault", "make a backup", "back up my vault")),
    ("workstation", ("workstation mode", "open workstation", "open workstation mode")),
    ("grok-bot", ("connect grok bot", "connect grok", "use grok bot")),
    ("cursor", ("hand this off to cursor", "open cursor", "handoff to cursor", "build an app in cursor", "cursor workstation")),
    ("byo-ai", ("ask another ai", "bring your own ai", "use my openai key", "ask claude", "ask grok", "ask gemini")),
    ("share-screen", ("share my screen", "can you see my screen", "share screen", "look at my screen", "stop sharing", "please stop sharing", "stop share screen")),
    ("voice", ("clone my voice", "help me clone my voice", "voice clone", "make a likeness", "voice and avatar")),
    ("story", ("tell my story", "help me tell my story", "interview me", "tell your story")),
    ("vault", ("record a memory", "open memory vault", "file a memory", "open the vault", "open archive")),
    ("letters", ("write a letter", "open heir portal", "letters and heir portal", "write a sealed letter")),
)

_REQUEST_STARTS = {
    "help",
    "open",
    "record",
    "clone",
    "connect",
    "hand",
    "ask",
    "share",
    "look",
    "stop",
    "use",
    "bring",
    "make",
    "write",
    "tell",
    "show",
    "go",
    "start",
    "please",
    "choose",
}


def normalize(text: str | None) -> str:
    raw = (text or "").strip().lower()
    cleaned = re.sub(r"[^a-z0-9\s]+", " ", raw)
    return " ".join(cleaned.split())


def item_by_id(capability_id: str | None) -> dict[str, Any] | None:
    key = (capability_id or "").strip().lower()
    for group in GROUPS:
        for item in group["items"]:
            if item["id"] == key:
                return dict(item)
    extras = {
        "settings": {
            "id": "settings",
            "label": "Settings",
            "cue": "open settings",
            "twin_lead": "Settings stay in the File menu until you need them. I can open them now.",
            "document_id": "settings",
        },
        "models": {
            "id": "models",
            "label": "Models & Storage",
            "cue": "open models",
            "twin_lead": "I can recommend a talking mind from this computer's memory, with Standard as the quality floor.",
            "document_id": "models",
        },
        "backup": {
            "id": "backup",
            "label": "Backup",
            "cue": "make a backup",
            "twin_lead": "Backup stays with you. I can open Setup Center so you can keep a copy of this vault.",
            "document_id": "setup",
        },
    }
    return extras.get(key)


def route_from_menu(capability_id: str) -> dict[str, Any]:
    item = item_by_id(capability_id)
    if item is None:
        raise ValueError(f"Unknown capability: {capability_id}")
    return _route(item, "menu")


def try_route(text: str | None) -> dict[str, Any] | None:
    normalized = normalize(text)
    if not normalized:
        return None
    for capability_id, phrases in _PHRASES:
        for phrase in phrases:
            needle = normalize(phrase)
            if _phrase_matches(normalized, needle):
                if capability_id == "share-screen" and needle in _STOP_SHARE_PHRASES:
                    if is_negated_stop(text) or not is_stop_request(text):
                        continue
                item = item_by_id(capability_id)
                if item is None:
                    return None
                routed = _route(item, "language")
                if capability_id == "share-screen" and is_stop_request(text):
                    routed["needs_confirm"] = False
                    routed["twin_lead"] = "Stopped sharing. I cannot see this screen."
                return routed
    return None


def _phrase_matches(normalized: str, needle: str) -> bool:
    if not needle:
        return False
    if normalized == needle:
        return True
    hay = f" {normalized} "
    if f" {needle} " not in hay:
        return False
    words = normalized.split()
    return len(words) <= 8 or (words[0] in _REQUEST_STARTS)


def same_flow(menu: dict[str, Any], language: dict[str, Any]) -> bool:
    return (
        menu.get("capability_id") == language.get("capability_id")
        and menu.get("document_id") == language.get("document_id")
        and menu.get("twin_lead") == language.get("twin_lead")
    )


def grok_bot_plan(opted_in: bool, confirmed: bool) -> dict[str, Any]:
    if not opted_in:
        return {
            "opted_in": False,
            "confirmed": False,
            "may_leave_local_twin": False,
            "twin_lead": "Grok Bot stays off until you opt in. Your local Twin stays private and in charge.",
            "confirm_prompt": "Connect Grok Bot? Nothing leaves this Twin until you confirm.",
        }
    if not confirmed:
        return {
            "opted_in": True,
            "confirmed": False,
            "may_leave_local_twin": False,
            "twin_lead": "Grok Bot is opted in, but I will not prepare a note until you confirm this turn.",
            "confirm_prompt": (
                "Prepare a Grok Bot note for this sitting? Free tier first. Paid only if you choose to upgrade. "
                "Your local Twin stays private and in charge."
            ),
        }
    return {
        "opted_in": True,
        "confirmed": True,
        "may_leave_local_twin": True,
        "twin_lead": (
            "You confirmed. I prepared a Grok Bot note on this computer. "
            "Open Grok Bot when you are ready. The Twin stays the voice of Heirloom Unbound."
        ),
        "confirm_prompt": "Confirmed for this turn only.",
    }


def public_catalog() -> dict[str, Any]:
    return {
        "product": "Heirloom Unbound",
        "groups": [
            {
                "id": group["id"],
                "label": group["label"],
                "items": [dict(item) for item in group["items"]],
            }
            for group in GROUPS
        ],
    }


def _route(item: dict[str, Any], source: str) -> dict[str, Any]:
    capability_id = item["id"]
    kind = {
        "workstation": "workstation",
        "grok-bot": "grok-bot",
        "cursor": "cursor",
        "byo-ai": "byo-ai",
        "share-screen": "share-screen",
        "settings": "settings",
        "models": "models",
        "backup": "backup",
    }.get(capability_id, "capability")
    return {
        "kind": kind,
        "capability_id": capability_id,
        "source": source,
        "cue": item["cue"],
        "twin_lead": item["twin_lead"],
        "document_id": item["document_id"],
        "needs_confirm": capability_id in {"grok-bot", "cursor", "byo-ai", "share-screen"},
    }
