"""Clone Assistant window API. Owner only. Local model, local voice, no sends."""
from __future__ import annotations

import os
import re
from pathlib import Path

from fastapi import APIRouter, Depends, HTTPException, Request
from fastapi.responses import FileResponse, Response
from pydantic import BaseModel, Field

from assistants import public_assistant
from clone_assistant import CloneDesk, icon_file
from connectors import connectors_allowed
from deps import db, get_current_user

router = APIRouter(prefix="/clone-assistant", tags=["clone-assistant"])

_UPLOAD = re.compile(r"^[a-f0-9]{16}$")


def _owner_gate(user: dict) -> None:
    if user.get("account_status") == "refunded":
        raise HTTPException(status_code=403, detail="account_inactive")
    if not connectors_allowed(audience=user.get("audience") or "owner", heir_surface=bool(user.get("heir_surface"))):
        raise HTTPException(status_code=403, detail="owner_only")


def _icon_root() -> Path:
    raw = (os.environ.get("HEIRLOOM_CLONE_ICON_DIR") or "").strip()
    path = Path(raw) if raw else Path(os.environ.get("HEIRLOOM_DATA_DIR", "data")) / "clone-icons"
    path.mkdir(parents=True, exist_ok=True)
    return path


class MongoRepo:
    def __init__(self, database) -> None:
        self.db = database

    async def count_clones(self, user_id: str) -> int:
        return await self.db.twin_assistants.count_documents({"user_id": user_id})

    async def list_clones(self, user_id: str) -> list[dict]:
        cursor = self.db.twin_assistants.find({"user_id": user_id}, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=24)

    async def get_clone(self, user_id: str, clone_id: str):
        return await self.db.twin_assistants.find_one(
            {"user_id": user_id, "$or": [{"clone_id": clone_id}, {"assistant_id": clone_id}]},
            {"_id": 0},
        )

    async def insert_clone(self, doc: dict) -> None:
        await self.db.twin_assistants.insert_one(dict(doc))

    async def update_clone(self, user_id: str, clone_id: str, fields: dict) -> None:
        await self.db.twin_assistants.update_one(
            {"user_id": user_id, "$or": [{"clone_id": clone_id}, {"assistant_id": clone_id}]},
            {"$set": fields},
        )

    async def delete_clone(self, user_id: str, clone_id: str) -> None:
        await self.db.twin_assistants.delete_one(
            {"user_id": user_id, "$or": [{"clone_id": clone_id}, {"assistant_id": clone_id}]}
        )

    async def add_message(self, doc: dict) -> None:
        await self.db.clone_messages.insert_one(dict(doc))

    async def list_messages(self, user_id: str, clone_id: str) -> list[dict]:
        cursor = self.db.clone_messages.find(
            {"user_id": user_id, "clone_id": clone_id},
            {"_id": 0},
        ).sort("created_at", 1)
        return await cursor.to_list(length=80)

    async def list_memories(self, user_id: str, clone_id: str) -> list[dict]:
        cursor = self.db.clone_memories.find(
            {"user_id": user_id, "clone_id": clone_id},
            {"_id": 0},
        ).sort("created_at", 1)
        return await cursor.to_list(length=24)

    async def save_approval(self, doc: dict) -> None:
        await self.db.clone_approvals.insert_one(dict(doc))

    async def get_approval(self, user_id: str, approval_id: str):
        return await self.db.clone_approvals.find_one(
            {"user_id": user_id, "approval_id": approval_id},
            {"_id": 0},
        )

    async def update_approval(self, user_id: str, approval_id: str, fields: dict) -> None:
        await self.db.clone_approvals.update_one(
            {"user_id": user_id, "approval_id": approval_id},
            {"$set": fields},
        )

    async def add_routine(self, doc: dict) -> None:
        await self.db.clone_routines.insert_one(dict(doc))

    async def list_routines(self, user_id: str, clone_id: str | None) -> list[dict]:
        query: dict = {"user_id": user_id}
        if clone_id:
            query["clone_id"] = clone_id
        cursor = self.db.clone_routines.find(query, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=40)

    async def get_routine(self, user_id: str, routine_id: str):
        return await self.db.clone_routines.find_one(
            {"user_id": user_id, "routine_id": routine_id},
            {"_id": 0},
        )

    async def update_routine(self, user_id: str, routine_id: str, fields: dict) -> None:
        await self.db.clone_routines.update_one(
            {"user_id": user_id, "routine_id": routine_id},
            {"$set": fields},
        )

    async def delete_routine(self, user_id: str, routine_id: str) -> bool:
        res = await self.db.clone_routines.delete_one({"user_id": user_id, "routine_id": routine_id})
        return res.deleted_count > 0


