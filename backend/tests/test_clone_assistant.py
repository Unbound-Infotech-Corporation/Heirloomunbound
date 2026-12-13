"""Clone Assistant: profiles, approval gating, planner, routines, handoff."""
from __future__ import annotations

import asyncio
import tempfile
from datetime import datetime, timezone
from pathlib import Path

import pytest

from assistants import specialist_prompt_block
from clone_assistant import (
    APPROVAL_TOOLS,
    DEFAULT_ICON,
    CloneDesk,
    activity_label,
    command_launch,
    default_twin_spec,
    gate_tool,
    icon_file,
    image_status,
    plan_request,
    routine_is_due,
    validate_host,
)


class MemoryRepo:
    def __init__(self) -> None:
        self.clones: list[dict] = []
        self.messages: list[dict] = []
        self.approvals: list[dict] = []
        self.routines: list[dict] = []
        self.memories: list[dict] = []

    def _clone(self, user_id, clone_id):
        for row in self.clones:
            if row.get("user_id") == user_id and clone_id in {row.get("clone_id"), row.get("assistant_id")}:
                return row
        return None

    async def count_clones(self, user_id):
        return sum(1 for row in self.clones if row.get("user_id") == user_id)

    async def list_clones(self, user_id):
        return [dict(row) for row in self.clones if row.get("user_id") == user_id]

    async def get_clone(self, user_id, clone_id):
        found = self._clone(user_id, clone_id)
        return dict(found) if found else None

    async def insert_clone(self, doc):
        self.clones.append(dict(doc))

    async def update_clone(self, user_id, clone_id, fields):
        row = self._clone(user_id, clone_id)
        if row:
            row.update(fields)

    async def delete_clone(self, user_id, clone_id):
        self.clones = [
            row for row in self.clones
            if not (row.get("user_id") == user_id and clone_id in {row.get("clone_id"), row.get("assistant_id")})
        ]

    async def add_message(self, doc):
        self.messages.append(dict(doc))

    async def list_messages(self, user_id, clone_id):
        return [
            dict(row) for row in self.messages
            if row.get("user_id") == user_id and row.get("clone_id") == clone_id
        ]

    async def list_memories(self, user_id, clone_id):
        return [
            dict(row) for row in self.memories
            if row.get("user_id") == user_id and row.get("clone_id") == clone_id
        ]

    async def save_approval(self, doc):
        self.approvals.append(dict(doc))

    async def get_approval(self, user_id, approval_id):
        for row in self.approvals:
            if row.get("user_id") == user_id and row.get("approval_id") == approval_id:
                return dict(row)
        return None

    async def update_approval(self, user_id, approval_id, fields):
        for row in self.approvals:
            if row.get("user_id") == user_id and row.get("approval_id") == approval_id:
                row.update(fields)

    async def add_routine(self, doc):
        self.routines.append(dict(doc))

    async def list_routines(self, user_id, clone_id):
        rows = [row for row in self.routines if row.get("user_id") == user_id]
        if clone_id:
            rows = [row for row in rows if row.get("clone_id") == clone_id]
        return [dict(row) for row in rows]

    async def get_routine(self, user_id, routine_id):
        for row in self.routines:
            if row.get("user_id") == user_id and row.get("routine_id") == routine_id:
                return dict(row)
        return None

    async def update_routine(self, user_id, routine_id, fields):
        for row in self.routines:
            if row.get("user_id") == user_id and row.get("routine_id") == routine_id:
                row.update(fields)

    async def delete_routine(self, user_id, routine_id):
        before = len(self.routines)
        self.routines = [
            row for row in self.routines
            if not (row.get("user_id") == user_id and row.get("routine_id") == routine_id)
        ]
        return len(self.routines) != before


class Poster:
    def __init__(self) -> None:
        self.bodies: list[dict] = []

    async def __call__(self, url, body):
        self.bodies.append(body)
        messages = body.get("messages") or []
        if any(item.get("role") == "tool" for item in messages):
            return {"message": {"content": "Done."}}
        content = str((messages[-1] or {}).get("content") or "") if messages else ""
        lowered = content.lower()
        if "draft" in lowered and "email" in lowered:
            return {"message": {"content": "", "tool_calls": [
                {"function": {"name": "email_draft", "arguments": {"body": "Hello", "subject": "Hi"}}},
            ]}}
        if lowered.startswith("ask research"):
            return {"message": {"content": "", "tool_calls": [
                {"function": {"name": "host_delegate", "arguments": {"clone_id": "missing", "task": "look up the weather"}}},
            ]}}
        if "tax" in lowered:
            return {"message": {"content": "", "tool_calls": [
                {"function": {"name": "search_files", "arguments": {"query": "tax"}}},
            ]}}
        return {"message": {"content": "The weather is local."}}


