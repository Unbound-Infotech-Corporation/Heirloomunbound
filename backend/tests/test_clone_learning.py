"""Knowledge gaps, nightly learning, spend caps, and the privacy guard."""
from __future__ import annotations

import asyncio
import json
from datetime import datetime, timezone

import pytest
from cryptography.fernet import Fernet

from clone_assistant import own_memory_block
from clone_learning import (
    CATALOG,
    LearningDesk,
    budget_block,
    detect_gap,
    estimate_cents,
    export_history,
    http_provider_sync,
    is_personal,
    learning_due,
    merge_settings,
    prepare_outbound,
    public_settings,
)

PRIVATE = "Canterbury password is bluebird-north"
SECRET = "sk-live-secret-value-should-not-leak"
WHEN = datetime(2026, 12, 13, 15, 0, tzinfo=timezone.utc)


class Repo:
    def __init__(self) -> None:
        self.settings: dict | None = None
        self.messages: list[dict] = []
        self.gaps: list[dict] = []
        self.memories: list[dict] = []
        self.audits: list[dict] = []
        self.spend: list[dict] = []
        self.digests: list[dict] = []
        self.proposals: list[dict] = []
        self.clones: list[dict] = []

    async def get_settings(self, user_id):
        if self.settings and self.settings.get("user_id") == user_id:
            return dict(self.settings)
        return None

    async def save_settings(self, doc):
        self.settings = dict(doc)

    async def add_message(self, doc):
        self.messages.append(dict(doc))

    async def list_messages(self, user_id, clone_id):
        rows = [row for row in self.messages if row.get("user_id") == user_id]
        if clone_id:
            rows = [row for row in rows if row.get("clone_id") == clone_id]
        return [dict(row) for row in rows]

    async def delete_messages(self, user_id, ids):
        self.messages = [
            row for row in self.messages
            if not (row.get("user_id") == user_id and row.get("message_id") in ids)
        ]

    async def add_gap(self, doc):
        self.gaps.append(dict(doc))

    async def list_gaps(self, user_id, clone_id):
        rows = [row for row in self.gaps if row.get("user_id") == user_id]
        if clone_id:
            rows = [row for row in rows if row.get("clone_id") == clone_id]
        return rows

    async def save_gap(self, doc):
        for index, row in enumerate(self.gaps):
            if row.get("gap_id") == doc.get("gap_id"):
                self.gaps[index] = dict(doc)
                return
        self.gaps.append(dict(doc))

    async def add_memory(self, doc):
        self.memories.append(dict(doc))

    async def list_memories(self, user_id, clone_id):
        rows = [row for row in self.memories if row.get("user_id") == user_id]
        if clone_id:
            rows = [row for row in rows if row.get("clone_id") == clone_id]
        return [dict(row) for row in rows]

    async def save_memory(self, doc):
        for index, row in enumerate(self.memories):
            if row.get("memory_id") == doc.get("memory_id"):
                self.memories[index] = dict(doc)
                return

    async def add_audit(self, doc):
        self.audits.append(dict(doc))

    async def list_audit(self, user_id):
        return [dict(row) for row in self.audits if row.get("user_id") == user_id]

    async def add_spend(self, doc):
        self.spend.append(dict(doc))

    async def list_spend(self, user_id):
        return [dict(row) for row in self.spend if row.get("user_id") == user_id]

    async def add_digest(self, doc):
        self.digests.append(dict(doc))

    async def latest_digest(self, user_id):
        rows = [row for row in self.digests if row.get("user_id") == user_id]
        return dict(rows[-1]) if rows else None

    async def add_proposal(self, doc):
        self.proposals.append(dict(doc))

    async def list_proposals(self, user_id):
        return [dict(row) for row in self.proposals if row.get("user_id") == user_id]

    async def save_proposal(self, doc):
        for index, row in enumerate(self.proposals):
            if row.get("proposal_id") == doc.get("proposal_id"):
                self.proposals[index] = dict(doc)
                return

    async def list_clones(self, user_id):
        return [dict(row) for row in self.clones if row.get("user_id") == user_id]

    async def update_clone(self, user_id, clone_id, fields):
        for row in self.clones:
            if row.get("user_id") == user_id and clone_id in {row.get("clone_id"), row.get("assistant_id")}:
                row.update(fields)


