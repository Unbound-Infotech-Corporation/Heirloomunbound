"""Heirloom Desktop — backend endpoints that the PySide6 Windows app calls.

All endpoints here authenticate via the same `device_token` that already
authorises the background companion (`Bearer comp_…`). This means a single
download of the desktop .zip is "logged in forever" — no separate sign-in.

The web app's /twin page and this desktop app share a single conversation
(kind="companion_twin") so chat history is the same everywhere.
"""
from __future__ import annotations

import base64
import os
import time
import uuid
from datetime import datetime, timezone
from typing import Optional

import httpx
from fastapi import APIRouter, Depends, HTTPException, Request, Response
from pydantic import BaseModel, Field

from box_desktop import client_chat_mode, resolve_desktop_user
from byo_secrets import ByoKeyMissing, read_key, scrub
from deps import db
from routers.live import publish_avatar as live_publish_avatar
from routers.live import publish_turn as live_publish_turn

router = APIRouter(prefix="/desktop", tags=["desktop"])

D_ID_API_KEY = os.environ.get("D_ID_API_KEY", "")
D_ID_BASE = "https://api.d-id.com"
DEFAULT_SOURCE_URL = (
    "https://create-images-results.d-id.com/DefaultPresenters/Emma_f/v1_image.jpeg"
)
ELEVENLABS_API_KEY = os.environ.get("ELEVENLABS_API_KEY", "")


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def _saved_key(user: dict, field: str) -> str:
    stored = (user.get(field) or "").strip()
    if not stored:
        return ""
    try:
        return read_key(stored)
    except ByoKeyMissing as exc:
        raise HTTPException(status_code=503, detail=str(exc)) from exc


def _did_auth(user: dict) -> str:
    key = _saved_key(user, "d_id_api_key") or D_ID_API_KEY
    if not key:
        raise HTTPException(
            status_code=500,
            detail="D-ID not configured. Add a personal D-ID key in Settings.",
        )
    return "Basic " + base64.b64encode(key.encode()).decode()


# ---------------- Identity (used by the app for the welcome bar) ----------------
@router.get("/me")
async def desktop_me(ctx: dict = Depends(resolve_desktop_user)):
    user = ctx["user"]
    return {
        "user_id": user["user_id"],
        "email": user.get("email", ""),
        "name": user.get("name", ""),
        "picture": user.get("picture", ""),
        "avatar_source_url": user.get("avatar_source_url") or DEFAULT_SOURCE_URL,
        "purchased_lifetime": user.get("purchased_lifetime", False),
        "account_status": user.get("account_status", "active"),
    }


# ---------------- Chat (text → twin reply, shared with web) ----------------
class ChatReq(BaseModel):
    text: str = Field(..., min_length=1, max_length=4000)
    mode: Optional[str] = Field(None, max_length=24)
    grounded: Optional[bool] = None
    persona: Optional[str] = Field(None, max_length=24)
    audience: Optional[str] = Field(None, max_length=16)
    twin_pack: Optional[dict] = None
    clone_id: Optional[str] = Field(None, max_length=40)
    assistant_id: Optional[str] = Field(None, max_length=40)  # alias for clone_id
    timezone: Optional[str] = Field(None, max_length=64)  # the PC's IANA zone, for reminders


async def _ensure_companion_conv(user_id: str, kind: str = "companion_twin") -> dict:
    conv = await db.conversations.find_one(
        {"user_id": user_id, "kind": kind}, {"_id": 0}
    )
    if conv:
        return conv
    prefix = "assist" if kind == "companion_assistant" else "comp"
    conv = {
        "conversation_id": f"{prefix}_{uuid.uuid4().hex[:12]}",
        "user_id": user_id,
        "kind": kind,
        "messages": [],
        "created_at": _now_iso(),
        "updated_at": _now_iso(),
    }
    await db.conversations.insert_one(dict(conv))
    return conv


@router.get("/conversation")
async def get_conversation(ctx: dict = Depends(resolve_desktop_user), limit: int = 80):
    """Return the most-recent N turns of the shared companion conversation."""
    user = ctx["user"]
    conv = await _ensure_companion_conv(user["user_id"])
    msgs = conv.get("messages", [])
    if limit and len(msgs) > limit:
        msgs = msgs[-limit:]
    return {
        "conversation_id": conv["conversation_id"],
        "messages": msgs,
    }


