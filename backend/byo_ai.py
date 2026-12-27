"""Opt-in Bring Your Own AI for Heirloom Unbound.

Local Twin models stay the default. A provider is used only after the owner
opts in and confirms that turn. Raw keys are never returned.
"""
from __future__ import annotations

from typing import Any, Awaitable, Callable, Mapping, Optional
from urllib.parse import urljoin

import httpx

from byo_secrets import preview_key, read_key, scrub

PROVIDERS = ("anthropic", "openai", "xai", "gemini", "custom")
PROVIDER_LABELS = {
    "anthropic": "Claude (Anthropic)",
    "openai": "OpenAI",
    "xai": "Grok (xAI)",
    "gemini": "Gemini (Google)",
    "custom": "OpenAI-compatible endpoint",
}
DEFAULT_MODELS = {
    "anthropic": "claude-sonnet-4-5",
    "openai": "gpt-4o-mini",
    "xai": "grok-3",
    "gemini": "gemini-2.0-flash",
    "custom": "",
}
KEY_FIELDS = {
    "anthropic": "anthropic_api_key",
    "openai": "openai_api_key",
    "xai": "xai_api_key",
    "gemini": "gemini_api_key",
    "custom": "custom_ai_api_key",
}
DEFAULT_BASES = {
    "anthropic": "https://api.anthropic.com",
    "openai": "https://api.openai.com/v1",
    "xai": "https://api.x.ai/v1",
    "gemini": "https://generativelanguage.googleapis.com/v1beta",
    "custom": "",
}
CONFIRM_PROMPT = "Nothing leaves this local Twin until you confirm."

Poster = Callable[[str, Mapping[str, str], Mapping[str, Any], float], Awaitable[Mapping[str, Any]]]


def normalize_provider(raw: str | None) -> str:
    text = (raw or "").strip().lower()
    aliases = {
        "claude": "anthropic",
        "anthropic": "anthropic",
        "openai": "openai",
        "gpt": "openai",
        "grok": "xai",
        "xai": "xai",
        "gemini": "gemini",
        "google": "gemini",
        "custom": "custom",
        "openai-compatible": "custom",
    }
    found = aliases.get(text)
    if not found:
        raise ValueError("Choose Claude, OpenAI, Grok, Gemini, or a custom endpoint.")
    return found


def key_field(provider: str) -> str:
    return KEY_FIELDS[normalize_provider(provider)]


def resolve_model(provider: str, saved: str | None) -> str:
    chosen = normalize_provider(provider)
    model = (saved or "").strip()
    if not model:
        return DEFAULT_MODELS[chosen]
    if chosen != "custom":
        for other, default in DEFAULT_MODELS.items():
            if other != chosen and default and model.lower() == default.lower():
                return DEFAULT_MODELS[chosen]
    return model


def resolve_base_url(provider: str, saved: str | None) -> str:
    chosen = normalize_provider(provider)
    if chosen != "custom":
        return DEFAULT_BASES[chosen]
    return (saved or "").strip()


def mask_status(stored: str) -> dict[str, Any]:
    hint = preview_key(stored) if stored else ""
    return {
        "configured": bool((stored or "").strip()),
        "hint": hint,
    }


def public_settings(user: Mapping[str, Any]) -> dict[str, Any]:
    providers = {}
    for provider, field in KEY_FIELDS.items():
        stored = str(user.get(field) or "")
        providers[provider] = {
            "id": provider,
            "label": PROVIDER_LABELS[provider],
            "default_model": DEFAULT_MODELS[provider],
            **mask_status(stored),
        }
    chosen = str(user.get("byo_ai_provider") or "").strip().lower()
    if chosen not in PROVIDERS:
        chosen = ""
    return {
        "product": "Heirloom Unbound",
        "opted_in": bool(user.get("byo_ai_opt_in")),
        "provider": chosen,
        "model": str(user.get("byo_ai_model") or (DEFAULT_MODELS.get(chosen) if chosen else "")),
        "base_url": str(user.get("byo_ai_base_url") or ""),
        "providers": providers,
        "local_default": True,
    }


def plan(opted_in: bool, confirmed: bool, configured: bool) -> dict[str, Any]:
    if not opted_in:
        return {
            "opted_in": False,
            "confirmed": False,
            "configured": configured,
            "may_leave_local_twin": False,
            "twin_lead": "Bring Your Own AI stays off until you opt in. Your Twin remains local.",
            "confirm_prompt": CONFIRM_PROMPT,
        }
    if not configured:
        return {
            "opted_in": True,
            "confirmed": False,
            "configured": False,
            "may_leave_local_twin": False,
            "twin_lead": "Add a provider key in Settings before I can ask another AI. Nothing left this local Twin.",
            "confirm_prompt": CONFIRM_PROMPT,
        }
    if not confirmed:
        return {
            "opted_in": True,
            "confirmed": False,
            "configured": True,
            "may_leave_local_twin": False,
            "twin_lead": "Bring Your Own AI is opted in, but I will not send any context until you confirm this turn.",
            "confirm_prompt": CONFIRM_PROMPT,
        }
    return {
        "opted_in": True,
        "confirmed": True,
        "configured": True,
        "may_leave_local_twin": True,
        "twin_lead": "You confirmed. I can ask your chosen AI for this one turn. The Twin stays the voice of Heirloom Unbound.",
        "confirm_prompt": "Confirmed for this turn only.",
    }


