"""Native Windows boot: no fcntl, no emergentintegrations required for local Ollama."""
from __future__ import annotations

import importlib
import os
import sys
from pathlib import Path

os.environ.setdefault("MONGO_URL", "mongodb://127.0.0.1:27017")
os.environ.setdefault("DB_NAME", "heirloom")
os.environ.setdefault("HEIRLOOM_LLM_PROVIDER", "ollama")

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))


def test_observer_store_imports_without_fcntl():
    import observer_store
    from file_lock import lock_exclusive, unlock

    source = Path(observer_store.__file__).read_text(encoding="utf-8")
    assert "import fcntl" not in source
    assert "lock_exclusive" in source
    assert callable(lock_exclusive) and callable(unlock)


def test_file_lock_round_trip(tmp_path):
    from file_lock import lock_exclusive, unlock

    path = tmp_path / ".store.lock"
    handle = path.open("a+")
    try:
        lock_exclusive(handle)
        handle.write("held")
        handle.flush()
    finally:
        unlock(handle)
        handle.close()
    assert path.exists()


def test_emergent_compat_boots_without_the_sdk(monkeypatch):
    for name in list(sys.modules):
        if name == "emergentintegrations" or name.startswith("emergentintegrations."):
            monkeypatch.delitem(sys.modules, name, raising=False)
        if name == "emergent_compat":
            monkeypatch.delitem(sys.modules, name, raising=False)

    real_import = __import__

    def guarded(name, *args, **kwargs):
        if name == "emergentintegrations" or name.startswith("emergentintegrations."):
            raise ImportError("emergentintegrations is not installed")
        return real_import(name, *args, **kwargs)

    monkeypatch.setattr("builtins.__import__", guarded)
    compat = importlib.import_module("emergent_compat")
    assert compat.EMERGENT_CHAT_AVAILABLE is False
    try:
        compat.LlmChat(api_key="x", session_id="s", system_message="")
        raise AssertionError("cloud chat must stay unavailable without the SDK")
    except compat.EmergentUnavailable:
        pass


def test_local_provider_modules_import_without_emergentintegrations(monkeypatch):
    monkeypatch.setenv("HEIRLOOM_LLM_PROVIDER", "ollama")
    import llm_provider
    import model_tiers
    import grounding

    assert llm_provider.uses_ollama() is True
    assert model_tiers.recommend_tier(64, 32)["id"] == "pro"
    assert grounding.CLASSIFY_TIMEOUT == 20


def test_hardware_detect_never_crashes(monkeypatch):
    import hardware_detect

    hardware_detect.reset_hardware_cache()
    ram = hardware_detect.detect_ram_gb()
    vram = hardware_detect.detect_vram_gb()
    assert ram >= 0
    assert vram >= 0
    found = hardware_detect.detect_hardware(refresh=True)
    assert found["ram_gb"] == ram or found["ram_gb"] >= 0
    hardware_detect.reset_hardware_cache()


def test_public_catalog_uses_detected_hardware(monkeypatch):
    import hardware_detect
    from model_tiers import public_catalog

    hardware_detect.reset_hardware_cache()
    monkeypatch.setattr(hardware_detect, "detect_ram_gb", lambda: 64)
    monkeypatch.setattr(hardware_detect, "detect_vram_gb", lambda: 32)
    catalog = public_catalog()
    assert catalog["hardware"]["ram_gb"] == 64
    assert catalog["hardware"]["vram_gb"] == 32
    assert catalog["recommended"] == "pro"
    hardware_detect.reset_hardware_cache()
