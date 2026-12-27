"""Studio API — audio mixer settings + automated model routing.

The dedicated PC (companion) is the runtime. This router is the control
surface the web workspace and the desktop MDI both talk to:

- GET/PUT /api/studio/audio     persisted mixer (devices, gain, gate, volume)
- GET     /api/studio/models    catalog + probe of what's actually available
- PUT     /api/studio/models    choose a backend per feature
- POST    /api/studio/models/provision
        one-click: queue `provision_models` on the companion so the 5090
        machine downloads Whisper/Piper/Ollama artifacts without a wizard.
"""
from __future__ import annotations

import os
from datetime import datetime, timezone
from typing import Optional

from fastapi import APIRouter, Depends, HTTPException, Request
from pydantic import BaseModel, Field

from deps import db, get_current_user
from model_router import (
    effective_model_map,
    resolve_avatar_backend,
    resolve_stt_backend,
    resolve_tts_backend,
    resolve_twin_backend,
    runtime_probe_from_user,
)
from studio_defaults import (
    FEATURE_MODELS,
    BACKEND_CREDENTIALS,
    backends_for_feature,
    clamp_audio,
    clamp_compute,
    clamp_model_map,
    credential_for_backend,
    default_model_map,
)
from studio_compute import (
    compute_target_device_id,
    effective_runtime_probe,
    resolve_compute_device,
    user_compute,
)
from ollama_status import describe_ollama, list_ollama_models, local_vision_status
from studio_coach_vision import COACH_STEPS, classify_vendor_screen, observe_result
from studio_setup import (
    build_twin_setup_progress,
    clamp_setup,
    provision_features,
    setup_catalog,
    space_profile,
    vendor_handoff,
)
from model_tiers import public_catalog as model_tier_catalog
from chat_first import public_catalog as chat_first_catalog
from memorial_mode import (
    MODES,
    contact_email_problem,
    default_memorial,
    memorial_from_user,
    merge_memorial,
)
from vr_mode import clamp_vr_prefs, launch_vr_state, owner_vr_allowed

router = APIRouter(prefix="/studio", tags=["studio"])


async def get_studio_user(request: Request) -> dict:
    """Accept a web session *or* the dedicated-PC device token so the
    mixer/models windows on the companion can persist settings."""
    try:
        return await get_current_user(request)
    except HTTPException as exc:
        if exc.status_code not in (401, 403):
            raise
    from routers.companion import get_device_user

    auth = request.headers.get("authorization") or request.headers.get("Authorization")
    ctx = await get_device_user(auth)
    return ctx["user"]


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def _user_audio(user: dict) -> dict:
    return clamp_audio(user.get("studio_audio"))


def _user_models(user: dict) -> dict:
    return clamp_model_map(user.get("studio_models"))


def _user_compute(user: dict) -> dict:
    return user_compute(user)


def _user_setup(user: dict) -> dict:
    return clamp_setup(user.get("studio_setup"))


def _vr_owner(user: dict) -> None:
    if not owner_vr_allowed(
        audience=user.get("audience") or "owner",
        heir_surface=bool(user.get("heir_surface")),
    ):
        raise HTTPException(status_code=404, detail="Not found")


class VrUpdate(BaseModel):
    enabled: Optional[bool] = None
    gaze_enabled: Optional[bool] = None


class MemorialUpdate(BaseModel):
    mode: Optional[str] = None
    date: Optional[str] = None
    contact_name: Optional[str] = None
    contact_email: Optional[str] = None
    long_session_turns: Optional[int] = None
    sessions_per_day: Optional[int] = None
    long_session_minutes: Optional[int] = None


class SafetyEventIn(BaseModel):
    text: str = Field(..., min_length=1, max_length=4000)
    surface: str = "winui"
    audience: str = "owner"


def _memorial_owner(user: dict) -> None:
    audience = (user.get("audience") or "owner").strip().lower()
    if user.get("heir_surface") or audience not in {"", "owner"}:
        raise HTTPException(status_code=404, detail="Not found")


@router.get("/memorial")
async def get_memorial(user: dict = Depends(get_studio_user)):
    """Living vs posthumous. Heirs do not change this."""
    _memorial_owner(user)
    settings = memorial_from_user(user)
    return {"settings": settings, "defaults": default_memorial()}


@router.put("/memorial")
async def put_memorial(payload: MemorialUpdate, user: dict = Depends(get_studio_user)):
    """Owner toggle. Send only the fields that should change."""
    _memorial_owner(user)
    patch = payload.model_dump(exclude_unset=True)
    if patch.get("mode") is not None and str(patch["mode"]).strip().lower() not in MODES:
        raise HTTPException(status_code=400, detail="mode must be living or posthumous")
    if "date" in patch and str(patch.get("date") or "").strip():
        from memorial_mode import _clean_date

        if not _clean_date(patch.get("date")):
            raise HTTPException(status_code=400, detail="date must be YYYY-MM-DD")
    if "contact_email" in patch:
        problem = contact_email_problem(patch.get("contact_email"))
        if problem:
            raise HTTPException(status_code=400, detail=problem)
    merged = merge_memorial(memorial_from_user(user), patch)
    now = _now_iso()
    await db.users.update_one(
        {"user_id": user["user_id"]},
        {"$set": {"memorial": merged, "memorial_updated_at": now}},
    )
    return {"settings": merged, "updated_at": now}


