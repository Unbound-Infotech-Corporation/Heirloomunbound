"""Cold local-model wait. No sockets and no remote brain."""
from __future__ import annotations

import asyncio
import json

import pytest

from brain_council import (
    COLD_LOAD_SECONDS,
    DRAFT_TIMEOUT,
    HDD_COLD_LOAD_SECONDS,
    PRELOAD_TIMEOUT,
    WARMING_DETAIL,
    clear_answer_meta,
    complete_turn,
    describe_draft_error,
    draft_timeout,
    local_preload_target,
    note_warmup,
    preload_configured_local_model,
    preload_enabled,
    reset_warmup,
)
from brain_route import clear_caches


def _env(monkeypatch) -> None:
    monkeypatch.setenv("HEIRLOOM_BOX", "1")
    monkeypatch.setenv("HEIRLOOM_BRAIN_DISABLE_STORE", "1")
    monkeypatch.setenv("OLLAMA_TWIN_MODEL", "qwen2.5:14b")
    monkeypatch.setenv("HEIRLOOM_BRAIN_STRATEGY", "single")
    monkeypatch.delenv("HEIRLOOM_BRAIN_URL", raising=False)
    monkeypatch.delenv("HEIRLOOM_BRAIN_TOKEN", raising=False)
    monkeypatch.delenv("HEIRLOOM_BRAIN_MODEL", raising=False)
    monkeypatch.delenv("HEIRLOOM_DRAFT_TIMEOUT", raising=False)
    clear_caches()
    clear_answer_meta()
    reset_warmup()


def test_draft_timeout_covers_a_measured_cold_14b_load():
    assert COLD_LOAD_SECONDS >= 56
    assert DRAFT_TIMEOUT >= 90
    assert DRAFT_TIMEOUT > COLD_LOAD_SECONDS
    assert DRAFT_TIMEOUT > HDD_COLD_LOAD_SECONDS
    assert PRELOAD_TIMEOUT >= DRAFT_TIMEOUT
    assert draft_timeout() == DRAFT_TIMEOUT


def test_preload_stays_on_the_local_model_and_skips_a_remote_brain():
    target = local_preload_target(
        box=True,
        remote_url="http://192.168.0.60:11434",
        local_url="http://127.0.0.1:11434",
        local_model="qwen2.5:14b",
    )
    assert target == ("http://127.0.0.1:11434", "qwen2.5:14b")
    assert "192.168.0.60" not in target[0]
    assert local_preload_target(
        box=False,
        remote_url="http://192.168.0.60:11434",
        local_url="http://127.0.0.1:11434",
        local_model="qwen2.5:14b",
    ) is None
    assert describe_draft_error(TimeoutError()) == "the local model is still loading"


def test_preload_toggle_skips_the_network(monkeypatch):
    _env(monkeypatch)
    monkeypatch.setenv("HEIRLOOM_PRELOAD_LOCAL_MODEL", "0")
    assert preload_enabled() is False
    called = {"n": 0}

    async def boom(*args, **kwargs):
        called["n"] += 1
        raise AssertionError("preload must not hit the network when disabled")

    result = asyncio.run(preload_configured_local_model(complete=boom))
    assert result == "skipped"
    assert called["n"] == 0


def test_background_preload_uses_the_local_model(monkeypatch):
    _env(monkeypatch)
    monkeypatch.setenv("HEIRLOOM_PRELOAD_LOCAL_MODEL", "1")
    seen = {}

    async def fake_complete(messages, **kwargs):
        seen.update(kwargs)
        seen["messages"] = messages
        return {"ok": True}

    async def fake_settings():
        class Settings:
            remote_url = "http://192.168.0.60:11434"
            local_url = "http://127.0.0.1:11434"
            local_model = "qwen4:35b-a3b"

        return Settings()

    monkeypatch.setattr("brain_route.current_settings", fake_settings)
    result = asyncio.run(preload_configured_local_model(complete=fake_complete))
    assert result == "loaded"
    assert seen["base_url"] == "http://127.0.0.1:11434"
    assert seen["model"] == "qwen4:35b-a3b"
    assert seen["timeout"] == PRELOAD_TIMEOUT
    assert seen["keep_alive"] == "30m"
    assert "192.168.0.60" not in seen["base_url"]


def test_warm_chat_uses_the_longer_cap_but_returns_immediately(monkeypatch):
    _env(monkeypatch)
    seen = {}

    async def poster(url, body, timeout):
        seen["url"] = url
        seen["timeout"] = timeout
        assert "192.168.0.60" not in url
        assert "SECRET VAULT" not in json.dumps(body)
        return {"model": body["model"], "choices": [{"message": {"content": "Four."}}]}

    async def _run():
        return await complete_turn(
            [{"role": "user", "content": "thanks"}],
            "thanks",
            audience="owner",
            poster=poster,
        )

    outcome = asyncio.run(_run())
    assert outcome.text == "Four."
    assert seen["timeout"] == DRAFT_TIMEOUT
    assert seen["timeout"] > COLD_LOAD_SECONDS
    assert seen["timeout"] > HDD_COLD_LOAD_SECONDS


def test_cold_timeout_is_a_loading_error_not_an_empty_502(monkeypatch):
    _env(monkeypatch)

    async def poster(url, body, timeout):
        assert timeout == DRAFT_TIMEOUT
        raise TimeoutError()

    async def _run():
        await complete_turn(
            [{"role": "user", "content": "thanks"}],
            "thanks",
            audience="owner",
            poster=poster,
        )

    with pytest.raises(RuntimeError) as raised:
        asyncio.run(_run())
    assert "still loading" in str(raised.value)
    assert str(raised.value) != "Local twin (Ollama) failed:"


def test_warming_timeout_reports_warming_up(monkeypatch):
    _env(monkeypatch)
    note_warmup("warming", model="qwen4:35b-a3b", detail=WARMING_DETAIL)
    calls = {"n": 0}

    async def poster(url, body, timeout):
        calls["n"] += 1
        raise TimeoutError()

    async def _run():
        await complete_turn(
            [{"role": "user", "content": "thanks"}],
            "thanks",
            audience="owner",
            poster=poster,
        )

    with pytest.raises(RuntimeError) as raised:
        asyncio.run(_run())
    assert "warming up" in str(raised.value)
    assert calls["n"] == 1
    reset_warmup()
