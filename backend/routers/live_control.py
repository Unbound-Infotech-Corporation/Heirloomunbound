"""Live Control endpoints. Frames and audio are not stored."""
from __future__ import annotations

from typing import Any, Optional

from fastapi import APIRouter, HTTPException, Request
from pydantic import BaseModel, Field

from live_control import LiveDesk, hear_pcm, see_frame

router = APIRouter(prefix="/clone-assistant/live", tags=["live-control"])


class IntentBody(BaseModel):
    text: str = ""
    ended: bool = False


class SafetyBody(BaseModel):
    verb: str
    summary: str = ""
    args: dict = Field(default_factory=dict)
    password: bool = False
    pc_actions: bool = True
    browser: bool = True
    roots: list[str] = Field(default_factory=list)
    model_text: str = ""


class VisionBody(BaseModel):
    vram_mib: int = 0
    ram_mib: int = 0
    vendor: str = ""
    gpu: str = ""
    installed: list[str] = Field(default_factory=list)
    outside_enabled: bool = False
    outside_block: str = ""
    provider_id: str = ""
    cents: int = 0


class AuditBody(BaseModel):
    clone_id: str = ""
    kind: str
    text: str = ""


class DemoBody(BaseModel):
    approve: bool = True
    folder: str = ""


class FailBody(BaseModel):
    clone_id: str = ""
    question: str = ""
    reason: str = ""


class RoutineBody(BaseModel):
    clone_id: str = ""
    name: str = "Live routine"
    actions: list[str] = Field(default_factory=list)


class HearBody(BaseModel):
    previous: str = ""
    ended: bool = False
    transcript: str = ""


def _desk(request: Request) -> LiveDesk:
    desk = getattr(request.app.state, "live_desk", None)
    if desk is not None:
        return desk
    from deps import db

    return LiveDesk(_Mongo(db))


async def owner_user(request: Request) -> dict:
    preset = getattr(request.app.state, "live_user", None)
    if preset is None:
        from deps import get_current_user

        preset = await get_current_user(request)
    _owner_gate(preset)
    return preset


def _owner_gate(user: dict) -> None:
    from connectors import connectors_allowed

    if user.get("account_status") == "refunded":
        raise HTTPException(status_code=403, detail="account_inactive")
    if not connectors_allowed(audience=user.get("audience") or "owner", heir_surface=bool(user.get("heir_surface"))):
        raise HTTPException(status_code=403, detail="owner_only")


class _Mongo:
    def __init__(self, database) -> None:
        self.db = database

    async def add_audit(self, doc: dict) -> None:
        await self.db.clone_live_audit.insert_one(dict(doc))

    async def add_gap(self, doc: dict) -> None:
        await self.db.clone_knowledge_gaps.insert_one(dict(doc))

    async def add_routine(self, doc: dict) -> None:
        await self.db.clone_routines.insert_one(dict(doc))


@router.get("/status")
async def status(request: Request) -> dict:
    await owner_user(request)
    return {
        "ok": True,
        "platforms": ["windows", "macos", "linux"],
        "ready": ["windows"],
        "speeds": ["default", "fastest", "slow"],
        "stores": ["transcript", "action"],
        "never_stores": ["frame", "audio"],
    }


@router.post("/intent")
async def intent(body: IntentBody, request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    return await _desk(request).intent(body.text, body.ended)


@router.post("/safety")
async def safety(body: SafetyBody, request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    step = {"verb": body.verb, "summary": body.summary, "args": body.args}
    ctx = {
        "pc_actions": body.pc_actions,
        "browser": body.browser,
        "roots": body.roots,
        "password": body.password,
    }
    return await _desk(request).safety(step, ctx, body.model_text)


@router.post("/vision")
async def vision(body: VisionBody, request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    return await _desk(request).vision(body.model_dump())


@router.post("/see")
async def see(request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    blob = await request.body()
    if len(blob) > 8_000_000:
        raise HTTPException(status_code=413, detail="That frame is too large")
    describer = getattr(request.app.state, "live_vision", None) or (lambda _blob: "")
    outside = bool(getattr(request.app.state, "live_outside", False))
    result = see_frame(blob, describer=describer, outside=outside)
    result["ok"] = True
    return result


@router.post("/hear")
async def hear(request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    pcm = await request.body()
    if len(pcm) > 8_000_000:
        raise HTTPException(status_code=413, detail="That audio is too large")
    previous = request.headers.get("x-heirloom-partial") or ""
    ended = request.headers.get("x-heirloom-ended") == "1"
    transcriber = getattr(request.app.state, "live_ear", None)
    result = hear_pcm(pcm, previous, transcriber, ended)
    result["ok"] = True
    return result


@router.post("/audit")
async def audit(body: AuditBody, request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    result = await _desk(request).audit(user["user_id"], body.clone_id, body.kind, body.text)
    if not result.get("ok"):
        raise HTTPException(status_code=400, detail=result.get("error") or "Not stored")
    return result


@router.post("/demo/{demo_id}")
async def demo(demo_id: str, body: DemoBody, request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    result = await _desk(request).demo(demo_id, body.folder, body.approve)
    if not result.get("ok"):
        raise HTTPException(status_code=404, detail=result.get("error") or "Unknown demo")
    return result


@router.post("/failure")
async def failure(body: FailBody, request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    return await _desk(request).fail(user["user_id"], body.clone_id, body.question, body.reason)


@router.post("/routine")
async def routine(body: RoutineBody, request: Request) -> dict:
    user = await owner_user(request)
    _owner_gate(user)
    return await _desk(request).save_routine(user["user_id"], body.clone_id, body.name, body.actions)