def _desk(user: dict) -> CloneDesk:
    async def execute(user_id: str, name: str, args: dict) -> dict:
        from twin_tools import execute_tool

        return await execute_tool(name, user_id, args, audience="owner", role="twin")

    async def ground(user_id: str, text: str, clone: dict) -> str:
        from clone_assistant import memory_scope, own_memory_block

        repo = MongoRepo(db)
        cid = clone.get("clone_id") or ""
        rows = await repo.list_memories(user_id, cid)
        learned = own_memory_block([
            row for row in rows
            if row.get("kind") in {"learned", "preference"} and row.get("status") != "reverted"
        ])
        if memory_scope(clone) != "twin":
            return own_memory_block(rows)
        try:
            from routers.memory_loop import grounding_for_turn

            block, _cards = await grounding_for_turn(user_id, text, audience="owner", heir_surface=False)
            base = block or ""
        except Exception:
            base = ""
        return "\n".join(part for part in (base, learned) if part).strip()

    name = (user.get("name") or user.get("display_name") or "").strip()
    return CloneDesk(
        MongoRepo(db),
        executor=execute,
        grounder=ground,
        owner_name=name,
        image_probe=_comfy_installed,
        browser_probe=_playwright_installed,
    )


def _comfy_installed() -> bool:
    import urllib.request

    try:
        with urllib.request.urlopen("http://127.0.0.1:8188/system_stats", timeout=0.4) as response:
            return getattr(response, "status", 0) == 200
    except Exception:
        return False


def _playwright_installed() -> bool:
    try:
        import playwright  # noqa: F401
    except Exception:
        return False
    return True


class TurnBody(BaseModel):
    text: str = Field(..., min_length=1, max_length=4000)
    channel: str = "text"


class DecisionBody(BaseModel):
    decision: str = "approve"


class RoutineBody(BaseModel):
    name: str = "Routine"
    prompt: str = ""
    at: str = "08:00"
    cadence: str = "daily"
    weekday: int = 0


class SpeakBody(BaseModel):
    text: str = Field(..., min_length=1, max_length=500)


def _map(exc: Exception) -> HTTPException:
    if isinstance(exc, LookupError):
        return HTTPException(status_code=404, detail=str(exc))
    if isinstance(exc, ValueError):
        return HTTPException(status_code=400, detail=str(exc))
    return HTTPException(status_code=400, detail="Couldn't do that")


