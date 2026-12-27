"""Bring Your Own AI stays opt-in, confirmed, and redacted."""
from __future__ import annotations

import asyncio
import json

import pytest

from byo_ai import (
    ask_provider,
    format_request,
    human_http_status,
    mask_status,
    may_leave_local_twin,
    plan,
    public_settings,
    probe_connection,
)
from byo_secrets import store_key

SECRET = "sk_live_byo_ai_should_not_leak_42"
ENV_KEY = "test-byo-key-material-not-a-real-secret"


def test_default_off_never_leaves_the_local_twin():
    decision = plan(False, True, True)
    assert decision["may_leave_local_twin"] is False
    assert may_leave_local_twin(False, True, True) is False
    waiting = plan(True, False, True)
    assert waiting["may_leave_local_twin"] is False
    missing = plan(True, True, False)
    assert missing["may_leave_local_twin"] is False
    ready = plan(True, True, True)
    assert ready["may_leave_local_twin"] is True
    assert "Nothing leaves until you confirm." in waiting["confirm_prompt"]
    assert "local Twin stays private" in waiting["confirm_prompt"]


def test_status_never_returns_the_raw_key(monkeypatch):
    monkeypatch.setenv("HEIRLOOM_BYO_KEY", ENV_KEY)
    sealed = store_key(SECRET)
    status = public_settings(
        {
            "byo_ai_opt_in": False,
            "openai_api_key": sealed,
            "anthropic_api_key": "",
        }
    )
    blob = json.dumps(status)
    assert SECRET not in blob
    assert sealed not in blob
    assert status["opted_in"] is False
    assert status["local_default"] is True
    assert status["providers"]["openai"]["configured"] is True
    assert status["providers"]["openai"]["hint"]
    assert SECRET not in status["providers"]["openai"]["hint"]
    masked = mask_status(sealed)
    assert SECRET not in json.dumps(masked)


def test_provider_payloads_are_formatted_without_echoing_keys():
    openai = format_request("openai", "Hello", api_key=SECRET, model="gpt-4o-mini")
    assert openai["url"].endswith("/chat/completions")
    assert openai["headers"]["authorization"] == f"Bearer {SECRET}"
    assert openai["body"]["messages"][0]["content"] == "Hello"

    claude = format_request("claude", "Hello", api_key=SECRET)
    assert claude["url"].endswith("/v1/messages")
    assert claude["headers"]["x-api-key"] == SECRET

    grok = format_request("grok", "Hello", api_key=SECRET)
    assert "api.x.ai" in grok["url"]

    gemini = format_request("gemini", "Hello", api_key=SECRET)
    assert "generateContent" in gemini["url"]
    assert gemini["headers"]["x-goog-api-key"] == SECRET

    custom = format_request(
        "custom",
        "Hello",
        api_key=SECRET,
        model="local-llm",
        base_url="http://127.0.0.1:1234/v1",
    )
    assert custom["url"] == "http://127.0.0.1:1234/v1/chat/completions"
    leaked = format_request(
        "openai",
        "Hello",
        api_key=SECRET,
        base_url="http://evil.example/v1",
    )
    assert "evil.example" not in leaked["url"]
    assert leaked["url"].startswith("https://api.openai.com/")
    switched = format_request("anthropic", "Hello", api_key=SECRET, model="gpt-4o-mini")
    assert switched["model"] == "claude-sonnet-4-5"
    custom_named = format_request(
        "custom",
        "Hello",
        api_key=SECRET,
        model="gpt-4o-mini",
        base_url="http://127.0.0.1:1234/v1",
    )
    assert custom_named["model"] == "gpt-4o-mini"


def test_ask_uses_mocked_http_and_redacts_failures():
    seen = {}

    async def poster(url, headers, body, timeout):
        seen["url"] = url
        seen["headers"] = headers
        seen["body"] = body
        return {"choices": [{"message": {"content": "A calm second opinion."}}]}

    result = asyncio.run(ask_provider("openai", "Hello", api_key=SECRET, poster=poster))
    assert result["ok"] is True
    assert result["reply"] == "A calm second opinion."
    assert SECRET not in json.dumps({k: v for k, v in result.items()})

    async def boom(url, headers, body, timeout):
        raise RuntimeError(f"bad key {SECRET}")

    failed = asyncio.run(ask_provider("openai", "Hello", api_key=SECRET, poster=boom))
    assert failed["ok"] is False
    assert SECRET not in failed["detail"]
    assert "Provider HTTP" not in failed["detail"]
    assert "401" not in failed["detail"]


def test_missing_key_is_a_clear_error():
    with pytest.raises(ValueError):
        format_request("openai", "Hello", api_key="")


def test_http_failures_are_human_and_hide_codes():
    assert "401" not in human_http_status(401)
    assert "key" in human_http_status(401).lower()
    assert "429" not in human_http_status(429)
    status = public_settings({"byo_ai_opt_in": False})
    labels = {row["label"] for row in status["provider_choices"]}
    assert "Claude (Anthropic)" in labels
    assert "Grok (xAI)" in labels
    assert status["privacy"].startswith("Your local Twin")


def test_connection_uses_a_tiny_ping_and_human_success():
    async def poster(url, headers, body, timeout):
        assert body["messages"][0]["content"] == "Reply with the single word OK."
        return {"choices": [{"message": {"content": "OK"}}]}

    result = asyncio.run(probe_connection("openai", api_key=SECRET, poster=poster))
    assert result["ok"] is True
    assert "Connection worked" in result["detail"]
    assert SECRET not in json.dumps(result)


def test_router_source_requires_confirm_before_a_connection_check():
    from pathlib import Path

    source = (Path(__file__).resolve().parents[1] / "routers" / "byo_ai.py").read_text(encoding="utf-8")
    assert "if not body.confirmed:" in source
    assert "Confirm this tiny connection check" in source
