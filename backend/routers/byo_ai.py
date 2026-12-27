"""Bring Your Own AI settings and confirmed asks for Heirloom Unbound."""
from __future__ import annotations

from typing import Optional

from fastapi import APIRouter, Depends, HTTPException
from pydantic import BaseModel, Field

from byo_ai import (
    KEY_FIELDS,
    ask_provider,
    key_field,
    may_leave_local_twin,
    normalize_provider,
    plan,
    public_settings,
    read_user_key,
    probe_connection,
)
from byo_secrets import ByoKeyMissing, store_key
from deps import db, get_current_user

router = APIRouter(prefix="/byo-ai", tags=["byo-ai"])


class OptInBody(BaseModel):
    opted_in: bool = False
    provider: Optional[str] = Field(None, max_length=32)
    model: Optional[str] = Field(None, max_length=80)
    base_url: Optional[str] = Field(None, max_length=300)


class KeyBody(BaseModel):
    provider: str = Field(..., max_length=32)
    api_key: str = Field(..., max_length=400)


class AskBody(BaseModel):
    prompt: str = Field(..., min_length=1, max_length=4000)
    confirmed: bool = False
    provider: Optional[str] = Field(None, max_length=32)


class TestBody(BaseModel):
    confirmed: bool = False
    provider: Optional[str] = Field(None, max_length=32)


@router.get("/status")
async def byo_status(user: dict = Depends(get_current_user)):
    return public_settings(user)


@router.put("/settings")
async def put_settings(body: OptInBody, user: dict = Depends(get_current_user)):
    update: dict = {"byo_ai_opt_in": bool(body.opted_in)}
    if body.provider is not None:
        update["byo_ai_provider"] = normalize_provider(body.provider) if body.provider.strip() else ""
    if body.model is not None:
        update["byo_ai_model"] = (body.model or "").strip()
    if body.base_url is not None:
        update["byo_ai_base_url"] = (body.base_url or "").strip()
    await db.users.update_one({"user_id": user["user_id"]}, {"$set": update})
    fresh = await db.users.find_one({"user_id": user["user_id"]}, {"_id": 0}) or {**user, **update}
    return public_settings(fresh)


@router.put("/key")
async def put_key(body: KeyBody, user: dict = Depends(get_current_user)):
    provider = normalize_provider(body.provider)
    secret = (body.api_key or "").strip()
    if not secret:
        raise HTTPException(status_code=400, detail="Paste a key before saving.")
    try:
        sealed = store_key(secret)
    except ByoKeyMissing as exc:
        raise HTTPException(status_code=503, detail=str(exc)) from exc
    field = key_field(provider)
    await db.users.update_one({"user_id": user["user_id"]}, {"$set": {field: sealed}})
    return {"configured": True, "provider": provider, "hint": public_settings({**user, field: sealed})["providers"][provider]["hint"]}


@router.delete("/key/{provider}")
async def delete_key(provider: str, user: dict = Depends(get_current_user)):
    chosen = normalize_provider(provider)
    field = KEY_FIELDS[chosen]
    await db.users.update_one({"user_id": user["user_id"]}, {"$unset": {field: ""}})
    return {"configured": False, "provider": chosen}


@router.post("/ask")
async def ask_byo(body: AskBody, user: dict = Depends(get_current_user)):
    opted_in = bool(user.get("byo_ai_opt_in"))
    provider = (body.provider or user.get("byo_ai_provider") or "").strip()
    configured = False
    api_key = ""
    if provider:
        try:
            api_key = read_user_key(user, provider)
            configured = bool(api_key)
        except (ByoKeyMissing, ValueError):
            configured = False
    decision = plan(opted_in, body.confirmed, configured)
    if not may_leave_local_twin(opted_in, body.confirmed, configured):
        return {**decision, "reply": "", "sent": False}
    try:
        chosen = normalize_provider(provider)
    except ValueError as exc:
        raise HTTPException(status_code=400, detail=str(exc)) from exc
    result = await ask_provider(
        chosen,
        body.prompt,
        api_key=api_key,
        model=str(user.get("byo_ai_model") or ""),
        base_url=str(user.get("byo_ai_base_url") or "") if chosen == "custom" else "",
    )
    return {
        **decision,
        "sent": True,
        "ok": result["ok"],
        "reply": result.get("reply") or "",
        "detail": result.get("detail") or "",
        "provider": chosen,
    }


@router.post("/test")
async def test_byo(body: TestBody, user: dict = Depends(get_current_user)):
    opted_in = bool(user.get("byo_ai_opt_in"))
    provider = (body.provider or user.get("byo_ai_provider") or "").strip()
    configured = False
    api_key = ""
    if provider:
        try:
            api_key = read_user_key(user, provider)
            configured = bool(api_key)
        except (ByoKeyMissing, ValueError):
            configured = False
    if not opted_in:
        decision = plan(False, False, configured)
        return {**decision, "ok": False, "sent": False, "detail": decision["twin_lead"]}
    if not configured:
        decision = plan(True, False, False)
        return {**decision, "ok": False, "sent": False, "detail": decision["twin_lead"]}
    if not body.confirmed:
        decision = plan(True, False, True)
        return {
            **decision,
            "ok": False,
            "sent": False,
            "detail": "Confirm this tiny connection check. Your local Twin stays private and in charge.",
        }
    try:
        chosen = normalize_provider(provider)
    except ValueError as exc:
        raise HTTPException(status_code=400, detail=str(exc)) from exc
    result = await probe_connection(
        chosen,
        api_key=api_key,
        model=str(user.get("byo_ai_model") or ""),
        base_url=str(user.get("byo_ai_base_url") or "") if chosen == "custom" else "",
    )
    return {
        **plan(True, True, True),
        "sent": True,
        "ok": result["ok"],
        "detail": result.get("detail") or "",
        "provider": chosen,
        "model": result.get("model") or "",
    }
