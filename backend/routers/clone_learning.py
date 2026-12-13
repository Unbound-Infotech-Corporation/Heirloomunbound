"""Owner APIs for clone history, knowledge gaps, and nightly learning."""
from __future__ import annotations

import logging

from typing import Any

from fastapi import APIRouter, Depends, HTTPException
from fastapi.responses import PlainTextResponse
from pydantic import BaseModel, Field

from clone_learning import LearningDesk, make_asker, make_search, production_web
from connectors import connectors_allowed
from deps import db, get_current_user

logger = logging.getLogger(__name__)

router = APIRouter(prefix="/clone-assistant/learning", tags=["clone-learning"])


def _owner_gate(user: dict) -> None:
    if user.get("account_status") == "refunded":
        raise HTTPException(status_code=403, detail="account_inactive")
    if not connectors_allowed(audience=user.get("audience") or "owner", heir_surface=bool(user.get("heir_surface"))):
        raise HTTPException(status_code=403, detail="owner_only")


class MongoLearningRepo:
    def __init__(self, database) -> None:
        self.db = database

    async def get_settings(self, user_id: str):
        return await self.db.clone_learning_settings.find_one({"user_id": user_id}, {"_id": 0})

    async def save_settings(self, doc: dict) -> None:
        body = {key: value for key, value in doc.items() if key != "_id"}
        await self.db.clone_learning_settings.update_one(
            {"user_id": body.get("user_id")},
            {"$set": body},
            upsert=True,
        )

    async def add_message(self, doc: dict) -> None:
        await self.db.clone_messages.insert_one(dict(doc))

    async def list_messages(self, user_id: str, clone_id):
        query: dict = {"user_id": user_id}
        if clone_id:
            query["clone_id"] = clone_id
        cursor = self.db.clone_messages.find(query, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=2000)

    async def delete_messages(self, user_id: str, ids: list[str]) -> None:
        if not ids:
            return
        await self.db.clone_messages.delete_many({"user_id": user_id, "message_id": {"$in": ids}})

    async def add_gap(self, doc: dict) -> None:
        await self.db.clone_knowledge_gaps.insert_one(dict(doc))

    async def list_gaps(self, user_id: str, clone_id):
        query: dict = {"user_id": user_id}
        if clone_id:
            query["clone_id"] = clone_id
        cursor = self.db.clone_knowledge_gaps.find(query, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=400)

    async def save_gap(self, doc: dict) -> None:
        body = {key: value for key, value in doc.items() if key != "_id"}
        await self.db.clone_knowledge_gaps.update_one(
            {"user_id": body.get("user_id"), "gap_id": body.get("gap_id")},
            {"$set": body},
            upsert=True,
        )

    async def add_memory(self, doc: dict) -> None:
        await self.db.clone_memories.insert_one(dict(doc))

    async def list_memories(self, user_id: str, clone_id):
        query: dict = {"user_id": user_id}
        if clone_id:
            query["clone_id"] = clone_id
        cursor = self.db.clone_memories.find(query, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=200)

    async def save_memory(self, doc: dict) -> None:
        body = {key: value for key, value in doc.items() if key != "_id"}
        await self.db.clone_memories.update_one(
            {"user_id": body.get("user_id"), "memory_id": body.get("memory_id")},
            {"$set": body},
        )

    async def add_audit(self, doc: dict) -> None:
        await self.db.clone_learning_audit.insert_one(dict(doc))

    async def list_audit(self, user_id: str):
        cursor = self.db.clone_learning_audit.find({"user_id": user_id}, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=400)

    async def add_spend(self, doc: dict) -> None:
        await self.db.clone_learning_spend.insert_one(dict(doc))

    async def list_spend(self, user_id: str):
        cursor = self.db.clone_learning_spend.find({"user_id": user_id}, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=400)

    async def add_digest(self, doc: dict) -> None:
        await self.db.clone_learning_digests.insert_one(dict(doc))

    async def latest_digest(self, user_id: str):
        cursor = self.db.clone_learning_digests.find({"user_id": user_id}, {"_id": 0}).sort("created_at", -1)
        rows = await cursor.to_list(length=1)
        return rows[0] if rows else None

    async def add_proposal(self, doc: dict) -> None:
        await self.db.clone_persona_proposals.insert_one(dict(doc))

    async def list_proposals(self, user_id: str):
        cursor = self.db.clone_persona_proposals.find({"user_id": user_id}, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=80)

    async def save_proposal(self, doc: dict) -> None:
        body = {key: value for key, value in doc.items() if key != "_id"}
        await self.db.clone_persona_proposals.update_one(
            {"user_id": body.get("user_id"), "proposal_id": body.get("proposal_id")},
            {"$set": body},
        )

    async def list_clones(self, user_id: str):
        cursor = self.db.twin_assistants.find({"user_id": user_id}, {"_id": 0}).sort("created_at", 1)
        return await cursor.to_list(length=24)

    async def update_clone(self, user_id: str, clone_id: str, fields: dict) -> None:
        await self.db.twin_assistants.update_one(
            {"user_id": user_id, "$or": [{"clone_id": clone_id}, {"assistant_id": clone_id}]},
            {"$set": fields},
        )

    async def list_user_ids(self) -> list[str]:
        values = await self.db.twin_assistants.distinct("user_id")
        return [str(item) for item in values if item]


def desk_for(user_id: str) -> LearningDesk:
    repo = MongoLearningRepo(db)
    return LearningDesk(
        repo,
        asker=make_asker(repo, user_id),
        web=production_web,
        search=make_search(repo, user_id),
    )