@router.get("/safety-events")
async def list_safety_events(user: dict = Depends(get_studio_user), limit: int = 50):
    """Crisis flags the owner and the designated contact are meant to see."""
    _memorial_owner(user)
    cap = max(1, min(int(limit), 100))
    cursor = (
        db.safety_events.find({"user_id": user["user_id"]}, {"_id": 0})
        .sort("created_at", -1)
        .limit(cap)
    )
    items = await cursor.to_list(length=cap)
    contact = memorial_from_user(user)
    return {
        "events": items,
        "designated_contact": {
            "name": contact.get("contact_name") or "",
            "email": contact.get("contact_email") or "",
        },
    }


@router.post("/safety-events")
async def post_safety_event(payload: SafetyEventIn, user: dict = Depends(get_studio_user)):
    """Record a flag from a local sitting. The text is checked again and not stored."""
    _memorial_owner(user)
    from twin_safety import intercept_crisis

    crisis = await intercept_crisis(
        payload.text,
        user=user,
        surface=(payload.surface or "winui").strip() or "winui",
        audience=(payload.audience or "owner").strip() or "owner",
        persist=False,
        source=payload.surface or "winui",
        allow_local=True,
    )
    if crisis is None:
        raise HTTPException(status_code=400, detail="That message is not a crisis flag.")
    return {"ok": True, "event": crisis.event, "reply": crisis.reply}


@router.get("/vr")
async def get_vr(user: dict = Depends(get_studio_user)):
    """Saved VR switches. The response never reports an active session."""
    _vr_owner(user)
    state = launch_vr_state(user.get("studio_vr"), headset_connected=False)
    return {"settings": clamp_vr_prefs(state), "session_active": False, "auto_enter": False}


@router.put("/vr")
async def put_vr(payload: VrUpdate, user: dict = Depends(get_studio_user)):
    """Persist the switches. This does not start a headset session."""
    _vr_owner(user)
    current = clamp_vr_prefs(user.get("studio_vr"))
    patch = payload.model_dump(exclude_none=True)
    merged = clamp_vr_prefs({**current, **patch})
    now = _now_iso()
    await db.users.update_one(
        {"user_id": user["user_id"]},
        {"$set": {"studio_vr": merged, "studio_vr_updated_at": now}},
    )
    return {
        "settings": merged,
        "session_active": False,
        "auto_enter": False,
        "updated_at": now,
    }


# ---------- Audio mixer ----------
class AudioUpdate(BaseModel):
    input_device_id: Optional[str] = None
    output_device_id: Optional[str] = None
    input_gain: Optional[int] = Field(default=None, ge=0, le=200)
    output_volume: Optional[int] = Field(default=None, ge=0, le=100)
    mute_input: Optional[bool] = None
    mute_output: Optional[bool] = None
    noise_gate_db: Optional[int] = Field(default=None, ge=-80, le=0)
    noise_suppression: Optional[bool] = None
    high_pass_hz: Optional[int] = Field(default=None, ge=0, le=400)
    monitor_input: Optional[bool] = None
    sample_rate: Optional[int] = None
    live_listen: Optional[bool] = None
    vad_hangover_ms: Optional[int] = Field(default=None, ge=200, le=3000)


@router.get("/audio")
async def get_audio(user: dict = Depends(get_studio_user)):
    return {"settings": _user_audio(user), "updated_at": user.get("studio_audio_updated_at")}


@router.put("/audio")
async def put_audio(payload: AudioUpdate, user: dict = Depends(get_studio_user)):
    current = _user_audio(user)
    patch = payload.model_dump(exclude_none=True)
    merged = clamp_audio({**current, **patch})
    now = _now_iso()
    await db.users.update_one(
        {"user_id": user["user_id"]},
        {"$set": {"studio_audio": merged, "studio_audio_updated_at": now}},
    )
    return {"settings": merged, "updated_at": now}


# ---------- Compute target (this PC / network PC / remote Ollama) ----------
class RemoteCompute(BaseModel):
    label: Optional[str] = None
    ollama_url: Optional[str] = None
    voicebox_url: Optional[str] = None
    qwen3_tts_url: Optional[str] = None
    latentsync_url: Optional[str] = None
    musetalk_url: Optional[str] = None


class ComputeUpdate(BaseModel):
    mode: Optional[str] = None  # local | network | server
    device_id: Optional[str] = None
    remote: Optional[RemoteCompute] = None


@router.get("/compute")
async def get_compute(user: dict = Depends(get_studio_user)):
    compute = _user_compute(user)
    devices = await db.companion_devices.find(
        {"user_id": user["user_id"], "revoked": {"$ne": True}},
        {"_id": 0, "device_token": 0},
    ).sort("last_seen", -1).to_list(length=20)
    device = await resolve_compute_device(db, user)
    companion = _companion_probe(device)
    probe = effective_runtime_probe(user, companion if companion.get("connected") else None)
    return {
        "settings": compute,
        "devices": devices,
        "resolved_device_id": device.get("device_id") if device else None,
        "resolved_device_name": device.get("name") if device else None,
        "companion": companion,
        "ollama_reachable": bool((probe.get("ollama") or {}).get("ready")),
        "updated_at": user.get("studio_compute_updated_at"),
    }