@router.post("/chat")
async def desktop_chat(body: ChatReq, request: Request, ctx: dict = Depends(resolve_desktop_user)):
    """Send a text message; persist + return a reply.

    mode=twin (default): grounded sitting — no PC control tools.
    mode=assistant: copilot that may use PC / screen / terminal abilities.
    mode=owner: the Twin routes each turn to itself, one Clone, or Assist.
    Heir/caller audience cannot enter owner or assistant mode (forced to twin).
    Assist / owner Do legs include a structured `receipt` (plan → did /
    failed / waiting for Confirm). Twin-only replies omit it.
    """
    from owner_rail import owner_response_fields, resolve_chat_mode, run_owner_turn
    from twin_runtime import ensure_conversation, run_twin_turn

    user = ctx["user"]
    from grounding import remember_timezone

    await remember_timezone(user, body.timezone)
    if user.get("account_status") == "refunded":
        raise HTTPException(status_code=403, detail="account_inactive")

    # Never trust twin_pack.audience for authorization — body.audience only.
    audience = (body.audience or "owner").strip().lower() or "owner"
    if audience not in {"owner", "heir", "caller"}:
        audience = "owner"
    mode = resolve_chat_mode(body.mode, audience=audience)
    mode = client_chat_mode(mode, (ctx.get("device") or {}).get("device_id"))
    if mode == "owner":
        kind = "companion_owner"
    elif mode == "assistant":
        kind = "companion_assistant"
    else:
        kind = "companion_twin"

    conv = await ensure_conversation(user["user_id"], kind=kind)
    started = time.perf_counter()
    try:
        if mode == "owner":
            result = await run_owner_turn(
                user,
                body.text,
                conversation=conv,
                source="desktop_owner",
                persist=True,
                summarise=True,
                twin_pack=body.twin_pack,
                grounded=body.grounded,
                persona_hint=body.persona,
                audience=audience,
                assistant_id=body.clone_id or body.assistant_id,
            )
        else:
            result = await run_twin_turn(
                user,
                body.text,
                conversation=conv,
                source="desktop" if mode == "twin" else "desktop_assistant",
                persist=True,
                summarise=True,
                role=mode,
                timezone=body.timezone,
                twin_pack=body.twin_pack,
                grounded=body.grounded,
                persona_hint=body.persona,
                audience=audience,
                assistant_id=body.clone_id or body.assistant_id,
            )
    except ValueError as exc:
        raise HTTPException(status_code=400, detail=str(exc)) from exc
    except RuntimeError as exc:
        from routers.lab import note_chat_reply

        note_chat_reply(
            user,
            route=mode,
            started=started,
            error=str(exc),
            audience=audience,
        )
        raise HTTPException(status_code=502, detail=str(exc)) from exc

    await live_publish_turn(user["user_id"], "user", body.text, source="desktop")
    await live_publish_turn(user["user_id"], "assistant", result.reply, source="desktop")

    out: dict = {
        "reply": result.reply,
        "ts": result.ts,
        "conversation_id": result.conversation_id,
        "tool_trace": result.tool_trace,
        "twin_backend": result.backend,
    }
    if getattr(result, "brain", ""):
        out["brain"] = result.brain
    brain_meta = getattr(result, "brain_meta", None)
    if isinstance(brain_meta, dict) and brain_meta:
        out["brain_meta"] = brain_meta
    if result.action:
        out["action"] = result.action
    if getattr(result, "why", None):
        out["why"] = result.why
    if getattr(result, "source_label", ""):
        out["source_label"] = result.source_label
    if mode == "owner":
        out.update(owner_response_fields(result))
    elif getattr(result, "receipt", None):
        # Assist-only: reviewable receipt. Twin-only stays a reply.
        out["receipt"] = result.receipt
    if getattr(result, "specialist_id", None):
        out["specialist_id"] = result.specialist_id
        out["specialist_name"] = result.specialist_name
    from routers.lab import note_chat_reply

    handler = ""
    handoff = getattr(result, "handoff", None)
    if isinstance(handoff, dict):
        handler = str(handoff.get("handler") or "")
    turn_id = note_chat_reply(
        user,
        route=handler or mode,
        started=started,
        approval=getattr(result, "approval", None),
        audience=audience,
        model=getattr(result, "backend", "") or "",
        selftest=request.headers.get("x-heirloom-selftest") == "1",
    )
    if turn_id:
        out["lab_turn_id"] = turn_id
    return out


# ---------------- Avatar (D-ID talking-head) ----------------
class TalkReq(BaseModel):
    text: str = Field(..., min_length=1, max_length=2000)