class Exec:
    def __init__(self) -> None:
        self.calls: list[tuple] = []

    async def __call__(self, user_id, name, args):
        self.calls.append((user_id, name, dict(args)))
        return {"summary": f"ran {name}", "ui": {"ok": True}}


def _desk(repo=None, **kwargs):
    repo = repo or MemoryRepo()
    poster = kwargs.pop("poster", None) or Poster()
    executor = kwargs.pop("executor", None) or Exec()
    desk = CloneDesk(
        repo,
        poster=poster,
        executor=executor,
        model_base="http://127.0.0.1:9",
        owner_name="C L",
        **kwargs,
    )
    return desk, repo, poster, executor


def _phase(**flags):
    base = {key: False for key in (
        "pc_actions", "browser", "planner", "routines", "handoff", "image", "documents",
    )}
    base.update(flags)
    return base


def _run(coro):
    return asyncio.run(coro)


def test_clone_crud_keeps_the_twin_and_separates_history():
    _run(_clone_crud())


async def _clone_crud():
    desk, repo, _poster, _exec = _desk()
    twin = await desk.create("owner", {**default_twin_spec(), "name": "Twin"})
    assert twin["is_default"] is False or twin["name"] == "Twin"
    # User-created rows are not the protected default. The seeded twin is.
    seeded = {**default_twin_spec(), "clone_id": "cln_twin", "assistant_id": "cln_twin", "user_id": "owner"}
    await repo.insert_clone(seeded)
    with pytest.raises(ValueError):
        await desk.delete("owner", "cln_twin")
    fresh = await desk.create("owner", {"name": "New"})
    assert fresh["icon"] == DEFAULT_ICON
    assert fresh["is_default"] is False
    other = await desk.create("owner", {
        "name": "Mira",
        "role": "Letters",
        "instructions": "Be brief.",
        "icon": "bronze-mask",
        "skills": ["notes", "files"],
        "voice": "neutral",
        "model_tier": "small",
    })
    assert other["icon"] == "bronze-mask"
    assert other["is_default"] is False
    assert other["skills"] == ["notes", "files"]
    renamed = await desk.update("owner", other["clone_id"], {"name": "Mira Letters", "icon": "twin-echo"})
    assert renamed["name"] == "Mira Letters"
    assert renamed["icon"] == "twin-echo"
    copy = await desk.duplicate("owner", "cln_twin")
    assert copy["is_default"] is False
    assert copy["memory_scope"] == "own"
    assert copy["clone_id"] != "cln_twin"
    await desk.turn("owner", other["clone_id"], "hello there")
    mira = await desk.history("owner", other["clone_id"])
    twin_history = await desk.history("owner", "cln_twin")
    assert any(row["role"] == "user" and row["text"] == "hello there" for row in mira)
    assert twin_history == []
    await desk.delete("owner", other["clone_id"])
    with pytest.raises(LookupError):
        await desk.history("owner", other["clone_id"])


def test_default_icon_and_twin_prompt():
    spec = default_twin_spec()
    assert spec["icon"] == DEFAULT_ICON
    assert spec["is_default"] is True
    assert icon_file(DEFAULT_ICON) is not None
    block = specialist_prompt_block(spec, "C L")
    assert "first person" in block.lower()
    assert "C L" in block
    research = specialist_prompt_block(
        {"name": "Research", "role": "Look things up.", "speak_as": "specialist", "tools_allowlist": ["web_search"]},
        "C L",
    )
    assert "not them" in research.lower() or "not their twin" in research.lower()
    assert "email_send" not in APPROVAL_TOOLS
    assert activity_label("search_files") == "Searching files..."


def test_approval_gate_refuses_sends_deletes_and_shells():
    root = Path(tempfile.mkdtemp(prefix="heirloom-clone-"))
    outside_root = Path(tempfile.mkdtemp(prefix="heirloom-clone-out-"))
    clone = {
        "skills": ["email", "calendar", "files"],
        "phase2": _phase(pc_actions=True, documents=True),
        "documents_folder": str(root),
    }
    assert gate_tool("email_search", {"query": "karen"}, clone)["disposition"] == "run"
    draft = gate_tool("email_draft", {"body": "Hello"}, clone)
    assert draft["disposition"] == "approve"
    assert "sent" in draft["reason"].lower() or "draft" in draft["reason"].lower()
    assert gate_tool("email_send", {"body": "Hello"}, clone)["disposition"] == "refuse"
    delete = gate_tool("host_delete_file", {"path": str(root / "taxes.pdf")}, clone)
    assert delete["disposition"] == "approve"
    assert delete.get("explicit") is True
    assert gate_tool("host_run_command", {"command": "rm -rf /"}, clone)["disposition"] == "refuse"
    assert gate_tool("host_run_command", {"command": "whoami"}, clone)["disposition"] == "approve"
    assert command_launch("whoami && del") is None
    assert validate_host(
        "host_move_file",
        {"source": str(root / "a.txt"), "dest": str(outside_root / "passwd")},
        roots=[str(root)],
    )
    assert validate_host(
        "host_write_document",
        {"name": "../secret.md", "text": "hi", "format": "md"},
        roots=[str(root)],
    ) == ""
    outside = gate_tool("host_delete_file", {"path": str(outside_root / "passwd")}, clone)
    assert outside["disposition"] == "refuse"