@router.put("/compute")
async def put_compute(payload: ComputeUpdate, user: dict = Depends(get_studio_user)):
    current = _user_compute(user)
    patch = payload.model_dump(exclude_none=True)
    if payload.remote is not None:
        remote_patch = payload.remote.model_dump(exclude_none=True)
        patch["remote"] = {**current.get("remote", {}), **remote_patch}
    merged = clamp_compute({**current, **patch})
    if merged["mode"] == "network" and merged.get("device_id"):
        exists = await db.companion_devices.find_one(
            {
                "user_id": user["user_id"],
                "device_id": merged["device_id"],
                "revoked": {"$ne": True},
            }
        )
        if not exists:
            raise HTTPException(status_code=400, detail="Unknown or revoked network PC")
    now = _now_iso()
    await db.users.update_one(
        {"user_id": user["user_id"]},
        {"$set": {"studio_compute": merged, "studio_compute_updated_at": now}},
    )
    return {"settings": merged, "updated_at": now}


@router.post("/compute/test-ollama")
async def test_compute_ollama(user: dict = Depends(get_studio_user)):
    from local_inference import ollama_ready_at
    from studio_compute import resolve_ollama_url

    compute = _user_compute(user)
    if compute["mode"] == "server":
        url = resolve_ollama_url(user)
        if not url:
            raise HTTPException(status_code=400, detail="No Ollama URL configured")
        ready = ollama_ready_at(url)
        label = (compute.get("remote") or {}).get("label") or "Remote Ollama"
        return {
            "ok": ready,
            "url": url,
            "detail": f"{label} reachable" if ready else f"Cannot reach {url}",
            "mode": compute["mode"],
        }
    device = await resolve_compute_device(db, user)
    companion = _companion_probe(device)
    ready = bool((companion.get("ollama") or {}).get("ready"))
    name = companion.get("name") or "Companion PC"
    detail = (companion.get("ollama") or {}).get("detail") or (
        f"{name} online — Ollama not ready" if companion.get("connected") else "No PC connected"
    )
    return {"ok": ready, "detail": detail, "mode": compute["mode"]}


# ---------- Models ----------
def _probe_cloud(user: dict) -> dict[str, dict]:
    """What's wired without touching the dedicated PC."""
    el_user = bool((user.get("elevenlabs_api_key") or "").strip())
    el_admin = bool(os.environ.get("ELEVENLABS_API_KEY", "").strip())
    did_user = bool((user.get("d_id_api_key") or "").strip())
    did_admin = bool(os.environ.get("D_ID_API_KEY", "").strip())
    llm = bool(os.environ.get("EMERGENT_LLM_KEY", "").strip())
    return {
        "cloud_whisper": {"available": llm, "detail": "Whisper via Emergent key" if llm else "No EMERGENT_LLM_KEY"},
        "cloud_claude": {"available": llm, "detail": "Claude via Emergent key" if llm else "No EMERGENT_LLM_KEY"},
        "openai_tts": {"available": llm, "detail": "OpenAI TTS via Emergent key" if llm else "No EMERGENT_LLM_KEY"},
        "elevenlabs": {
            "available": el_user or el_admin,
            "detail": "your key" if el_user else ("admin key" if el_admin else "not configured"),
        },
        "did": {
            "available": did_user or did_admin,
            "detail": "your key" if did_user else ("admin key" if did_admin else "not configured"),
        },
        "waveform": {"available": True, "detail": "always on"},
        "auto": {"available": True, "detail": "picks the best available backend"},
    }


def _companion_probe(device: dict | None) -> dict:
    empty = {
        "gpu": None,
        "ollama": None,
        "whisper": None,
        "piper": None,
        "voicebox": None,
        "qwen3_tts": None,
        "latentsync": None,
        "musetalk": None,
    }
    if not device:
        return {
            "connected": False,
            **empty,
            "detail": "No companion PC has checked in. Open Heirloom Unbound on the dedicated machine.",
        }
    last = device.get("last_seen") or device.get("last_heartbeat") or ""
    probe = device.get("runtime_probe") or {}
    return {
        "connected": True,
        "name": device.get("name") or "PC",
        "last_seen": last,
        **empty,
        "gpu": probe.get("gpu"),
        "ollama": probe.get("ollama"),
        "whisper": probe.get("whisper"),
        "piper": probe.get("piper"),
        "voicebox": probe.get("voicebox"),
        "qwen3_tts": probe.get("qwen3_tts"),
        "latentsync": probe.get("latentsync"),
        "musetalk": probe.get("musetalk"),
        "detail": probe.get("detail") or "Companion online.",
    }


def _user_key_configured(user: dict, service: str) -> tuple[bool, str]:
    """Return (configured, source) for a credential service id."""
    fields = {
        "elevenlabs": "elevenlabs_api_key",
        "did": "d_id_api_key",
        "fal": "fal_api_key",
    }
    field = fields.get(service)
    if not field:
        return False, "none"
    has_user = bool((user.get(field) or "").strip())
    admin = {
        "elevenlabs": os.environ.get("ELEVENLABS_API_KEY", "").strip(),
        "did": os.environ.get("D_ID_API_KEY", "").strip(),
        "fal": os.environ.get("FAL_KEY", "").strip(),
    }
    has_admin = bool(admin.get(service))
    if has_user:
        return True, "you"
    if has_admin:
        return True, "admin"
    return False, "none"


def _llm_available() -> bool:
    return bool(os.environ.get("EMERGENT_LLM_KEY", "").strip())