@router.post("/avatar/talk")
async def desktop_avatar_talk(payload: TalkReq, ctx: dict = Depends(resolve_desktop_user)):
    """Kick off a D-ID talking-head render for `text`. Same shape as
    `/avatar/talk` but device-token authed."""
    user = ctx["user"]
    source_url = user.get("avatar_source_url") or DEFAULT_SOURCE_URL

    eleven_settings = (
        await db.elevenlabs_settings.find_one({"user_id": user["user_id"]}, {"_id": 0})
        or {}
    )
    voice_id = eleven_settings.get("voice_id")
    if voice_id:
        provider = {"type": "elevenlabs", "voice_id": voice_id}
    else:
        provider = {"type": "microsoft", "voice_id": "en-US-JennyNeural"}

    body = {
        "source_url": source_url,
        "script": {"type": "text", "input": payload.text[:1000], "provider": provider},
        "config": {"stitch": True, "fluent": True},
    }
    headers = {
        "Authorization": _did_auth(user),
        "Content-Type": "application/json",
        "Accept": "application/json",
    }
    try:
        async with httpx.AsyncClient(timeout=30.0) as client:
            r = await client.post(f"{D_ID_BASE}/talks", headers=headers, json=body)
    except Exception as exc:  # noqa: BLE001
        raise HTTPException(status_code=502, detail=f"D-ID upstream: {exc!s}") from exc
    if r.status_code >= 400:
        raise HTTPException(
            status_code=502, detail=f"D-ID error {r.status_code}: {r.text[:300]}"
        )

    data = r.json()
    talk_id = data.get("id")
    if not talk_id:
        raise HTTPException(status_code=502, detail="D-ID returned no talk id")

    await db.avatar_talks.insert_one(
        {
            "talk_id": talk_id,
            "user_id": user["user_id"],
            "text": payload.text,
            "source_url": source_url,
            "voice_provider": provider["type"],
            "status": data.get("status", "created"),
            "created_at": _now_iso(),
            "source": "desktop",
        }
    )
    return {"talk_id": talk_id, "status": data.get("status", "created")}


@router.get("/avatar/talk/{talk_id}")
async def desktop_avatar_poll(talk_id: str, ctx: dict = Depends(resolve_desktop_user)):
    user = ctx["user"]
    rec = await db.avatar_talks.find_one(
        {"talk_id": talk_id, "user_id": user["user_id"]}, {"_id": 0}
    )
    if not rec:
        raise HTTPException(status_code=404, detail="Talk not found")

    headers = {"Authorization": _did_auth(user), "Accept": "application/json"}
    try:
        async with httpx.AsyncClient(timeout=15.0) as client:
            r = await client.get(f"{D_ID_BASE}/talks/{talk_id}", headers=headers)
    except Exception as exc:  # noqa: BLE001
        raise HTTPException(status_code=502, detail=f"D-ID poll: {exc!s}") from exc
    if r.status_code >= 400:
        raise HTTPException(
            status_code=502, detail=f"D-ID {r.status_code}: {r.text[:300]}"
        )
    data = r.json()
    status = data.get("status", "created")
    result_url = data.get("result_url")
    update = {"status": status, "updated_at": _now_iso()}
    if result_url:
        update["result_url"] = result_url
    await db.avatar_talks.update_one(
        {"talk_id": talk_id, "user_id": user["user_id"]}, {"$set": update}
    )
    # When the render is finished, fan out to live viewers so they see the
    # talking head play in sync with the owner.
    if status == "done" and result_url:
        await live_publish_avatar(user["user_id"], result_url)
    return {
        "talk_id": talk_id,
        "status": status,
        "result_url": result_url,
        "error": data.get("error"),
    }


# ---------------- Quick capture (journal) ----------------
class CaptureReq(BaseModel):
    title: Optional[str] = None
    content: str = Field(..., min_length=1, max_length=8000)
    type: str = "note"  # note | memory | belief | story
    tags: list[str] = Field(default_factory=list)
    audience: Optional[str] = Field(None, max_length=16)


@router.post("/capture")
async def desktop_capture(body: CaptureReq, ctx: dict = Depends(resolve_desktop_user)):
    from owner_pairing import is_owner_audience

    if not is_owner_audience(body.audience or "owner"):
        raise HTTPException(status_code=403, detail="Capture stays with the owner")
    user = ctx["user"]
    entry = {
        "entry_id": f"ent_{uuid.uuid4().hex[:12]}",
        "user_id": user["user_id"],
        "type": body.type,
        "title": (body.title or body.content[:80]).strip(),
        "content": body.content,
        "tags": list({*body.tags, "desktop"}),
        "source": "desktop",
        "created_at": _now_iso(),
        "updated_at": _now_iso(),
    }
    await db.entries.insert_one(dict(entry))
    return entry


