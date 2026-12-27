"""Hardware-aware talking-mind tiers for Heirloom Unbound.

Standard is the non-negotiable quality floor. Weak 1B–3B tags are never the
default. This module does not change Twin Box routing in model_router.py.
"""
from __future__ import annotations

import re
from typing import Any, Optional

from hardware_detect import detect_hardware

FLOOR_ID = "standard"
STANDARD_DAILY = "qwen3.5:9b"
STANDARD_ALT = "qwen3:14b"
PRO_DAILY = "qwen4:35b-a3b"
PRO_HEAVY = "qwen3.5:122b-a10b"
PRO_HEAVY_ALT = "qwen3.8-flash-next:125b-a6b-q4_K_M"
STUDIO_DAILY = "qwen3.5:122b-a10b"
STUDIO_ALT = "qwen3.8-flash-next"
DEDICATED_DAILY = "qwen3.5:397b-a17b"
DEDICATED_ALT = "deepseek-v4-flash"

TIERS: tuple[dict[str, Any], ...] = (
    {
        "id": "standard",
        "label": "Standard",
        "daily_model": STANDARD_DAILY,
        "models": (STANDARD_DAILY, STANDARD_ALT),
        "escalate_model": None,
        "min_ram_gb": 16,
        "min_vram_gb": 8,
        "summary": "Quality floor. qwen3.5:9b or qwen3:14b on an 8–12 GB GPU or 16 GB RAM. Never a 1B–3B default.",
    },
    {
        "id": "pro",
        "label": "Pro",
        "daily_model": PRO_DAILY,
        "models": (PRO_DAILY, PRO_HEAVY, PRO_HEAVY_ALT),
        "escalate_model": PRO_HEAVY,
        "min_ram_gb": 32,
        "min_vram_gb": 24,
        "summary": "qwen4:35b-a3b daily driver. Escalate to qwen3.5:122b-a10b or qwen3.8-flash-next on high-memory rigs.",
    },
    {
        "id": "studio",
        "label": "Studio",
        "daily_model": STUDIO_DAILY,
        "models": (STUDIO_DAILY, STUDIO_ALT, PRO_HEAVY_ALT),
        "escalate_model": STUDIO_ALT,
        "min_ram_gb": 100,
        "min_vram_gb": 48,
        "summary": "100 GB+ class. qwen3.5:122b-a10b or qwen3.8-flash-next.",
    },
    {
        "id": "dedicated",
        "label": "Dedicated PC / Twin Box",
        "daily_model": DEDICATED_DAILY,
        "models": (DEDICATED_DAILY, DEDICATED_ALT),
        "escalate_model": DEDICATED_ALT,
        "min_ram_gb": 128,
        "min_vram_gb": 80,
        "summary": "Twin Box class. qwen3.5:397b-a17b or deepseek-v4-flash.",
    },
)

_BELOW_FLOOR = re.compile(r"(^|[:\-_])([1-3](\.\d+)?)b\b", re.IGNORECASE)


def tier_by_id(tier_id: str | None) -> dict[str, Any]:
    key = (tier_id or FLOOR_ID).strip().lower()
    for tier in TIERS:
        if tier["id"] == key:
            return dict(tier)
    return dict(TIERS[0])


def dedicated_hardware_fits(ram_gb: int, vram_gb: int) -> bool:
    """Dedicated / Twin Box models need the Dedicated floor, consent or not."""
    ram = max(0, int(ram_gb or 0))
    vram = max(0, int(vram_gb or 0))
    floor = tier_by_id("dedicated")
    return ram >= int(floor["min_ram_gb"]) or vram >= int(floor["min_vram_gb"])


def recommend_tier(ram_gb: int, vram_gb: int, dedicated: bool = False) -> dict[str, Any]:
    ram = max(0, int(ram_gb or 0))
    vram = max(0, int(vram_gb or 0))
    if (dedicated and dedicated_hardware_fits(ram, vram)) or vram >= 80 or ram >= 128:
        return tier_by_id("dedicated")
    if ram >= 100 or vram >= 48:
        return tier_by_id("studio")
    if vram >= 24 or ram >= 32:
        return tier_by_id("pro")
    return tier_by_id(FLOOR_ID)


def can_escalate(ram_gb: int, vram_gb: int, dedicated: bool = False) -> bool:
    tier = recommend_tier(ram_gb, vram_gb, dedicated)
    if tier["id"] == "pro":
        return int(vram_gb or 0) >= 32 and int(ram_gb or 0) >= 64
    if tier["id"] == "studio":
        return int(ram_gb or 0) >= 100 or int(vram_gb or 0) >= 48
    return tier["id"] == "dedicated"


def daily_model(ram_gb: int, vram_gb: int, dedicated: bool = False, escalate: bool = False) -> str:
    tier = recommend_tier(ram_gb, vram_gb, dedicated)
    if escalate and tier.get("escalate_model") and can_escalate(ram_gb, vram_gb, dedicated):
        return str(tier["escalate_model"])
    return str(tier["daily_model"])


def is_below_floor(model_tag: str | None) -> bool:
    name = (model_tag or "").strip().lower()
    if not name:
        return True
    if "tinyllama" in name or "phi3:mini" in name or "gemma:2b" in name:
        return True
    return bool(_BELOW_FLOOR.search(name))


def twin_guide(ram_gb: int, vram_gb: int, dedicated: bool = False) -> str:
    hw_ram = max(0, int(ram_gb or 0))
    hw_vram = max(0, int(vram_gb or 0))
    tier = recommend_tier(hw_ram, hw_vram, dedicated)
    floor = tier_by_id(FLOOR_ID)
    below = hw_ram < int(floor["min_ram_gb"]) and hw_vram < int(floor["min_vram_gb"])
    floor_note = (
        " This computer is under the Standard floor, so I will still aim for Standard quality and say so plainly."
        if below
        else ""
    )
    escalate = ""
    if can_escalate(hw_ram, hw_vram, dedicated) and tier.get("escalate_model"):
        escalate = f" When a question needs deeper thinking I can escalate to {tier['escalate_model']}."
    return (
        f"This computer looks like {hw_ram} GB RAM, {hw_vram} GB GPU. "
        f"I recommend {tier['label']}: {tier['daily_model']}.{escalate}{floor_note} "
        "Standard is the minimum quality for your Twin."
    )


def public_catalog(
    ram_gb: Optional[int] = None,
    vram_gb: Optional[int] = None,
    dedicated: bool = False,
) -> dict[str, Any]:
    if ram_gb is None or vram_gb is None:
        found = detect_hardware()
        if ram_gb is None:
            ram_gb = int(found.get("ram_gb") or 0)
        if vram_gb is None:
            vram_gb = int(found.get("vram_gb") or 0)
    recommended = recommend_tier(ram_gb, vram_gb, dedicated)
    return {
        "floor": FLOOR_ID,
        "recommended": recommended["id"],
        "guide": twin_guide(ram_gb, vram_gb, dedicated),
        "hardware": {
            "ram_gb": int(ram_gb or 0),
            "vram_gb": int(vram_gb or 0),
            "dedicated": bool(dedicated),
        },
        "tiers": [
            {
                **tier,
                "models": list(tier["models"]),
            }
            for tier in TIERS
        ],
    }