def _ollama_status(probe: dict | None, companion: dict | None) -> dict:
    """Companion probe, then the Ollama this process is already using."""
    from local_inference import ollama_base_url, ollama_ready

    return describe_ollama(
        probe,
        companion,
        live_ready=lambda: ollama_ready(timeout=1.5),
        live_url=ollama_base_url(),
    )


def _vision_host_url(user: dict, probe: dict | None) -> str:
    """Host that Share Screen / complete_vision will actually call."""
    from llm_provider import ollama_base_url, prefer_local
    from studio_compute import resolve_ollama_url

    if prefer_local():
        return ollama_base_url()
    resolved = resolve_ollama_url(user)
    if resolved:
        return resolved
    block = (probe or {}).get("ollama") if isinstance(probe, dict) else None
    if isinstance(block, dict) and str(block.get("url") or "").strip():
        return str(block.get("url") or "").strip().rstrip("/")
    return ollama_base_url()


def _probe_models_for_host(probe: dict | None, host: str) -> list[str]:
    block = (probe or {}).get("ollama") if isinstance(probe, dict) else None
    if not isinstance(block, dict):
        return []
    probe_url = str(block.get("url") or "").strip().rstrip("/")
    if probe_url and host and probe_url != host.rstrip("/"):
        return []
    names: list[str] = []
    for item in block.get("models") or []:
        name = str(item.get("name") if isinstance(item, dict) else item or "").strip()
        if name:
            names.append(name)
    return names


def _local_vision_models(user: dict, probe: dict | None) -> list[str]:
    """Installed tags on the same Ollama host that vision inference uses."""
    host = _vision_host_url(user, probe)
    live = list_ollama_models(host)
    if live:
        return live
    return _probe_models_for_host(probe, host)


def _vision_readiness(chosen_backend: str, user: dict, cloud: dict, companion: dict, probe: dict | None) -> dict:
    """Local Share Screen vision wins over a missing hosted key."""
    from llm_provider import ollama_vision_model, prefer_local

    block = _ollama_status(probe, companion)
    models = _local_vision_models(user, probe if isinstance(probe, dict) else companion)
    local = local_vision_status(
        models,
        preferred=ollama_vision_model(),
        ollama_ready=bool(block.get("ready")),
        ollama_detail=str(block.get("detail") or ""),
    )
    pick = (chosen_backend or "auto").strip() or "auto"
    if pick == "cloud_claude":
        ready = _llm_available()
        return {
            "effective": "cloud_claude",
            "ready": ready,
            "detail": "Optional hosted vision" if ready else "Local Ollama vision is the Share Screen path. Hosted vision stays optional.",
            "model": "",
        }
    if local.get("ready"):
        return {
            "effective": "ollama",
            "ready": True,
            "detail": str(local.get("detail") or ""),
            "model": str(local.get("model") or ""),
        }
    if pick == "ollama" or prefer_local():
        return {
            "effective": "ollama",
            "ready": False,
            "detail": str(local.get("detail") or block.get("detail") or "Ollama vision on dedicated PC"),
            "model": "",
        }
    ready = _llm_available()
    return {
        "effective": "cloud_claude" if pick == "auto" else pick,
        "ready": ready,
        "detail": "Optional hosted vision" if ready else "Local Ollama vision is the Share Screen path. Hosted vision stays optional.",
        "model": "",
    }