# ---------------- Recent memories sidebar ----------------
@router.get("/memories/recent")
async def desktop_memories(ctx: dict = Depends(resolve_desktop_user), limit: int = 20):
    user = ctx["user"]
    cursor = (
        db.entries.find(
            {"user_id": user["user_id"]},
            {"_id": 0, "entry_id": 1, "type": 1, "title": 1, "content": 1, "created_at": 1, "tags": 1},
        )
        .sort("created_at", -1)
        .limit(max(1, min(limit, 100)))
    )
    items = await cursor.to_list(length=limit)
    return {"items": items}


# ---------------- Brain pack (local Ollama on the dedicated PC) ----------------
class BrainPackReq(BaseModel):
    text: str = Field(..., min_length=1, max_length=4000)
    audience: Optional[str] = Field(None, max_length=16)


def _brain_pack_ollama_url(user: dict) -> str | None:
    from studio_compute import resolve_ollama_url

    return resolve_ollama_url(user)


@router.post("/brain-pack")
async def desktop_brain_pack(body: BrainPackReq, ctx: dict = Depends(resolve_desktop_user)):
    """Return the twin system prompt + history for on-device Ollama inference."""
    from twin_runtime import build_brain_pack, ensure_conversation

    user = ctx["user"]
    if user.get("account_status") == "refunded":
        raise HTTPException(status_code=403, detail="account_inactive")
    from twin_safety import intercept_crisis

    audience = (body.audience or "owner").strip().lower() or "owner"
    crisis = await intercept_crisis(
        body.text,
        user=user,
        surface="voice",
        audience=audience,
        persist=False,
        source="voice",
        allow_local=True,
    )
    if crisis:
        return {
            "system": "",
            "history": [],
            "conversation_id": "",
            "twin_backend": "crisis",
            "ollama_model": "",
            "ollama_url": None,
            "crisis": True,
            "reply": crisis.reply,
        }
    conv = await ensure_conversation(user["user_id"], kind="companion_twin")
    try:
        pack = await build_brain_pack(
            user, body.text, conversation=conv, audience=body.audience
        )
    except ValueError as exc:
        raise HTTPException(status_code=400, detail=str(exc)) from exc
    return {
        "system": pack.system,
        "history": pack.history,
        "conversation_id": pack.conversation_id,
        "twin_backend": pack.twin_backend,
        "ollama_model": os.environ.get("OLLAMA_TWIN_MODEL", "qwen3.5:9b"),
        "ollama_url": _brain_pack_ollama_url(user),
        "crisis": False,
        "reply": "",
    }


class LocalCompleteReq(BaseModel):
    text: str = Field(..., min_length=1, max_length=4000)
    reply: str = Field(..., min_length=1, max_length=8000)
    conversation_id: Optional[str] = None
    source: str = "desktop_local"


@router.post("/chat/local-complete")
async def desktop_local_complete(body: LocalCompleteReq, ctx: dict = Depends(resolve_desktop_user)):
    """Persist a turn that was inferred locally (Ollama) on the dedicated PC."""
    from twin_runtime import _persist_pair, _safe_summarise, ensure_conversation
    import asyncio

    user = ctx["user"]
    if user.get("account_status") == "refunded":
        raise HTTPException(status_code=403, detail="account_inactive")

    from grief_guard import with_grief_aside
    from twin_safety import grief_for_turn, intercept_crisis, sessions_today_count

    audience = "owner"
    crisis = await intercept_crisis(
        body.text,
        user=user,
        surface="voice",
        audience=audience,
        persist=False,
        source=body.source or "desktop_local",
    )
    reply = body.reply.strip()
    if crisis:
        reply = crisis.reply
    conv = await ensure_conversation(
        user["user_id"],
        kind="companion_twin",
        conversation_id=body.conversation_id,
    )
    if not crisis:
        sessions = await sessions_today_count(user["user_id"], kind="companion_twin")
        prior = list(conv.get("messages") or [])
        prior.append({"role": "user", "content": body.text.strip()})
        grief = grief_for_turn(
            body.text,
            audience=audience,
            messages=prior,
            sessions_today=sessions,
            settings=user,
        )
        reply = with_grief_aside(reply, grief, history=prior)
    ts = _now_iso()
    await _persist_pair(
        user["user_id"],
        conv["conversation_id"],
        body.text.strip(),
        reply,
        ts,
        source=body.source,
    )
    try:
        asyncio.create_task(_safe_summarise(user["user_id"], conv["conversation_id"]))
    except Exception:  # noqa: BLE001
        pass

    await live_publish_turn(user["user_id"], "user", body.text, source=body.source)
    await live_publish_turn(user["user_id"], "assistant", reply, source=body.source)

    return {
        "reply": reply,
        "conversation_id": conv["conversation_id"],
        "ts": ts,
        "used_local": not bool(crisis),
        "twin_backend": "crisis" if crisis else "ollama",
        "crisis": bool(crisis),
    }


