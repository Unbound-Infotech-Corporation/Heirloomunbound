"""FastAPI entrypoint for the Digital Heirloom / AI Twin app."""
import asyncio
import logging
import os

# Sentry must initialise BEFORE FastAPI/app imports so it instruments correctly.
# Quiet no-op if SENTRY_DSN isn't set — keeps dev/test environments clean.
_SENTRY_DSN = os.environ.get("SENTRY_DSN", "").strip()
if _SENTRY_DSN:
    import sentry_sdk

    sentry_sdk.init(
        dsn=_SENTRY_DSN,
        environment=os.environ.get("SENTRY_ENVIRONMENT", "preview"),
        # Low sample rate keeps Heirloom comfortably inside the free tier.
        traces_sample_rate=float(os.environ.get("SENTRY_TRACES_RATE", "0.05")),
        profiles_sample_rate=float(os.environ.get("SENTRY_PROFILES_RATE", "0.0")),
        send_default_pii=True,  # includes user_id we set via set_user
        # Drop noise — health checks pollute the dashboard otherwise.
        before_send=lambda event, _hint: (
            None
            if (event.get("request", {}) or {}).get("url", "").endswith(("/api/health", "/api/health/ping"))
            else event
        ),
        attach_stacktrace=True,
    )

from fastapi import APIRouter, FastAPI

from box_health import health_payload
from starlette.middleware.cors import CORSMiddleware

from deps import db  # noqa: F401  -- ensures Mongo client is initialised early
from db_indexes import ensure_indexes
from routers import (
    archive,
    abilities,
    approvals,
    assignments,
    assistants,
    clone_desk,
    clone_learning,
    live_control,
    assist_live,
    auth,
    photo_story,
    avatar,
    avatar_studio,
    big_update,
    billing,
    brain,
    capture,
    caretaker,
    companion,
    connectors,
    dashboard,
    dashboard_extra,
    desktop,
    email as email_router,
    fulfillment,
    heir_portal,
    heirs,
    interviewer,
    lab,
    letters,
    live,
    life_story,
    mobile,
    twilio_line,
    local_skills,
    memory,
    memory_loop,
    music,
    nudges,
    oauth,
    observer,
    onboarding,
    owner,
    owner_style,
    personality,
    personas,
    phone,
    photos,
    presence,
    reminders,
    rooms,
    skills,
    social_import,
    sources,
    studio,
    support,
    twin,
    user_keys,
    vault,
    voice,
    voice_clone,
    vr_setup,
    would_say,
)
from storage import init_storage

logging.basicConfig(level=logging.INFO, format="%(asctime)s - %(name)s - %(levelname)s - %(message)s")
logger = logging.getLogger(__name__)

app = FastAPI(title="Digital Heirloom — AI Twin", version="0.3.0")


@app.on_event("startup")
async def _startup():
    from llm_provider import install_box_guard

    install_box_guard()
    init_storage()
    await ensure_indexes()
    try:
        from byo_secrets import migrate_users

        migrated = await migrate_users(db.users)
        if migrated.get("reason"):
            logger.info(
                "BYO key migration skipped (%s). Existing keys were left unchanged.",
                migrated["reason"],
            )
        else:
            logger.info("BYO key migration updated %s user documents.", migrated.get("updated", 0))
    except Exception as exc:  # noqa: BLE001
        logger.warning("BYO key migration failed: %s", type(exc).__name__)

    async def _letter_delivery_loop():
        # Deliver date-triggered sealed letters shortly after their day arrives.
        from routers.letters import deliver_due_letters
        while True:
            try:
                await deliver_due_letters()
            except Exception as exc:  # noqa: BLE001
                logging.getLogger("server").warning("letter delivery loop error: %s", exc)
            await asyncio.sleep(900)  # every 15 minutes

    app.state.letter_task = asyncio.create_task(_letter_delivery_loop())

    async def _standing_routines_loop():
        from standing_routines import run_routines_for_enabled_users
        while True:
            try:
                await run_routines_for_enabled_users(db)
            except Exception as exc:  # noqa: BLE001
                logging.getLogger("server").warning("standing routines loop error: %s", exc)
            await asyncio.sleep(1800)  # every 30 minutes

    app.state.routines_task = asyncio.create_task(_standing_routines_loop())

    async def _clone_learning_loop():
        # Quiet-hour pass for open knowledge gaps. Same startup scheduler as
        # standing routines. It does not run a clone routine by itself.
        from routers.clone_learning import sweep_due
        while True:
            try:
                await sweep_due(db)
            except Exception as exc:  # noqa: BLE001
                logging.getLogger("server").warning("clone learning loop error: %s", type(exc).__name__)
            await asyncio.sleep(900)

    app.state.learning_task = asyncio.create_task(_clone_learning_loop())

    async def _preload_local_model():
        # A recreated Ollama needed ~56s before the first 14b token. Warm it
        # in the background. Twin Box only; a remote brain URL is not called.
        try:
            from brain_council import preload_configured_local_model

            await preload_configured_local_model()
        except Exception as exc:  # noqa: BLE001
            logger.info("local model preload skipped: %s", type(exc).__name__)

    app.state.preload_task = asyncio.create_task(_preload_local_model())