def _feature_readiness(
    feature_id: str,
    chosen_backend: str,
    user: dict,
    cloud: dict,
    companion: dict,
    *,
    eff: dict | None = None,
) -> dict:
    """Whether the selected backend can run right now + what it resolves to."""
    probe = companion if companion.get("connected") else runtime_probe_from_user(user)
    probe = effective_runtime_probe(user, probe if isinstance(probe, dict) else None)
    if not isinstance(eff, dict):
        eff = effective_model_map(user, probe if isinstance(probe, dict) else None)

    if feature_id == "stt":
        effective = resolve_stt_backend({feature_id: chosen_backend, **eff}, probe)
        if effective == "local_whisper":
            ready = bool((companion.get("whisper") or {}).get("ready"))
            detail = (companion.get("whisper") or {}).get("detail") or "Provision Whisper on the dedicated PC"
        else:
            ready = _llm_available()
            detail = cloud.get("cloud_whisper", {}).get("detail") or "Cloud STT unavailable"
    elif feature_id == "tts":
        effective = str(eff.get("tts") or "") or resolve_tts_backend(
            {feature_id: chosen_backend, **eff},
            probe,
            has_voice_clone=bool((user.get("elevenlabs_voice_id") or "").strip()),
        )
        if effective == "elevenlabs":
            key_ok, src = _user_key_configured(user, "elevenlabs")
            has_voice = bool((user.get("elevenlabs_voice_id") or "").strip())
            ready = key_ok and has_voice
            if not key_ok:
                detail = "Add your ElevenLabs key below (or use OpenAI/local Piper)"
            elif not has_voice:
                detail = "ElevenLabs key OK — clone a voice in Settings → Voice"
            else:
                detail = f"Ready ({src} key, voice cloned)"
        elif effective == "voicebox":
            ready = bool((companion.get("voicebox") or {}).get("ready"))
            detail = (companion.get("voicebox") or {}).get("detail") or "Start Voicebox on this PC, then Probe"
        elif effective == "qwen3_tts":
            ready = bool((companion.get("qwen3_tts") or {}).get("ready"))
            detail = (companion.get("qwen3_tts") or {}).get("detail") or "Start Qwen3-TTS (OpenAI-compatible) on this PC, then Probe"
        elif effective == "local_piper":
            ready = bool((companion.get("piper") or {}).get("ready"))
            detail = (companion.get("piper") or {}).get("detail") or "Provision Piper on the dedicated PC"
        else:
            ready = _llm_available()
            detail = "OpenAI TTS via hosted key" if ready else "No hosted LLM key on server"
    elif feature_id == "twin":
        effective = resolve_twin_backend({feature_id: chosen_backend, **eff}, probe, user=user)
        if effective == "ollama":
            block = _ollama_status(probe, companion)
            ready = bool(block.get("ready"))
            detail = block.get("detail") or "Start Ollama on the dedicated PC"
        else:
            ready = _llm_available()
            detail = "Claude via hosted key" if ready else "No hosted LLM key — use Ollama locally"
    elif feature_id == "vision":
        vision = _vision_readiness(chosen_backend, user, cloud, companion, probe if isinstance(probe, dict) else None)
        effective = str(vision.get("effective") or chosen_backend)
        ready = bool(vision.get("ready"))
        detail = str(vision.get("detail") or "")
        vision_model = str(vision.get("model") or "")
    elif feature_id == "avatar":
        effective = resolve_avatar_backend(
            {feature_id: chosen_backend, **eff},
            probe,
            has_did=_user_key_configured(user, "did")[0],
        )
        if effective == "latentsync":
            ready = bool((companion.get("latentsync") or {}).get("ready"))
            detail = (companion.get("latentsync") or {}).get("detail") or "Start LatentSync on this PC, then Probe"
        elif effective == "musetalk":
            ready = bool((companion.get("musetalk") or {}).get("ready"))
            detail = (companion.get("musetalk") or {}).get("detail") or "Start MuseTalk on this PC, then Probe"
        elif effective == "did":
            ready, src = _user_key_configured(user, "did")
            detail = f"D-ID ready ({src})" if ready else "Add D-ID key below"
        else:
            ready = True
            detail = "Portrait + waveform (no third-party key)"
    else:
        effective = chosen_backend
        ready = True
        detail = ""

    if feature_id != "vision":
        vision_model = ""

    cred = None
    cred_backend = chosen_backend if chosen_backend != "auto" else effective
    if cred_backend in BACKEND_CREDENTIALS:
        cred_meta = credential_for_backend(cred_backend)
    elif chosen_backend in BACKEND_CREDENTIALS:
        cred_meta = credential_for_backend(chosen_backend)
    else:
        cred_meta = None

    if cred_meta:
        svc = cred_meta["service"]
        configured, source = _user_key_configured(user, svc)
        credential = {
            **cred_meta,
            "configured": configured,
            "source": source,
        }
    else:
        credential = None

    payload = {
        "effective": effective,
        "ready": ready,
        "detail": detail,
        "credential": credential,
        "needs_companion": chosen_backend
        in {
            "local_whisper",
            "local_piper",
            "ollama",
            "voicebox",
            "qwen3_tts",
            "latentsync",
            "musetalk",
            "auto",
        }
        and feature_id in {"stt", "tts", "twin", "vision", "avatar"},
    }
    if feature_id == "vision" and vision_model:
        payload["model"] = vision_model
    return payload


@router.get("/models")
async def get_models(user: dict = Depends(get_studio_user)):
    chosen = _user_models(user)
    cloud = _probe_cloud(user)
    device = await resolve_compute_device(db, user)
    companion = _companion_probe(device)
    compute = _user_compute(user)
    merged_probe = effective_runtime_probe(
        user, companion if companion.get("connected") else runtime_probe_from_user(user)
    )
    # Resolve once. Each feature used to re-enter TTS routing and, on a Twin
    # Box, log the expected cloud-speech refusal several times per GET.
    eff = effective_model_map(user, merged_probe)
    features = []
    for spec in FEATURE_MODELS:
        backends = []
        for b in spec["backends"]:
            avail = True
            detail = ""
            if b["id"] in cloud:
                avail = bool(cloud[b["id"]]["available"])
                detail = cloud[b["id"]]["detail"]
            elif b["id"] == "local_whisper":
                avail = bool((companion.get("whisper") or {}).get("ready"))
                detail = (companion.get("whisper") or {}).get("detail") or "needs provision on the PC"
            elif b["id"] == "local_piper":
                avail = bool((companion.get("piper") or {}).get("ready"))
                detail = (companion.get("piper") or {}).get("detail") or "needs provision on the PC"
            elif b["id"] == "voicebox":
                avail = bool((companion.get("voicebox") or {}).get("ready"))
                detail = (companion.get("voicebox") or {}).get("detail") or "install Voicebox MSI/Docker, then Probe"
            elif b["id"] == "qwen3_tts":
                avail = bool((companion.get("qwen3_tts") or {}).get("ready"))
                detail = (companion.get("qwen3_tts") or {}).get("detail") or "install Qwen3-TTS (pip/Docker), then Probe"
            elif b["id"] == "latentsync":
                avail = bool((companion.get("latentsync") or {}).get("ready"))
                detail = (companion.get("latentsync") or {}).get("detail") or "start LatentSync, then Probe"
            elif b["id"] == "musetalk":
                avail = bool((companion.get("musetalk") or {}).get("ready"))
                detail = (companion.get("musetalk") or {}).get("detail") or "start MuseTalk, then Probe"
            elif b["id"] == "ollama":
                block = _ollama_status(merged_probe, companion)
                avail = bool(block.get("ready"))
                detail = block.get("detail") or "Ollama not detected"
            cred_meta = credential_for_backend(b["id"])
            backends.append(
                {
                    **b,
                    "available": avail,
                    "detail": detail,
                    "needs_key": bool(cred_meta),
                    "credential_service": cred_meta["service"] if cred_meta else None,
                }
            )
        status = _feature_readiness(
            spec["id"], chosen[spec["id"]], user, cloud, companion, eff=eff
        )
        artifact = spec["local_artifact"]
        if spec["id"] == "vision":
            artifact = status.get("model") or artifact
        features.append(
            {
                "id": spec["id"],
                "label": spec["label"],
                "purpose": spec["purpose"],
                "selected": chosen[spec["id"]],
                "local_artifact": artifact,
                "backends": backends,
                "status": status,
            }
        )
    return {
        "features": features,
        "map": chosen,
        "effective": eff,
        "companion": companion,
        "compute": compute,
        "compute_device_id": device.get("device_id") if device else None,
        "hosted_llm": _llm_available(),
        "updated_at": user.get("studio_models_updated_at"),
        "model_tiers": model_tier_catalog(),
        "chat_first": chat_first_catalog(),
    }