def may_leave_local_twin(opted_in: bool, confirmed: bool, configured: bool = True) -> bool:
    return bool(opted_in and confirmed and configured)


def format_request(
    provider: str,
    prompt: str,
    *,
    model: str = "",
    base_url: str = "",
    api_key: str = "",
) -> dict[str, Any]:
    """Build the outbound HTTP request. The key is used, never returned."""
    chosen = normalize_provider(provider)
    text = (prompt or "").strip()
    if not text:
        raise ValueError("Ask a question before sending.")
    key = (api_key or "").strip()
    if not key:
        raise ValueError("That provider key is missing.")
    model_name = resolve_model(chosen, model)
    if chosen == "custom" and not model_name:
        raise ValueError("Name the custom model.")
    root = resolve_base_url(chosen, base_url)
    if chosen == "custom" and not root:
        raise ValueError("Add the custom endpoint URL.")
    if chosen == "anthropic":
        url = urljoin(root.rstrip("/") + "/", "v1/messages")
        headers = {
            "x-api-key": key,
            "anthropic-version": "2023-06-01",
            "content-type": "application/json",
        }
        body = {
            "model": model_name,
            "max_tokens": 1024,
            "messages": [{"role": "user", "content": text}],
        }
    elif chosen == "gemini":
        url = f"{root.rstrip('/')}/models/{model_name}:generateContent"
        headers = {"content-type": "application/json", "x-goog-api-key": key}
        body = {"contents": [{"role": "user", "parts": [{"text": text}]}]}
    else:
        url = root.rstrip("/") + "/chat/completions"
        headers = {"authorization": f"Bearer {key}", "content-type": "application/json"}
        body = {
            "model": model_name,
            "messages": [{"role": "user", "content": text}],
        }
    return {
        "provider": chosen,
        "url": url,
        "headers": headers,
        "body": body,
        "model": model_name,
    }


def extract_reply(provider: str, payload: Mapping[str, Any]) -> str:
    chosen = normalize_provider(provider)
    if chosen == "anthropic":
        blocks = payload.get("content") or []
        parts = [str(item.get("text") or "") for item in blocks if isinstance(item, Mapping)]
        return "\n".join(part for part in parts if part).strip()
    if chosen == "gemini":
        candidates = payload.get("candidates") or []
        if not candidates:
            return ""
        content = (candidates[0] or {}).get("content") or {}
        parts = content.get("parts") or []
        texts = [str(item.get("text") or "") for item in parts if isinstance(item, Mapping)]
        return "\n".join(part for part in texts if part).strip()
    choices = payload.get("choices") or []
    if not choices:
        return ""
    message = (choices[0] or {}).get("message") or {}
    return str(message.get("content") or "").strip()


def redact_error(text: str, api_key: str) -> str:
    return scrub(text or "", api_key)


async def ask_provider(
    provider: str,
    prompt: str,
    *,
    api_key: str,
    model: str = "",
    base_url: str = "",
    poster: Optional[Poster] = None,
    timeout: float = 45.0,
) -> dict[str, Any]:
    request = format_request(provider, prompt, model=model, base_url=base_url, api_key=api_key)
    send = poster or _default_poster
    try:
        payload = await send(request["url"], request["headers"], request["body"], timeout)
    except Exception as exc:  # noqa: BLE001
        detail = redact_error(str(exc) or type(exc).__name__, api_key)
        return {"ok": False, "reply": "", "detail": detail or "The other AI did not answer.", "provider": request["provider"]}
    reply = extract_reply(request["provider"], payload if isinstance(payload, Mapping) else {})
    if not reply:
        return {
            "ok": False,
            "reply": "",
            "detail": "The other AI returned an empty reply.",
            "provider": request["provider"],
        }
    return {"ok": True, "reply": reply, "detail": "", "provider": request["provider"], "model": request["model"]}


async def _default_poster(
    url: str,
    headers: Mapping[str, str],
    body: Mapping[str, Any],
    timeout: float,
) -> Mapping[str, Any]:
    async with httpx.AsyncClient(timeout=timeout) as client:
        response = await client.post(url, headers=dict(headers), json=dict(body))
    if response.status_code >= 400:
        raise RuntimeError(f"Provider HTTP {response.status_code}")
    data = response.json()
    if not isinstance(data, dict):
        raise RuntimeError("Provider returned a non-object reply")
    return data


def read_user_key(user: Mapping[str, Any], provider: str) -> str:
    stored = str(user.get(key_field(provider)) or "")
    if not stored:
        return ""
    return read_key(stored)
