"""Optional Grok Bot and Cursor bridges for Heirloom Unbound.

Both stay off until the owner opts in. Context never leaves the local Twin
without explicit confirmation.
"""
from __future__ import annotations

import os
from pathlib import Path
from typing import Any, Callable, Iterable

CURSOR_DOWNLOAD_URL = "https://cursor.com/download"


def cursor_candidate_paths() -> list[str]:
    home = Path.home()
    local = os.environ.get("LOCALAPPDATA") or str(home / "AppData" / "Local")
    program_files = os.environ.get("PROGRAMFILES") or r"C:\Program Files"
    return [
        str(Path(local) / "Programs" / "cursor" / "Cursor.exe"),
        str(Path(program_files) / "Cursor" / "Cursor.exe"),
        "/usr/bin/cursor",
        "/usr/local/bin/cursor",
        str(home / ".local" / "bin" / "cursor"),
    ]


def detect_cursor(
    extra_candidates: Iterable[str] | None = None,
    exists: Callable[[str], bool] | None = None,
) -> dict[str, Any]:
    exists = exists or (lambda path: Path(path).is_file())
    for path in list(cursor_candidate_paths()) + list(extra_candidates or []):
        if path and exists(path):
            return {
                "installed": True,
                "path": path,
                "download_url": CURSOR_DOWNLOAD_URL,
                "detail": "Cursor is installed on this computer.",
            }
    return {
        "installed": False,
        "path": None,
        "download_url": CURSOR_DOWNLOAD_URL,
        "detail": "Cursor is not installed. You can download it from the official Cursor site when you want this workstation tool.",
    }


def grok_bot_plan(opted_in: bool, confirmed: bool) -> dict[str, Any]:
    if not opted_in:
        return {
            "opted_in": False,
            "confirmed": False,
            "may_leave_local_twin": False,
            "twin_lead": "Grok Bot stays off until you opt in. Your Twin remains local.",
        }
    if not confirmed:
        return {
            "opted_in": True,
            "confirmed": False,
            "may_leave_local_twin": False,
            "twin_lead": "Grok Bot is opted in, but I will not send any context until you confirm this turn.",
        }
    return {
        "opted_in": True,
        "confirmed": True,
        "may_leave_local_twin": True,
        "twin_lead": "You confirmed. I can hand this one task to your Grok Bot account. The Twin stays the voice of Heirloom Unbound.",
    }


def may_leave_local_twin(grok_opt_in: bool, user_confirmed_this_turn: bool) -> bool:
    return bool(grok_opt_in and user_confirmed_this_turn)


def build_cursor_brief(goal: str, last_twin_reply: str | None, detect: dict[str, Any]) -> str:
    reply = (last_twin_reply or "").strip() or "(none)"
    cursor_line = (
        f"Installed: {detect.get('path')}"
        if detect.get("installed")
        else f"Not installed. Download: {detect.get('download_url') or CURSOR_DOWNLOAD_URL}"
    )
    return (
        "# Heirloom Unbound · Cursor handoff\n\n"
        "This brief was prepared by the local Twin. Vault text stays on this computer unless the owner copied it here.\n\n"
        "## Goal\n\n"
        f"{(goal or 'Build the app the owner described.').strip()}\n\n"
        "## Last Twin note\n\n"
        f"{reply}\n\n"
        "## Cursor\n\n"
        f"{cursor_line}\n\n"
        "## Rules\n\n"
        "- Local models first.\n"
        "- Do not publish or deploy unless the owner asks.\n"
        "- Keep the product name Heirloom Unbound.\n"
    )


def write_cursor_handoff(
    project_root: str | Path,
    goal: str,
    last_twin_reply: str | None = None,
    detect: dict[str, Any] | None = None,
) -> dict[str, Any]:
    detect = detect or detect_cursor()
    folder = Path(project_root) / "cursor-handoff"
    folder.mkdir(parents=True, exist_ok=True)
    brief = build_cursor_brief(goal, last_twin_reply, detect)
    brief_path = folder / "TASK_BRIEF.md"
    brief_path.write_text(brief, encoding="utf-8")
    lead = (
        "I prepared a Cursor task brief in a project folder. Open that folder in Cursor when you are ready."
        if detect.get("installed")
        else "Cursor is not installed. I still wrote the task brief. Download Cursor from the official site, then open the folder."
    )
    return {
        "ready": True,
        "folder": str(folder),
        "brief_path": str(brief_path),
        "brief": brief,
        "twin_lead": lead,
        "cursor_installed": bool(detect.get("installed")),
        "download_url": detect.get("download_url") or CURSOR_DOWNLOAD_URL,
    }