class ModelMapUpdate(BaseModel):
    map: dict[str, str]


@router.put("/models")
async def put_models(payload: ModelMapUpdate, user: dict = Depends(get_studio_user)):
    current = _user_models(user)
    merged = clamp_model_map({**current, **payload.map})
    now = _now_iso()
    await db.users.update_one(
        {"user_id": user["user_id"]},
        {"$set": {"studio_models": merged, "studio_models_updated_at": now}},
    )
    return {"map": merged, "updated_at": now}


class FeatureBackendUpdate(BaseModel):
    backend: str


@router.patch("/models/{feature_id}")
async def patch_feature_backend(
    feature_id: str,
    payload: FeatureBackendUpdate,
    user: dict = Depends(get_studio_user),
):
    """Change one feature backend without touching the others."""
    allowed = backends_for_feature(feature_id)
    if not allowed:
        raise HTTPException(status_code=404, detail="Unknown feature")
    backend = (payload.backend or "").strip()
    if backend not in allowed:
        raise HTTPException(status_code=400, detail=f"Invalid backend for {feature_id}")
    current = _user_models(user)
    current[feature_id] = backend
    merged = clamp_model_map(current)
    now = _now_iso()
    await db.users.update_one(
        {"user_id": user["user_id"]},
        {"$set": {"studio_models": merged, "studio_models_updated_at": now}},
    )
    return {"feature_id": feature_id, "backend": merged[feature_id], "map": merged, "updated_at": now}


@router.post("/models/{feature_id}/test")
async def test_feature_backend(feature_id: str, user: dict = Depends(get_studio_user)):
    """Live check: can this feature run with the current backend selection?"""
    allowed = backends_for_feature(feature_id)
    if not allowed:
        raise HTTPException(status_code=404, detail="Unknown feature")
    chosen = _user_models(user)
    cloud = _probe_cloud(user)
    device = await db.companion_devices.find_one(
        {"user_id": user["user_id"], "revoked": {"$ne": True}},
        {"_id": 0},
        sort=[("last_seen", -1)],
    )
    companion = _companion_probe(device)
    status = _feature_readiness(feature_id, chosen[feature_id], user, cloud, companion)
    return {
        "feature_id": feature_id,
        "selected": chosen[feature_id],
        "ok": bool(status["ready"]),
        "effective": status["effective"],
        "detail": status["detail"],
        "credential": status.get("credential"),
    }


async def _queue_provision(user: dict, features: list[str]) -> dict:
    device = await resolve_compute_device(db, user)
    if not device:
        raise HTTPException(
            status_code=409,
            detail="No companion PC is registered. Open Heirloom on the dedicated machine first.",
        )
    chosen = _user_models(user)
    import uuid

    cmd_id = f"cmd_prov_{uuid.uuid4().hex[:10]}"
    now = _now_iso()
    target_id = device.get("device_id") or compute_target_device_id(user)
    doc = {
        "cmd_id": cmd_id,
        "user_id": user["user_id"],
        "kind": "provision_models",
        "payload": {
            "features": features,
            "map": chosen,
            "target_device_id": target_id,
        },
        "status": "queued",
        "result": None,
        "created_at": now,
        "completed_at": None,
    }
    await db.companion_commands.insert_one(doc)
    return {
        "queued": True,
        "cmd_id": cmd_id,
        "features": features,
        "hint": "The dedicated PC will download models on the next poll (~3s).",
    }


@router.post("/models/{feature_id}/provision")
async def provision_feature(feature_id: str, user: dict = Depends(get_studio_user)):
    """Provision local artifacts for a single feature (stt/twin/vision → Whisper+Ollama, etc.)."""
    known = {f["id"] for f in FEATURE_MODELS}
    if feature_id not in known:
        raise HTTPException(status_code=404, detail="Unknown feature")
    return await _queue_provision(user, [feature_id])


class ProvisionReq(BaseModel):
    features: Optional[list[str]] = None  # default: all that are set to auto/local