def _run(coro):
    return asyncio.run(coro)


def test_gap_detection_catches_uncertainty_grounding_and_a_correction():
    unsure = detect_gap("What is the capital of France?", "I don't know.", grounding=0.1)
    assert "uncertain_reply" in unsure
    assert "low_grounding" in unsure
    rated = detect_gap("Where is the library?", "It is on Oak Street. [confidence: 0.2]", grounding=0.9)
    assert rated == ["self_rating"]
    assert detect_gap("hello", "The weather is local.", grounding=0.8) == []
    assert "thumbs_down" in detect_gap("Where is the library?", "On Oak Street.", signal="down")
    assert "correction" in detect_gap("No, that's wrong", "On Oak Street.")
    assert is_personal("What is my heir's phone number?")
    assert not is_personal("What is the capital of France?")


def test_outside_providers_are_off_until_the_owner_opts_in():
    view = public_settings(None)
    assert view["retention"] == "forever"
    assert view["autonomy"] == "ask"
    assert view["quiet_hour"] == 3
    by_id = {row["id"]: row for row in view["providers"]}
    assert [item.id for item in CATALOG] == list(by_id)
    assert by_id["ollama"]["enabled"] is True
    assert by_id["ollama"]["kind"] == "local"
    for row in view["providers"]:
        if row["kind"] != "local":
            assert row["enabled"] is False
            assert row["has_key"] is False
    blob = json.dumps(view)
    assert "api_key" not in blob
    assert "sk-" not in blob


def test_redaction_blocks_private_memories_and_strips_pii():
    outbound = prepare_outbound(
        "What is the population of Paris?",
        [PRIVATE],
        ["Paris is in France. Write ada@example.com.", PRIVATE],
    )
    assert outbound.blocked is False
    assert PRIVATE not in outbound.text
    assert "ada@example.com" not in outbound.text
    assert "[email]" in outbound.text
    assert "Paris is in France." in outbound.text
    assert "email" in outbound.redactions
    leaked = prepare_outbound("Mail ada@example.com about the library", [PRIVATE])
    assert leaked.blocked is True
    assert leaked.text == ""
    personal = prepare_outbound("What is my heir's phone number?", [PRIVATE])
    assert personal.blocked is True
    assert personal.reason == "personal"
    assert personal.text == ""
    assert PRIVATE not in personal.text


def test_budget_cap_blocks_a_paid_call():
    settings = merge_settings(None)
    settings["providers"]["openai"]["daily_cents"] = 0
    now = WHEN
    reason = budget_block(settings, [], "openai", estimate_cents("openai", "What is the capital of France?"), now)
    assert reason == "provider_daily"
    settings["providers"]["openai"]["daily_cents"] = 500
    settings["global_daily_cents"] = 0
    assert budget_block(settings, [], "openai", 1, now) == "global_daily"
    assert estimate_cents("ollama", "hello") == 0
    assert budget_block(settings, [], "ollama", 0, now) == ""


def test_quiet_hour_is_once_a_day():
    assert learning_due("", 3, datetime(2026, 12, 13, 2, 0, tzinfo=timezone.utc), "UTC") is False
    assert learning_due("", 3, datetime(2026, 12, 13, 4, 0, tzinfo=timezone.utc), "UTC") is True
    assert learning_due(
        "2026-12-13T04:10:00Z",
        3,
        datetime(2026, 12, 13, 18, 0, tzinfo=timezone.utc),
        "UTC",
    ) is False
    assert learning_due(
        "2026-12-12T04:10:00Z",
        3,
        datetime(2026, 12, 13, 4, 0, tzinfo=timezone.utc),
        "UTC",
    ) is True