@router.get("/due")
async def due(user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        rows = await _desk(user).due(user["user_id"])
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return {"routines": rows}


@router.post("/routines/{routine_id}/run")
async def run_routine(routine_id: str, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    desk = _desk(user)
    try:
        result = await desk.run_routine(user["user_id"], routine_id)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return result


@router.get("/icons/{icon_id}")
async def bundled_icon(icon_id: str):
    path = icon_file(icon_id)
    if path is None:
        raise HTTPException(status_code=404, detail="Icon not found")
    return FileResponse(path, media_type="image/png")


@router.post("/{clone_id}/duplicate")
async def duplicate(clone_id: str, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        doc = await _desk(user).duplicate(user["user_id"], clone_id)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return public_assistant(doc)


@router.get("/{clone_id}/history")
async def history(clone_id: str, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        rows = await _desk(user).history(user["user_id"], clone_id)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return {"messages": rows}


@router.post("/{clone_id}/turn")
async def turn(clone_id: str, body: TurnBody, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        result = await _desk(user).turn(user["user_id"], clone_id, body.text, channel=body.channel)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    from routers.clone_learning import observe_turn_safe

    await observe_turn_safe(
        user["user_id"],
        clone_id,
        body.text,
        result.get("reply") or "",
        channel=body.channel,
        tools=[row.get("tool") for row in result.get("activity") or [] if isinstance(row, dict)],
        grounding=result.get("grounding_confidence"),
    )
    return result


@router.post("/{clone_id}/approvals/{approval_id}")
async def decide(
    clone_id: str,
    approval_id: str,
    body: DecisionBody,
    user: dict = Depends(get_current_user),
):
    _owner_gate(user)
    try:
        result = await _desk(user).decide(user["user_id"], approval_id, body.decision)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    if result.get("clone_id") not in {None, clone_id}:
        raise HTTPException(status_code=404, detail="Approval not found")
    return result


@router.get("/{clone_id}/routines")
async def list_routines(clone_id: str, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        rows = await _desk(user).routines(user["user_id"], clone_id)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return {"routines": rows}


@router.post("/{clone_id}/routines")
async def create_routine(clone_id: str, body: RoutineBody, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        doc = await _desk(user).add_routine(user["user_id"], clone_id, body.model_dump())
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return doc


@router.delete("/{clone_id}/routines/{routine_id}")
async def remove_routine(clone_id: str, routine_id: str, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    del clone_id
    try:
        await _desk(user).delete_routine(user["user_id"], routine_id)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return {"ok": True}


@router.post("/{clone_id}/hear")
async def hear(clone_id: str, request: Request, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    raw = await request.body()
    if not raw:
        raise HTTPException(status_code=400, detail="No audio")
    if len(raw) > 8_000_000:
        raise HTTPException(status_code=400, detail="That recording is too long")
    try:
        clone = await MongoRepo(db).get_clone(user["user_id"], clone_id)
    except Exception as exc:  # noqa: BLE001
        raise HTTPException(status_code=400, detail="Couldn't reach the clone store") from exc
    if not clone:
        raise HTTPException(status_code=404, detail="Clone not found")
    try:
        from local_inference import transcribe_whisper_bytes

        text = (transcribe_whisper_bytes(raw, filename="clone.wav") or "").strip()
    except Exception as exc:  # noqa: BLE001
        raise HTTPException(status_code=503, detail="Hearing is not installed on this box.") from exc
    from routers.clone_learning import record_transcript_safe

    await record_transcript_safe(user["user_id"], clone_id, text)
    return {"text": text, "clone_id": clone_id}


@router.post("/{clone_id}/speak")
async def speak(clone_id: str, body: SpeakBody, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    clone = await MongoRepo(db).get_clone(user["user_id"], clone_id)
    if not clone:
        raise HTTPException(status_code=404, detail="Clone not found")
    from assist_live_runner import fetch_chatterbox_wav

    wav = fetch_chatterbox_wav(body.text)
    if not wav:
        raise HTTPException(status_code=503, detail="Voice is not installed on this box.")
    return Response(content=wav, media_type="audio/wav")


@router.post("/{clone_id}/icon")
async def upload_icon(clone_id: str, request: Request, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    raw = await request.body()
    if not raw or len(raw) > 1_500_000:
        raise HTTPException(status_code=400, detail="Use a PNG or JPEG under 1.5 MB")
    if raw[:8] != b"\x89PNG\r\n\x1a\n" and raw[:2] != b"\xff\xd8":
        raise HTTPException(status_code=400, detail="Use a PNG or JPEG")
    repo = MongoRepo(db)
    clone = await repo.get_clone(user["user_id"], clone_id)
    if not clone:
        raise HTTPException(status_code=404, detail="Clone not found")
    import uuid

    token = uuid.uuid4().hex[:16]
    if not _UPLOAD.match(token):
        raise HTTPException(status_code=400, detail="Couldn't store that icon")
    path = _icon_root() / f"{user['user_id']}-{token}.png"
    path.write_bytes(raw)
    icon = f"upload:{token}"
    await repo.update_clone(user["user_id"], clone_id, {"icon": icon})
    return {"icon": icon}


@router.get("/{clone_id}/icon")
async def clone_icon(clone_id: str, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    clone = await MongoRepo(db).get_clone(user["user_id"], clone_id)
    if not clone:
        raise HTTPException(status_code=404, detail="Clone not found")
    icon = str(clone.get("icon") or "")
    bundled = icon_file(icon)
    if bundled is not None:
        return FileResponse(bundled, media_type="image/png")
    if icon.startswith("upload:"):
        token = icon.split(":", 1)[1]
        path = _icon_root() / f"{user['user_id']}-{token}.png"
        if path.is_file():
            return FileResponse(path, media_type="image/png")
    raise HTTPException(status_code=404, detail="Icon not found")