@router.post("/models/provision")
async def provision_models(payload: ProvisionReq, user: dict = Depends(get_studio_user)):
    """Queue a provision_models command on the companion. The desktop app
    downloads Whisper / talks to Ollama / writes the runtime probe. No
    interactive key-paste required for local backends."""
    chosen = _user_models(user)
    wanted = payload.features or [
        fid for fid, backend in chosen.items() if backend in {"auto", "local_whisper", "local_piper", "ollama"}
    ]
    return await _queue_provision(user, wanted)


# ---------- First-run setup (desktop + web) ----------
class FirstRunUpdate(BaseModel):
    space_profile: Optional[str] = None
    install_profile: Optional[str] = None
    vendor_email: Optional[str] = None
    prefer_local: Optional[bool] = None
    phone_features: Optional[list[str]] = None
    complete: Optional[bool] = None
    dedicated_consent: Optional[bool] = None
    vault_drive: Optional[str] = None
    start_with_windows: Optional[bool] = None
    power_plan_consent: Optional[bool] = None
    warm_engines: Optional[bool] = None
    live_listen_default: Optional[bool] = None
    branding_dedicated: Optional[bool] = None
    coach_dismissed: Optional[bool] = None


def _pair_origin(request: Request) -> str:
    return (
        os.environ.get("PUBLIC_FRONTEND_URL")
        or os.environ.get("PUBLIC_BACKEND_URL")
        or str(request.base_url).rstrip("/")
    ).rstrip("/")


async def _twin_setup_progress(user: dict) -> dict:
    """Owner Twin setup checklist. Never called from the heir portal."""
    setup = _user_setup(user)
    photo_count = await db.photos.count_documents(
        {"user_id": user["user_id"], "is_deleted": {"$ne": True}}
    )
    rows = await db.avatar_images.find(
        {"user_id": user["user_id"], "is_deleted": {"$ne": True}},
        {"_id": 0, "angle": 1},
    ).to_list(length=60)
    angles = {str(r.get("angle") or "") for r in rows}
    return build_twin_setup_progress(
        voice_id=user.get("elevenlabs_voice_id") or "",
        voice_name=user.get("elevenlabs_voice_name") or "",
        photo_count=int(photo_count or 0),
        avatar_angles=angles,
        avatar_source_url=user.get("avatar_source_url") or "",
        coach_dismissed=bool(setup.get("coach_dismissed")),
        coach_dismissed_at=setup.get("coach_dismissed_at"),
    )


@router.get("/first-run")
async def get_first_run(user: dict = Depends(get_studio_user)):
    setup = _user_setup(user)
    profile = space_profile(setup["space_profile"])
    devices = await db.companion_devices.find(
        {"user_id": user["user_id"], "revoked": {"$ne": True}},
        {"_id": 0, "device_token": 0},
    ).sort("created_at", -1).to_list(length=20)
    phones = [d for d in devices if (d.get("kind") or "pc") == "phone"]
    pcs = [d for d in devices if (d.get("kind") or "pc") != "phone"]
    keys = {
        "elevenlabs": bool((user.get("elevenlabs_api_key") or "").strip()),
        "did": bool((user.get("d_id_api_key") or "").strip()),
        "fal": bool((user.get("fal_api_key") or "").strip()),
    }
    catalog = setup_catalog()
    email = setup.get("vendor_email") or ""
    handoffs = {
        svc["id"]: vendor_handoff(svc["id"], email) for svc in catalog["cloud_services"]
    }
    progress = await _twin_setup_progress(user)
    return {
        "settings": setup,
        "catalog": catalog,
        "handoffs": handoffs,
        "space_profile": profile,
        "keys": keys,
        "pcs": pcs,
        "phones": phones,
        "compute": _user_compute(user),
        "progress": progress,
        "updated_at": user.get("studio_setup_updated_at"),
    }


@router.get("/first-run/progress")
async def get_first_run_progress(user: dict = Depends(get_studio_user)):
    """Lightweight Twin setup checklist for the shell reminder panel."""
    return await _twin_setup_progress(user)


@router.get("/first-run/handoff/{service_id}")
async def get_vendor_handoff(service_id: str, user: dict = Depends(get_studio_user)):
    setup = _user_setup(user)
    handoff = vendor_handoff(service_id, setup.get("vendor_email") or "")
    if not handoff:
        raise HTTPException(status_code=404, detail="Unknown vendor")
    return handoff


class CoachObserve(BaseModel):
    service_id: str
    current_step: str
    image_b64: Optional[str] = None


@router.post("/first-run/coach/observe")
async def observe_vendor_coach(payload: CoachObserve, user: dict = Depends(get_studio_user)):
    """Classify a first-run screenshot. Never returns extracted secrets."""
    handoff = vendor_handoff(payload.service_id, _user_setup(user).get("vendor_email") or "")
    if not handoff:
        raise HTTPException(status_code=404, detail="Unknown vendor")
    step = (payload.current_step or "").strip() or "create_account"
    if step not in COACH_STEPS:
        step = "create_account"
    image = (payload.image_b64 or "").strip()
    if not image:
        return observe_result(
            current_step=step,
            scene="unknown",
            hint="Open Heirloom on the dedicated PC after models install so it can watch the screen.",
            watching=False,
        )
    return await classify_vendor_screen(
        image_b64=image,
        service_label=handoff["label"],
        current_step=step,
    )