def test_history_is_searchable_exportable_and_kept_forever_by_default():
    _run(_history())


async def _history():
    repo = Repo()
    desk = LearningDesk(repo, clock=lambda: WHEN)
    repo.clones.append({"user_id": "owner", "clone_id": "cln_twin", "name": "Twin"})
    await desk.record_input("owner", "cln_twin", "where is the tax file", channel="text")
    await desk.record_input("owner", "cln_twin", "heard on the microphone", channel="mic")
    repo.messages.append({
        "message_id": "msg_old",
        "user_id": "owner",
        "clone_id": "cln_twin",
        "role": "user",
        "channel": "text",
        "text": "ancient note",
        "created_at": "2020-01-01T00:00:00Z",
    })
    found = await desk.search_history("owner", "cln_twin", "tax")
    assert len(found) == 1
    assert found[0]["text"] == "where is the tax file"
    exported = export_history(await desk.search_history("owner", "cln_twin", ""), "text")
    assert "tax file" in exported
    assert "microphone" in exported
    assert "ancient note" in exported
    assert await desk.apply_retention("owner", WHEN) == 0
    await desk.save("owner", {"retention": "7d"})
    visible = await desk.search_history("owner", "cln_twin", "")
    assert all(row["text"] != "ancient note" for row in visible)
    assert await desk.apply_retention("owner", WHEN) == 1
    assert all(row.get("message_id") != "msg_old" for row in repo.messages)


def test_nightly_job_cross_checks_and_keeps_private_text_on_the_box():
    _run(_nightly())


async def _nightly():
    repo = Repo()
    calls: list[tuple[str, str]] = []
    web_calls: list[str] = []

    async def asker(provider_id, prompt):
        calls.append((provider_id, prompt))
        if provider_id != "ollama":
            assert PRIVATE not in prompt
            assert SECRET not in prompt
        if provider_id == "ollama":
            return "I'm not sure."
        if provider_id == "openai":
            return "Paris is the capital of France."
        return ""

    async def web(text):
        web_calls.append(text)
        assert PRIVATE not in text
        return [{"text": "Paris is the capital of France.", "citation": "https://example.com/paris", "source": "web"}]

    async def search(_question, _clone):
        return [{"text": PRIVATE, "citation": "memory:secret", "source": "vault"}]

    desk = LearningDesk(repo, asker=asker, web=web, search=search, clock=lambda: WHEN)
    repo.clones.append({
        "user_id": "owner",
        "clone_id": "cln_twin",
        "name": "Twin",
        "instructions": "",
    })
    await repo.add_memory({
        "memory_id": "mem_secret",
        "user_id": "owner",
        "clone_id": "cln_twin",
        "text": PRIVATE,
        "visibility": "private",
        "status": "active",
    })
    await repo.add_message({
        "message_id": "msg_fact",
        "user_id": "owner",
        "clone_id": "cln_twin",
        "role": "user",
        "text": "I prefer tea in the morning",
        "created_at": "2026-12-13T12:00:00Z",
    })
    await repo.add_message({
        "message_id": "msg_style",
        "user_id": "owner",
        "clone_id": "cln_twin",
        "role": "user",
        "text": "please be more brief",
        "created_at": "2026-12-13T12:05:00Z",
    })
    gap = await desk.observe_turn(
        "owner",
        "cln_twin",
        "What is the capital of France?",
        "I don't know.",
        grounding=0.1,
    )
    assert gap is not None and gap["status"] == "open"

    stored = merge_settings(None)
    stored["user_id"] = "owner"
    stored["autonomy"] = "autonomous"
    stored["providers"]["openai"]["enabled"] = True
    stored["providers"]["openai"]["key"] = "sealed-not-the-secret"
    await repo.save_settings(stored)

    result = await desk.run("owner", force=True, now=WHEN)
    assert result["skipped"] is False
    section = result["digest"]["clones"][0]
    assert "I prefer tea in the morning" in section["facts"]
    assert section["proposals"]
    answered = section["answered"]
    assert answered and "Paris" in answered[0]["answer"]
    assert answered[0]["confidence"] >= 0.7
    assert "https://example.com/paris" in answered[0]["citations"]
    assert "openai" in answered[0]["citations"]
    blob = json.dumps(result) + json.dumps(repo.audits) + json.dumps(calls) + json.dumps(web_calls)
    assert PRIVATE not in blob
    assert SECRET not in blob
    sent = [row["sent"] for row in repo.audits if row.get("sent")]
    assert sent
    assert all(PRIVATE not in item for item in sent)
    learned = [row for row in repo.memories if row.get("kind") == "learned"]
    assert learned and learned[0]["reversible"] is True
    assert learned[0]["provenance"]["gap_id"] == gap["gap_id"]

    # Outside providers stay quiet when they are still off.
    calls.clear()
    web_calls.clear()
    fresh = Repo()
    quiet = LearningDesk(fresh, asker=asker, web=web, search=search, clock=lambda: WHEN)
    fresh.clones.append({"user_id": "owner", "clone_id": "cln_twin", "name": "Twin", "instructions": ""})
    await quiet.observe_turn("owner", "cln_twin", "What is the capital of France?", "I don't know.", grounding=0.2)
    await quiet.run("owner", force=True, now=WHEN)
    assert "openai" not in {item[0] for item in calls}
    assert "ollama" in {item[0] for item in calls}