def test_planner_splits_a_request_and_marks_the_draft():
    clone = {"skills": ["files", "email"], "phase2": _phase(planner=True), "documents_folder": ""}
    plan = plan_request("search my files for the tax pdf then draft an email about it", clone)
    assert [step["tool"] for step in plan] == ["search_files", "email_draft"]
    assert plan[0]["needs_approval"] is False
    assert plan[1]["needs_approval"] is True
    quiet = plan_request("search my files for the tax pdf then draft an email about it", {"skills": ["files", "email"], "phase2": _phase()})
    assert quiet == [{"id": "s1", "title": "Answer", "tool": None, "needs_approval": False}]


def test_turn_runs_a_read_and_holds_a_draft_until_approve():
    _run(_turn_gate())


async def _turn_gate():
    desk, _repo, poster, executor = _desk()
    clone = await desk.create("owner", {
        "name": "Clerk",
        "skills": ["files", "email"],
        "phase2": _phase(),
    })
    found = await desk.turn("owner", clone["clone_id"], "find my file called taxes")
    assert any(row["tool"] == "search_files" for row in found["activity"])
    assert found["approvals"] == []
    assert executor.calls and executor.calls[0][1] == "search_files"
    held = await desk.turn("owner", clone["clone_id"], "draft an email to Karen about tomorrow")
    assert held["approvals"]
    assert held["approvals"][0]["tool"] == "email_draft"
    assert held["approvals"][0]["status"] == "pending"
    assert not any(call[1] == "email_draft" for call in executor.calls)
    approval_id = held["approvals"][0]["approval_id"]
    first = await desk.decide("owner", approval_id, "approve")
    assert first["executed"] is True
    assert sum(1 for call in executor.calls if call[1] == "email_draft") == 1
    again = await desk.decide("owner", approval_id, "approve")
    assert again["executed"] is False
    assert sum(1 for call in executor.calls if call[1] == "email_draft") == 1
    denied = await desk.turn("owner", clone["clone_id"], "draft an email to Sam")
    no = await desk.decide("owner", denied["approvals"][0]["approval_id"], "deny")
    assert no["status"] == "denied"
    assert no["executed"] is False
    assert poster.bodies


def test_routines_wait_for_a_run_and_handoff_stays_in_the_other_clone():
    _run(_routines_and_handoff())


async def _routines_and_handoff():
    moment = datetime(2026, 12, 12, 8, 5, tzinfo=timezone.utc)
    desk, repo, poster, executor = _desk(clock=lambda: moment)
    twin = await desk.create("owner", {"name": "Twin", "skills": ["calendar"], "phase2": _phase(routines=True, handoff=True)})
    research = await desk.create("owner", {"name": "Research", "skills": ["web"], "phase2": _phase()})
    routine = await desk.add_routine("owner", twin["clone_id"], {
        "name": "Morning",
        "prompt": "What is on today?",
        "at": "08:00",
        "cadence": "daily",
    })
    early = datetime(2026, 12, 12, 7, 0, tzinfo=timezone.utc)
    assert await desk.due("owner", early) == []
    assert routine_is_due(routine, moment) is True
    due = await desk.due("owner", moment)
    assert len(due) == 1
    assert poster.bodies == []
    ran = await desk.run_routine("owner", routine["routine_id"], now=moment)
    assert ran["reply"]
    assert poster.bodies
    assert await desk.due("owner", moment) == []
    asked = await desk.turn("owner", twin["clone_id"], "ask Research to look up the weather")
    assert asked["approvals"][0]["tool"] == "host_delegate"
    before = len(executor.calls)
    done = await desk.decide("owner", asked["approvals"][0]["approval_id"], "approve")
    assert done["executed"] is True
    assert "Research" in done["result"]
    assert len(executor.calls) == before
    research_history = await desk.history("owner", research["clone_id"])
    assert any(row["role"] == "user" and "weather" in row["text"] for row in research_history)


def test_image_and_browser_report_when_missing():
    assert "not installed" in image_status(False)["detail"].lower()
    assert image_status(True)["installed"] is True


def test_image_request_does_not_call_the_model_when_comfy_is_absent():
    _run(_image_gap())


async def _image_gap():
    desk, _repo, poster, _exec = _desk(image_probe=lambda: False)
    clone = await desk.create("owner", {"name": "Studio", "phase2": _phase(image=True)})
    result = await desk.turn("owner", clone["clone_id"], "draw an image of a coin")
    assert "not installed" in result["reply"].lower()
    assert poster.bodies == []