# ---------------- Cloned-voice TTS (used by Waveform avatar mode) ----------------
class SpeakReq(BaseModel):
    text: str = Field(..., min_length=1, max_length=4000)
    language: Optional[str] = None


@router.post("/speak")
async def desktop_speak(payload: SpeakReq, ctx: dict = Depends(resolve_desktop_user)):
    """Synthesize `text` through the user's cloned ElevenLabs voice and stream
    back the MP3 bytes. Returns 400 if the user hasn't configured a voice
    (the desktop app falls back to silent waveform animation in that case).

    Returns audio/mpeg directly — no base64 wrapper — because the desktop
    QMediaPlayer plays from raw bytes and we want to avoid the ~33% size
    inflation."""
    user = ctx["user"]
    key = _saved_key(user, "elevenlabs_api_key") or ELEVENLABS_API_KEY
    voice_id = (user.get("elevenlabs_voice_id") or "").strip()
    if not key or not voice_id:
        raise HTTPException(
            status_code=400,
            detail="Voice clone not configured — open the web Settings to clone your voice or set an ElevenLabs voice_id.",
        )

    text = payload.text.strip()[:4000]
    lang_pref = (payload.language or user.get("tts_language") or "auto").strip().lower()

    # Call ElevenLabs directly via REST so we don't have to import the heavy
    # AsyncElevenLabs client just for streaming bytes — keeps cold-start fast.
    headers = {
        "xi-api-key": key,
        "Content-Type": "application/json",
        "Accept": "audio/mpeg",
    }
    body: dict = {
        "text": text,
        "model_id": "eleven_multilingual_v2",
        "output_format": "mp3_44100_128",
    }
    if lang_pref and lang_pref != "auto" and len(lang_pref) <= 8:
        body["language_code"] = lang_pref

    try:
        async with httpx.AsyncClient(timeout=60.0) as client:
            r = await client.post(
                f"https://api.elevenlabs.io/v1/text-to-speech/{voice_id}",
                headers=headers,
                json=body,
            )
    except Exception as exc:  # noqa: BLE001
        raise HTTPException(status_code=502, detail=scrub(f"ElevenLabs upstream: {exc!s}", key)) from exc

    if r.status_code >= 400:
        # Map common errors to clearer messages
        snippet = scrub(r.text[:300], key)
        if r.status_code == 401:
            raise HTTPException(status_code=400, detail="ElevenLabs key invalid or revoked.")
        if r.status_code == 404:
            raise HTTPException(status_code=400, detail=f"Voice id not found in your ElevenLabs account ({voice_id}).")
        raise HTTPException(status_code=502, detail=f"ElevenLabs {r.status_code}: {snippet}")

    audio = r.content
    if not audio:
        raise HTTPException(status_code=502, detail="ElevenLabs returned empty audio.")

    return Response(
        content=audio,
        media_type="audio/mpeg",
        headers={
            "Content-Disposition": 'inline; filename="twin.mp3"',
            "Cache-Control": "no-store",
            "X-Voice-Id": voice_id,
        },
    )


@router.get("/voice/status")
async def desktop_voice_status(ctx: dict = Depends(resolve_desktop_user)):
    """Cheap pre-flight check the desktop app calls at boot — lets the avatar
    panel decide whether Waveform mode should attempt TTS or stay silent."""
    user = ctx["user"]
    return {
        "configured": bool(
            (user.get("elevenlabs_api_key") or ELEVENLABS_API_KEY)
            and user.get("elevenlabs_voice_id")
        ),
        "voice_name": user.get("elevenlabs_voice_name") or "",
        "voice_id": user.get("elevenlabs_voice_id") or "",
    }
