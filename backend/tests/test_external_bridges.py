"""Optional Grok Bot and Cursor bridges stay opt-in."""
from __future__ import annotations

from pathlib import Path

from external_bridges import (
    CURSOR_DOWNLOAD_URL,
    detect_cursor,
    grok_bot_plan,
    may_leave_local_twin,
    write_cursor_handoff,
    write_grok_handoff,
)


def test_grok_bot_never_leaves_without_opt_in_and_confirm():
    off = grok_bot_plan(False, True)
    assert off["may_leave_local_twin"] is False
    waiting = grok_bot_plan(True, False)
    assert waiting["may_leave_local_twin"] is False
    ready = grok_bot_plan(True, True)
    assert ready["may_leave_local_twin"] is True
    assert "free tier" in grok_bot_plan(True, False)["confirm_prompt"].lower()
    assert "Heirloom Unbound" in ready["twin_lead"]
    assert may_leave_local_twin(True, False) is False
    assert may_leave_local_twin(False, True) is False
    assert may_leave_local_twin(True, True) is True


def test_cursor_detect_and_handoff(tmp_path: Path):
    missing = detect_cursor(extra_candidates=["/no/such/cursor"], exists=lambda _path: False)
    assert missing["installed"] is False
    assert missing["download_url"] == CURSOR_DOWNLOAD_URL

    fake = tmp_path / "cursor"
    fake.write_text("x", encoding="utf-8")
    found = detect_cursor(extra_candidates=[str(fake)], exists=lambda path: path == str(fake))
    assert found["installed"] is True
    assert found["path"] == str(fake)

    handoff = write_cursor_handoff(tmp_path, "Build a notes app", "I can help.", detect=found)
    brief = Path(handoff["brief_path"]).read_text(encoding="utf-8")
    assert "Heirloom Unbound" in brief
    assert "Build a notes app" in brief
    assert handoff["cursor_installed"] is True

    grok = write_grok_handoff(tmp_path, "Plan Saturday", "I can help.")
    note = Path(grok["brief_path"]).read_text(encoding="utf-8")
    assert "Heirloom Unbound" in note
    assert "Plan Saturday" in note
    assert grok["home_url"].startswith("https://grok.com")
