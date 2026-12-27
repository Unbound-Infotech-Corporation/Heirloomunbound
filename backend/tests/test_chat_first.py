"""Chat-first capability routing for Heirloom Unbound."""
from __future__ import annotations

from chat_first import public_catalog, route_from_menu, same_flow, try_route
from studio_setup import setup_catalog


def test_menu_and_language_share_voice_flow():
    menu = route_from_menu("voice")
    language = try_route("help me clone my voice")
    assert language is not None
    assert same_flow(menu, language)
    assert language["document_id"] == "avatar"
    assert "clone your voice" in language["twin_lead"]


def test_record_a_memory_routes_to_vault():
    route = try_route("record a memory")
    assert route is not None
    assert route["capability_id"] == "vault"
    assert route["document_id"] == "archive"


def test_open_settings_stays_a_file_menu_flow():
    route = try_route("open settings")
    assert route is not None
    assert route["kind"] == "settings"
    assert route["document_id"] == "settings"


def test_grok_and_cursor_need_confirm():
    grok = try_route("connect grok bot")
    cursor = try_route("hand this off to cursor")
    byo = try_route("ask another ai")
    share = try_route("share my screen")
    assert grok is not None and grok["needs_confirm"] is True
    assert cursor is not None and cursor["needs_confirm"] is True
    assert byo is not None and byo["needs_confirm"] is True
    assert share is not None and share["needs_confirm"] is True


def test_unrelated_chat_does_not_route():
    assert try_route("what was the farm like in Vermont?") is None
    assert try_route("I need to back up the truck before supper.") is None
    assert try_route("My father was a power user of the old radio.") is None
    assert try_route("She wrote letters for my heirs every Christmas.") is None
    assert try_route("Which model of tractor did we keep in the barn?") is None


def test_catalog_keeps_product_name_and_groups():
    catalog = public_catalog()
    assert catalog["product"] == "Heirloom Unbound"
    labels = [group["label"] for group in catalog["groups"]]
    assert labels == [
        "Tell Your Story (Biographer)",
        "Voice & Avatar",
        "Memory Vault",
        "Letters & Heir Portal",
        "Workstation & Add-Ons",
    ]
    setup = setup_catalog()
    assert setup["product"] == "Heirloom Unbound"
    assert setup["chat_first"]["groups"][0]["id"] == "story"
    workstation = next(group for group in catalog["groups"] if group["id"] == "workstation")
    labels = [item["label"] for item in workstation["items"]]
    assert "Ask another AI" in labels
    assert "Ask another AI (BYO)" not in labels
    assert "optional_capabilities" in setup
    assert "OLLAMA_MODELS" in setup["ollama_models_hint"]