def test_personal_questions_and_a_spend_cap_do_not_call_out():
    _run(_personal_and_cap())


async def _personal_and_cap():
    repo = Repo()
    calls: list[str] = []
    web_calls: list[str] = []

    async def asker(provider_id, prompt):
        calls.append(provider_id)
        assert PRIVATE not in prompt
        return "I don't know."

    async def web(text):
        web_calls.append(text)
        return [{"text": "Paris is the capital of France.", "citation": "odysseus", "source": "web"}]

    desk = LearningDesk(repo, asker=asker, web=web, search=None, clock=lambda: WHEN)
    repo.clones.append({"user_id": "owner", "clone_id": "cln_twin", "name": "Twin", "instructions": ""})
    stored = merge_settings(None)
    stored["user_id"] = "owner"
    stored["autonomy"] = "autonomous"
    stored["providers"]["openai"]["enabled"] = True
    stored["providers"]["openai"]["key"] = "sealed"
    await repo.save_settings(stored)
    await desk.observe_turn("owner", "cln_twin", "What is my heir's phone number?", "I do not have that.", grounding=0.1)
    personal = await desk.run("owner", force=True, now=WHEN)
    needs = personal["digest"]["clones"][0]["needs_user"]
    assert needs and needs[0]["status"] == "needs_user"
    assert "openai" not in calls
    assert web_calls == []
    assert any(row.get("blocked") and row.get("reason") == "personal" for row in repo.audits)
    assert all(PRIVATE not in (row.get("sent") or "") for row in repo.audits)

    calls.clear()
    repo.gaps.clear()
    repo.audits.clear()
    stored["providers"]["openai"]["daily_cents"] = 0
    await repo.save_settings(stored)
    # Last run was this afternoon, so a second forced run still researches.
    await desk.observe_turn("owner", "cln_twin", "What is the capital of France?", "I don't know.", grounding=0.1)
    capped = await desk.run("owner", force=True, now=WHEN)
    section = capped["digest"]["clones"][0]
    assert "openai" not in calls
    attempts = []
    for gap in repo.gaps:
        attempts.extend(gap.get("attempts") or [])
    assert any(row.get("source") == "openai" and row.get("reason") == "provider_daily" for row in attempts)
    assert section["needs_user"] or section["answered"] == []


def test_api_key_is_sealed_and_a_learned_memory_can_be_reverted(monkeypatch):
    _run(_seal_and_revert(monkeypatch))


