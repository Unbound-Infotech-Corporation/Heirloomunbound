"""Hardware-aware model tiers. Standard is the quality floor."""
from __future__ import annotations

from model_tiers import (
    FLOOR_ID,
    daily_model,
    is_below_floor,
    public_catalog,
    recommend_tier,
    twin_guide,
)
from studio_setup import setup_catalog


def test_standard_is_the_floor_and_never_a_tiny_default():
    assert FLOOR_ID == "standard"
    assert recommend_tier(8, 4)["id"] == "standard"
    assert recommend_tier(16, 8)["daily_model"] == "qwen3.5:9b"
    assert "qwen3:14b" in recommend_tier(16, 10)["models"]
    assert is_below_floor("llama3.2:1b")
    assert is_below_floor("qwen2.5:3b")
    assert not is_below_floor("qwen3.5:9b")
    assert not is_below_floor("qwen3:14b")


def test_pro_studio_and_dedicated_scale_with_hardware():
    assert recommend_tier(32, 24)["id"] == "pro"
    assert recommend_tier(32, 24)["daily_model"] == "qwen4:35b-a3b"
    assert daily_model(64, 32, escalate=True) == "qwen3.5:122b-a10b"
    assert recommend_tier(100, 24)["id"] == "studio"
    assert recommend_tier(64, 48)["daily_model"] == "qwen3.5:122b-a10b"
    assert recommend_tier(128, 80)["id"] == "dedicated"
    assert recommend_tier(32, 24, dedicated=True)["daily_model"] == "qwen4:35b-a3b"
    assert recommend_tier(64, 32, dedicated=True)["id"] == "pro"
    assert recommend_tier(128, 80, dedicated=True)["daily_model"] == "qwen3.5:397b-a17b"
    assert "deepseek-v4-flash" in recommend_tier(128, 80)["models"]


def test_twin_guide_names_standard_floor():
    guide = twin_guide(16, 8)
    assert "Standard" in guide
    assert "qwen3.5:9b" in guide
    catalog = public_catalog(16, 8)
    assert catalog["floor"] == "standard"
    assert catalog["recommended"] == "standard"
    setup = setup_catalog()
    assert setup["model_tier_floor"] == "standard"
    assert setup["model_tiers"]["floor"] == "standard"
    assert recommend_tier(16, 8, dedicated=True)["daily_model"] == "qwen3.5:9b"
    assert recommend_tier(64, 32)["id"] == "pro"
