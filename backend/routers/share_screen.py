"""Local Share Screen describe path. Captures stay on the Twin Box."""
from __future__ import annotations

from fastapi import APIRouter, Depends, HTTPException
from pydantic import BaseModel, Field

from box_desktop import resolve_desktop_user
from llm_provider import complete_vision, prefer_local
from share_screen import local_vision_prompt, may_capture, may_send_capture_externally, plan_start

router = APIRouter(prefix="/desktop", tags=["desktop-share-screen"])


class SeeScreenBody(BaseModel):
    question: str = Field("", max_length=4000)
    image_b64: str = Field(..., min_length=8)
    sharing: bool = False
    confirmed: bool = False
    send_externally: bool = False
    external_confirmed: bool = False


@router.post("/see-screen")
async def desktop_see_screen(body: SeeScreenBody, ctx: dict = Depends(resolve_desktop_user)):
    _ = ctx
    started = plan_start(allowed=body.sharing or body.confirmed, confirmed=body.confirmed)
    if not may_capture(sharing=body.sharing, confirmed=body.confirmed):
        return {
            **started,
            "reply": "",
            "local_only": True,
            "sent_externally": False,
        }
    if body.send_externally and not may_send_capture_externally(
        sharing=body.sharing, external_confirmed=body.external_confirmed
    ):
        raise HTTPException(
            status_code=403,
            detail="Screen captures stay on this computer until you confirm that send.",
        )
    if not prefer_local():
        raise HTTPException(
            status_code=503,
            detail="Share Screen stays on this computer. Local vision is required.",
        )
    try:
        description = await complete_vision(
            "Describe only what is visible. Do not invent.",
            body.question or "What is on this screen?",
            body.image_b64,
        )
    except Exception as exc:  # noqa: BLE001
        raise HTTPException(status_code=502, detail="Local vision could not read this screen.") from exc
    return {
        "sharing": True,
        "confirmed": True,
        "may_capture": True,
        "local_only": True,
        "sent_externally": False,
        "description": description,
        "prompt": local_vision_prompt(body.question, description),
        "reply": description,
    }