@router.put("/first-run")
async def put_first_run(payload: FirstRunUpdate, user: dict = Depends(get_studio_user)):
    current = _user_setup(user)
    patch = payload.model_dump(exclude_none=True)
    if payload.coach_dismissed is True:
        patch["coach_dismissed_at"] = _now_iso()
    elif payload.coach_dismissed is False:
        patch["coach_dismissed_at"] = None
    merged = clamp_setup({**current, **patch})
    now = _now_iso()
    sets: dict = {"studio_setup": merged, "studio_setup_updated_at": now}
    if merged["prefer_local"]:
        sets["studio_compute"] = clamp_compute({"mode": "local"})
        sets["studio_compute_updated_at"] = now
    profile = space_profile(merged["space_profile"])
    await db.users.update_one({"user_id": user["user_id"]}, {"$set": sets})
    progress = await _twin_setup_progress({**user, "studio_setup": merged})
    return {"settings": merged, "space_profile": profile, "progress": progress, "updated_at": now}


@router.post("/first-run/complete")
async def complete_first_run(user: dict = Depends(get_studio_user)):
    """Mark first-run done and queue local model downloads for the space profile."""
    setup = _user_setup(user)
    setup["complete"] = True
    setup = clamp_setup(setup)
    now = _now_iso()
    profile = space_profile(setup["space_profile"])
    sets = {
        "studio_setup": setup,
        "studio_setup_updated_at": now,
        "setup_complete": True,
        "setup_completed_at": now,
    }
    if setup["prefer_local"]:
        sets["studio_compute"] = clamp_compute({"mode": "local"})
    await db.users.update_one({"user_id": user["user_id"]}, {"$set": sets})
    provision = None
    try:
        provision = await _queue_provision(user, provision_features(setup["space_profile"]))
    except HTTPException as exc:
        if exc.status_code != 409:
            raise
        provision = {
            "queued": False,
            "hint": "No companion PC yet — open the desktop app so models can download locally.",
            "features": list(profile["provision_features"]),
        }
    return {
        "settings": setup,
        "provision": provision,
        "space_profile": profile,
        "progress": await _twin_setup_progress({**user, "studio_setup": setup}),
    }


@router.post("/first-run/pair")
async def create_phone_pair(request: Request, user: dict = Depends(get_studio_user)):
    """Issue a short-lived code the phone types (or opens via /pair?code=)."""
    import secrets

    code = f"{secrets.randbelow(1_000_000):06d}"
    now = datetime.now(timezone.utc)
    expires = now.timestamp() + 15 * 60
    doc = {
        "code": code,
        "user_id": user["user_id"],
        "status": "pending",
        "created_at": now.isoformat(),
        "expires_at": datetime.fromtimestamp(expires, tz=timezone.utc).isoformat(),
    }
    await db.pairing_codes.delete_many({"user_id": user["user_id"], "status": "pending"})
    await db.pairing_codes.insert_one(doc)
    origin = _pair_origin(request)
    url = f"{origin}/pair?code={code}"
    return {"code": code, "url": url, "expires_at": doc["expires_at"]}


@router.get("/first-run/pair/{code}")
async def get_phone_pair(code: str, user: dict = Depends(get_studio_user)):
    doc = await db.pairing_codes.find_one(
        {"code": code.strip(), "user_id": user["user_id"]},
        {"_id": 0},
    )
    if not doc:
        raise HTTPException(status_code=404, detail="Unknown pairing code")
    return doc


class PairClaim(BaseModel):
    code: str
    name: str = "My phone"
    phone_features: Optional[list[str]] = None


@router.post("/first-run/pair/claim")
async def claim_phone_pair(payload: PairClaim, user: dict = Depends(get_current_user)):
    """Phone (logged into the same Heirloom account) claims the code."""
    import uuid
    import secrets as _secrets

    code = (payload.code or "").strip()
    doc = await db.pairing_codes.find_one({"code": code, "status": "pending"})
    if not doc:
        raise HTTPException(status_code=404, detail="Code expired or already used")
    exp = doc.get("expires_at") or ""
    if exp < _now_iso():
        await db.pairing_codes.update_one({"code": code}, {"$set": {"status": "expired"}})
        raise HTTPException(status_code=410, detail="Pairing code expired")
    if doc["user_id"] != user["user_id"]:
        raise HTTPException(status_code=403, detail="Sign in with the same Heirloom email as the PC")

    setup = _user_setup(user)
    feats = payload.phone_features if payload.phone_features is not None else setup["phone_features"]
    merged_setup = clamp_setup({**setup, "phone_features": feats})
    device_id = f"dev_{uuid.uuid4().hex[:10]}"
    token = "comp_" + _secrets.token_urlsafe(32)
    now = _now_iso()
    device = {
        "device_id": device_id,
        "user_id": user["user_id"],
        "name": (payload.name or "My phone")[:80],
        "kind": "phone",
        "device_token": token,
        "phone_features": merged_setup["phone_features"],
        "revoked": False,
        "created_at": now,
        "last_seen": now,
    }
    await db.companion_devices.insert_one(device)
    merged_setup["paired_phone_id"] = device_id
    await db.users.update_one(
        {"user_id": user["user_id"]},
        {"$set": {"studio_setup": merged_setup, "studio_setup_updated_at": now}},
    )
    await db.pairing_codes.update_one(
        {"code": code},
        {"$set": {"status": "claimed", "device_id": device_id, "claimed_at": now}},
    )
    return {
        "ok": True,
        "device_id": device_id,
        "name": device["name"],
        "phone_features": merged_setup["phone_features"],
        "settings": merged_setup,
    }
