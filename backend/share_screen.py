"""Opt-in Share Screen for the chat-first Twin sitting.

Captures stay on this computer. They never go to Bring Your Own AI, Grok Bot,
or Cursor unless the owner confirms that specific send.
"""
from __future__ import annotations

from typing import Any

CONFIRM_PROMPT = "Share this screen with your Twin? The picture stays on this computer."
INDICATOR = "Sharing screen"
STOP_LABEL = "Stop sharing"


def plan_start(*, allowed: bool, confirmed: bool) -> dict[str, Any]:
    if not allowed:
        return {
            "allowed": False,
            "confirmed": False,
            "sharing": False,
            "may_capture": False,
            "twin_lead": "Share Screen stays off until you opt in. I will not look at this computer until you say so.",
            "confirm_prompt": CONFIRM_PROMPT,
        }
    if not confirmed:
        return {
            "allowed": True,
            "confirmed": False,
            "sharing": False,
            "may_capture": False,
            "twin_lead": "Share Screen is opted in, but I will not capture until you confirm.",
            "confirm_prompt": CONFIRM_PROMPT,
        }
    return {
        "allowed": True,
        "confirmed": True,
        "sharing": True,
        "may_capture": True,
        "twin_lead": "Sharing screen. I will look only when you ask, and the picture stays on this computer.",
        "confirm_prompt": "Confirmed. Sharing screen.",
    }


def may_capture(*, sharing: bool, confirmed: bool) -> bool:
    return bool(sharing and confirmed)


_CURLY_APOSTROPHES = str.maketrans({
    "\u2019": "'",
    "\u2018": "'",
    "\u02bc": "'",
    "`": "'",
})


def _stop_text(text: str | None) -> str:
    raw = (text or "").strip().lower().translate(_CURLY_APOSTROPHES)
    cleaned = "".join(" " if ch == "'" else ch if ch.isalnum() or ch.isspace() else " " for ch in raw)
    return " ".join(cleaned.split())


def is_negated_stop(text: str | None) -> bool:
    raw = _stop_text(text)
    stop_at = raw.find("stop sharing")
    if stop_at < 0:
        stop_at = raw.find("stop share screen")
    if stop_at < 0:
        return False
    before = raw[:stop_at]
    return any(token in before for token in (" not ", "dont", "don t", "do not", "never")) or before.startswith("not ")


def is_stop_request(text: str | None) -> bool:
    raw = _stop_text(text)
    if not raw or is_negated_stop(text):
        return False
    return raw in {
        "stop sharing",
        "please stop sharing",
        "stop sharing please",
        "can you stop sharing",
        "could you stop sharing",
        "would you stop sharing",
        "hey stop sharing",
        "stop share screen",
        "please stop share screen",
        "stop share screen please",
        "can you stop share screen",
        "stop sharing screen",
        "please stop sharing screen",
        "stop sharing screen please",
        "can you stop sharing screen",
    }


def may_send_capture_externally(*, sharing: bool, external_confirmed: bool) -> bool:
    """Screen captures never leave unless that specific external send is confirmed."""
    _ = sharing
    return bool(external_confirmed)


def indicator(*, sharing: bool) -> dict[str, Any]:
    return {
        "sharing": bool(sharing),
        "label": INDICATOR if sharing else "",
        "stop_label": STOP_LABEL if sharing else "",
        "visible": bool(sharing),
    }


def local_vision_prompt(question: str, description: str) -> str:
    asked = (question or "").strip() or "What is on this screen?"
    seen = (description or "").strip()
    if not seen:
        return asked
    return (
        "The owner asked about this computer screen. Use only this local description.\n"
        f"Screen: {seen}\n"
        f"Question: {asked}"
    )