api_router = APIRouter(prefix="/api")


@api_router.get("/")
async def root():
    return {"app": "digital-heirloom", "status": "ok"}


@api_router.get("/health")
async def health():
    """Liveness for the Twin Box and the studio status bar. No secrets."""
    return health_payload()


@api_router.get("/health/ping")
async def health_ping():
    return {"status": "ok"}


@api_router.get("/box/ca")
async def box_ca():
    """Caddy's local root, so a Windows client can pin it. Public by design."""
    from pathlib import Path

    from fastapi import HTTPException
    from fastapi.responses import Response

    from box_owner import box_mode

    if not box_mode():
        raise HTTPException(status_code=404, detail="Not found")
    root = (os.environ.get("HEIRLOOM_DATA_ROOT") or "/var/lib/heirloom").strip() or "/var/lib/heirloom"
    default = str(Path(root) / "caddy" / "caddy" / "pki" / "authorities" / "local" / "root.crt")
    path = Path((os.environ.get("HEIRLOOM_CADDY_ROOT") or default).strip() or default)
    try:
        pem = path.read_text(encoding="utf-8")
    except OSError:
        raise HTTPException(status_code=404, detail="The box certificate is not ready yet") from None
    if "BEGIN CERTIFICATE" not in pem:
        raise HTTPException(status_code=404, detail="The box certificate is not ready yet")
    return Response(content=pem, media_type="application/x-pem-file")


@api_router.get("/build")
async def build_info():
    """What this live API can bake into HeirloomDesktop.zip.

    Production Emergent can lag GitHub. `features` missing first-run means
    Local PC download is an older desktop — deploy origin/main, then re-download.
    """
    from product_info import git_sha, product_version

    sha = git_sha()
    version = product_version()
    return {
        "app": "digital-heirloom",
        "status": "ok",
        "desktop_version": version,
        "git_sha": sha,
        "features": [
            "studio",
            "first-run",
            "vendor-coach",
            "winui-native",
            "phone-twin",
            "rooms",
            "clones",
            "rooms-vr",
            "setup-center",
            "smart-home",
            "writing-assistant",
            "code-workspace",
        ],
        "has_studio_first_run": True,
        "primary_windows_product": "winui",
        "legacy_pyside_package": "/api/companion/desktop-package",
        "winui_manifest": "/api/companion/winui",
    }