def _map(exc: Exception) -> HTTPException:
    if isinstance(exc, LookupError):
        return HTTPException(status_code=404, detail=str(exc))
    if isinstance(exc, ValueError):
        return HTTPException(status_code=400, detail=str(exc))
    return HTTPException(status_code=400, detail="Couldn't do that")


class SettingsBody(BaseModel):
    retention: str | None = None
    quiet_hour: int | None = None
    timezone: str | None = None
    autonomy: str | None = None
    global_daily_cents: int | None = None
    global_monthly_cents: int | None = None
    providers: Any = None


class FeedbackBody(BaseModel):
    clone_id: str
    message_id: str
    signal: str = "down"
    note: str = ""


class RunBody(BaseModel):
    clone_id: str = ""


class DecisionBody(BaseModel):
    decision: str = "approve"


class InputBody(BaseModel):
    clone_id: str
    text: str = Field(..., min_length=1, max_length=4000)
    channel: str = "text"


@router.get("/settings")
async def get_settings(user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        return await desk_for(user["user_id"]).view_settings(user["user_id"])
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc


@router.put("/settings")
async def put_settings(body: SettingsBody, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        return await desk_for(user["user_id"]).save(user["user_id"], body.model_dump(exclude_none=True))
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc


@router.get("/history")
async def history(clone_id: str = "", q: str = "", limit: int = 50, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        rows = await desk_for(user["user_id"]).search_history(user["user_id"], clone_id, q, limit)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return {"messages": rows}


@router.get("/history/export")
async def export_history(clone_id: str = "", format: str = "json", user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        body = await desk_for(user["user_id"]).export(user["user_id"], clone_id, format)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    if (format or "json").lower() == "text":
        return PlainTextResponse(body, media_type="text/plain")
    return PlainTextResponse(body, media_type="application/json")


@router.post("/history")
async def record_input(body: InputBody, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        row = await desk_for(user["user_id"]).record_input(
            user["user_id"], body.clone_id, body.text, channel=body.channel,
        )
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return row


@router.get("/gaps")
async def gaps(clone_id: str = "", status: str = "", user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        rows = await desk_for(user["user_id"]).gaps(user["user_id"], clone_id, status)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return {"gaps": rows}


@router.post("/feedback")
async def feedback(body: FeedbackBody, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        return await desk_for(user["user_id"]).feedback(
            user["user_id"], body.clone_id, body.message_id, body.signal, body.note,
        )
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc


@router.post("/gaps/{gap_id}/accept")
async def accept_gap(gap_id: str, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        return await desk_for(user["user_id"]).accept_gap(user["user_id"], gap_id)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc


@router.post("/run")
async def run_now(body: RunBody, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        return await desk_for(user["user_id"]).run(user["user_id"], clone_id=body.clone_id, force=True)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc


@router.get("/digest")
async def digest(user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        doc = await desk_for(user["user_id"]).digest(user["user_id"])
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return doc or {"title": "What I learned", "summary": "Nothing new overnight.", "clones": [], "metrics": {}}


@router.get("/metrics")
async def metrics(clone_id: str = "", user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        return await desk_for(user["user_id"]).metrics(user["user_id"], clone_id)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc


@router.get("/audit")
async def audit(limit: int = 50, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        rows = await desk_for(user["user_id"]).audit(user["user_id"], limit)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return {"audit": rows}


@router.get("/proposals")
async def proposals(user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        rows = await desk_for(user["user_id"]).repo.list_proposals(user["user_id"])
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc
    return {
        "proposals": [
            {
                "proposal_id": row.get("proposal_id"),
                "clone_id": row.get("clone_id"),
                "before": row.get("before") or "",
                "after": row.get("after") or "",
                "line": row.get("line") or "",
                "status": row.get("status") or "pending",
            }
            for row in rows
        ]
    }


@router.post("/proposals/{proposal_id}")
async def decide_proposal(proposal_id: str, body: DecisionBody, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        return await desk_for(user["user_id"]).decide_proposal(user["user_id"], proposal_id, body.decision)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc


@router.post("/memories/{memory_id}/revert")
async def revert_memory(memory_id: str, user: dict = Depends(get_current_user)):
    _owner_gate(user)
    try:
        return await desk_for(user["user_id"]).revert_memory(user["user_id"], memory_id)
    except Exception as exc:  # noqa: BLE001
        raise _map(exc) from exc


async def sweep_due(database=None) -> int:
    """Quiet-hour pass. Listing clone routines still does not run them."""
    repo = MongoLearningRepo(database if database is not None else db)
    ran = 0
    try:
        user_ids = await repo.list_user_ids()
    except Exception as exc:  # noqa: BLE001
        logger.warning("clone learning sweep skipped: %s", type(exc).__name__)
        return 0
    for user_id in user_ids:
        try:
            desk = LearningDesk(
                repo,
                asker=make_asker(repo, user_id),
                web=production_web,
                search=make_search(repo, user_id),
            )
            result = await desk.run(user_id, force=False)
        except Exception as exc:  # noqa: BLE001
            logger.warning("clone learning user skipped: %s", type(exc).__name__)
            continue
        if not result.get("skipped"):
            ran += 1
    return ran


async def observe_turn_safe(user_id: str, clone_id: str, question: str, reply: str, **kwargs) -> None:
    try:
        await desk_for(user_id).observe_turn(user_id, clone_id, question, reply, **kwargs)
    except Exception as exc:  # noqa: BLE001
        logger.warning("clone gap check skipped: %s", type(exc).__name__)


async def record_transcript_safe(user_id: str, clone_id: str, text: str) -> None:
    if not (text or "").strip():
        return
    try:
        await desk_for(user_id).record_input(user_id, clone_id, text, channel="mic")
    except Exception as exc:  # noqa: BLE001
        logger.warning("clone transcript skipped: %s", type(exc).__name__)