async def _seal_and_revert(monkeypatch):
    monkeypatch.setenv("HEIRLOOM_BYO_KEY", Fernet.generate_key().decode())
    repo = Repo()
    desk = LearningDesk(repo, clock=lambda: WHEN)
    view = await desk.save("owner", {
        "providers": [{"id": "openai", "enabled": True, "api_key": SECRET}],
    })
    assert SECRET not in json.dumps(view)
    openai = next(row for row in view["providers"] if row["id"] == "openai")
    assert openai["enabled"] is True
    assert openai["has_key"] is True
    assert "key" not in openai
    stored = await repo.get_settings("owner")
    sealed = stored["providers"]["openai"]["key"]
    assert sealed.startswith("enc:v1:")
    assert SECRET not in sealed
    repo.clones.append({"user_id": "owner", "clone_id": "cln_twin", "name": "Twin", "instructions": "Be warm."})
    await repo.add_message({
        "message_id": "msg_q",
        "user_id": "owner",
        "clone_id": "cln_twin",
        "role": "user",
        "text": "Where is the library?",
        "created_at": "2026-12-13T12:00:00Z",
    })
    await repo.add_message({
        "message_id": "msg_a",
        "user_id": "owner",
        "clone_id": "cln_twin",
        "role": "assistant",
        "text": "On Oak Street.",
        "created_at": "2026-12-13T12:01:00Z",
    })
    await repo.add_message({
        "message_id": "msg_style",
        "user_id": "owner",
        "clone_id": "cln_twin",
        "role": "user",
        "text": "please be more brief",
        "created_at": "2026-12-13T12:02:00Z",
    })
    opened = await desk.feedback("owner", "cln_twin", "msg_a", "down", "No, that's wrong")
    assert opened["gap"]["status"] == "open"
    assert "thumbs_down" in opened["gap"]["reasons"] or "correction" in opened["gap"]["reasons"]
    repo.gaps[0]["answer"] = "It is beside the river."
    repo.gaps[0]["status"] = "needs_user"
    accepted = await desk.accept_gap("owner", repo.gaps[0]["gap_id"])
    assert accepted["status"] == "answered"
    memory = next(row for row in repo.memories if row.get("kind") == "learned")
    assert "river" in own_memory_block(repo.memories)
    reverted = await desk.revert_memory("owner", memory["memory_id"])
    assert reverted["status"] == "reverted"
    assert "river" not in own_memory_block(await repo.list_memories("owner", "cln_twin"))
    proposal = (await desk.run("owner", force=True, now=WHEN))["digest"]["clones"][0]["proposals"]
    assert proposal
    decided = await desk.decide_proposal("owner", proposal[0]["proposal_id"], "approve")
    assert decided["status"] == "approved"
    assert "brief" in repo.clones[0]["instructions"]


def test_provider_http_never_puts_the_key_in_the_url_or_the_log(monkeypatch, caplog):
    secret = SECRET
    captured: dict = {}

    class Resp:
        def __enter__(self):
            return self

        def __exit__(self, *args):
            return False

        def read(self):
            return b'{"choices":[{"message":{"content":"Paris"}}]}'

    def fake(request, timeout=0):
        del timeout
        captured["url"] = request.full_url
        if secret in request.full_url:
            raise AssertionError("key in url")
        if "generativelanguage" in request.full_url:
            gemini = Resp()
            gemini.read = lambda: b'{"candidates":[{"content":{"parts":[{"text":"Paris"}]}}]}'  # type: ignore[method-assign]
            return gemini
        return Resp()

    monkeypatch.setattr("urllib.request.urlopen", fake)
    with caplog.at_level("INFO"):
        assert http_provider_sync("openai", "What is the capital of France?", secret) == "Paris"
        assert http_provider_sync("gemini", "What is the capital of France?", secret) == "Paris"
    assert secret not in captured["url"]
    assert secret not in caplog.text

    def boom(request, timeout=0):
        del request, timeout
        raise RuntimeError(secret)

    monkeypatch.setattr("urllib.request.urlopen", boom)
    with caplog.at_level("ERROR"):
        assert http_provider_sync("openai", "What is the capital of France?", secret) == ""
    assert secret not in caplog.text