api_router.include_router(auth.router)
api_router.include_router(archive.router)
api_router.include_router(abilities.router)
api_router.include_router(photo_story.router)
api_router.include_router(interviewer.router)
api_router.include_router(voice.router)
api_router.include_router(voice_clone.router)
api_router.include_router(twin.router)
api_router.include_router(social_import.router)
api_router.include_router(skills.router)
api_router.include_router(heirs.router)
api_router.include_router(dashboard.router)
api_router.include_router(dashboard_extra.router)
api_router.include_router(photos.router)
api_router.include_router(companion.router)
api_router.include_router(capture.router)
api_router.include_router(reminders.router)
api_router.include_router(onboarding.router)
api_router.include_router(sources.router)
api_router.include_router(lab.router)
api_router.include_router(observer.router)
api_router.include_router(assist_live.router)
api_router.include_router(presence.router)
api_router.include_router(letters.router)
api_router.include_router(heir_portal.router)
api_router.include_router(personality.router)
api_router.include_router(personas.router)
api_router.include_router(assistants.router)
api_router.include_router(clone_learning.router)
api_router.include_router(clone_desk.router)
api_router.include_router(live_control.router)
api_router.include_router(caretaker.router)
api_router.include_router(owner_style.router)
api_router.include_router(assignments.router)
api_router.include_router(approvals.router)
api_router.include_router(connectors.router)
api_router.include_router(local_skills.router)
api_router.include_router(life_story.router)
api_router.include_router(mobile.router)
api_router.include_router(twilio_line.router)
api_router.include_router(vr_setup.router)
api_router.include_router(rooms.router)
api_router.include_router(phone.router)
api_router.include_router(nudges.router)
api_router.include_router(memory.router)
api_router.include_router(memory_loop.router)
api_router.include_router(brain.router)
api_router.include_router(would_say.router)
api_router.include_router(music.router)
api_router.include_router(billing.router)
api_router.include_router(fulfillment.router)
api_router.include_router(avatar.router)
api_router.include_router(email_router.router)
api_router.include_router(oauth.router)
api_router.include_router(desktop.router)
api_router.include_router(owner.router)
api_router.include_router(vault.router)
api_router.include_router(live.router)
api_router.include_router(avatar_studio.router)
api_router.include_router(user_keys.router)
api_router.include_router(studio.router)
api_router.include_router(support.router)
api_router.include_router(big_update.setup_router)
api_router.include_router(big_update.home_router)
api_router.include_router(big_update.writing_router)
api_router.include_router(big_update.code_router)
api_router.include_router(big_update.assist_router)

app.include_router(api_router)


# -------- Sentry debug endpoint --------
@app.get("/api/_sentry/debug")
async def _sentry_debug(secret: str = ""):
    """Triggers a deliberate ZeroDivisionError so we can confirm Sentry capture
    is wired correctly. Requires the secret env var to prevent random hits."""
    expected = os.environ.get("SENTRY_DEBUG_SECRET", "").strip()
    if not expected or secret != expected:
        return {"ok": False, "hint": "set SENTRY_DEBUG_SECRET and pass ?secret="}
    1 / 0  # noqa: B018 — this is the point


# -------- CORS: explicit allowlist + regex (security: SEC-001) --------
def _cors_allowed_origins() -> list[str]:
    """Build a strict origin allowlist from env. Never returns '*' when credentials are enabled."""
    raw = os.environ.get("CORS_ORIGINS", "")
    items = [o.strip() for o in raw.split(",") if o.strip() and o.strip() != "*"]
    # Always derive from PUBLIC_BACKEND_URL (since the app is single-origin: frontend = backend host)
    public = os.environ.get("PUBLIC_BACKEND_URL", "").strip().rstrip("/")
    if public and public not in items:
        items.append(public)
    return items


def _cors_origin_regex() -> str | None:
    """Allow Emergent preview origins. A Twin Box also allows private LAN HTTPS."""
    from box_cors import origin_regex

    return origin_regex()


_allowed = _cors_allowed_origins()
if _allowed:
    logger.info(f"CORS allowed origins (exact): {_allowed}")

app.add_middleware(
    CORSMiddleware,
    allow_credentials=True,
    allow_origins=_allowed,
    allow_origin_regex=_cors_origin_regex(),
    allow_methods=["*"],
    allow_headers=["*"],
)


@app.on_event("startup")
async def warm_box_embeddings():
    """Keep nomic-embed-text loaded on a Twin Box so the first recall is not a cold start."""
    if os.environ.get("HEIRLOOM_BOX") != "1":
        return
    from local_inference import warm_chat_model, warm_embed_model

    asyncio.create_task(warm_embed_model())
    asyncio.create_task(warm_chat_model())


@app.on_event("shutdown")
async def shutdown_db_client():
    task = getattr(app.state, "letter_task", None)
    if task:
        task.cancel()
    from deps import client
    client.close()


# Windows local box: no Caddy, so the API serves the web app (HEIRLOOM_WEB_DIR). Registered last.
from local_web import attach_web  # noqa: E402

attach_web(app)
