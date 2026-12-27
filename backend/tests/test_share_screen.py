"""Share Screen stays off until the owner opts in and confirms."""
from __future__ import annotations

from chat_first import try_route
from share_screen import (
    indicator,
    is_negated_stop,
    is_stop_request,
    local_vision_prompt,
    may_capture,
    may_send_capture_externally,
    plan_start,
)


def test_share_screen_defaults_off():
    decision = plan_start(allowed=False, confirmed=True)
    assert decision["sharing"] is False
    assert decision["may_capture"] is False
    assert may_capture(sharing=False, confirmed=True) is False
    waiting = plan_start(allowed=True, confirmed=False)
    assert waiting["may_capture"] is False
    ready = plan_start(allowed=True, confirmed=True)
    assert ready["sharing"] is True
    assert may_capture(sharing=True, confirmed=True) is True


def test_indicator_and_stop_sharing():
    idle = indicator(sharing=False)
    assert idle["visible"] is False
    live = indicator(sharing=True)
    assert live["visible"] is True
    assert live["label"] == "Sharing screen"
    assert live["stop_label"] == "Stop sharing"


def test_language_routes_share_screen():
    share = try_route("share my screen")
    see = try_route("can you see my screen")
    stop = try_route("stop sharing")
    please = try_route("please stop sharing")
    assert share is not None and share["capability_id"] == "share-screen"
    assert see is not None and see["needs_confirm"] is True
    assert stop is not None and stop["capability_id"] == "share-screen"
    assert stop["needs_confirm"] is False
    assert please is not None and please["needs_confirm"] is False
    assert is_stop_request("please stop sharing") is True
    assert is_stop_request("can you stop sharing") is True
    assert is_stop_request("don't stop sharing") is False
    assert is_stop_request("dont stop sharing") is False
    assert is_stop_request("please don’t stop sharing") is False
    assert is_stop_request("please don't you stop sharing") is False
    assert is_stop_request("can you not stop sharing") is False
    assert is_stop_request("hey, why did you stop sharing") is False
    assert is_stop_request("can you see if we should stop sharing") is False
    assert is_negated_stop("dont stop sharing") is True
    assert is_negated_stop("please don’t stop sharing") is True
    assert is_negated_stop("whenever I stop sharing") is False
    look = try_route("dont stop sharing and look at my screen")
    assert look is not None and look["capability_id"] == "share-screen" and look["needs_confirm"] is True
    whenever = try_route("whenever I stop sharing, look at my screen")
    assert whenever is not None and whenever["capability_id"] == "share-screen"
    assert is_stop_request("I had to stop sharing the farm please") is False
    assert try_route("dont stop sharing") is None
    assert try_route("hey, why did you stop sharing") is None
    assert try_route("can you see if we should stop sharing") is None
    settings = try_route("dont stop sharing and open settings")
    assert settings is not None and settings["document_id"] == "settings"
    voice = try_route("dont stop sharing and clone my voice")
    assert voice is not None and voice["document_id"] == "avatar"
    vault = try_route("dont stop sharing and record a memory")
    assert vault is not None and vault["document_id"] == "archive"
    letter = try_route("dont stop sharing and write a letter")
    assert letter is not None and letter["document_id"] == "letters"


def test_captures_never_leave_without_external_confirm():
    assert may_send_capture_externally(sharing=True, external_confirmed=False) is False
    assert may_send_capture_externally(sharing=True, external_confirmed=True) is True
    prompt = local_vision_prompt("what is this error?", "A settings window is open.")
    assert "settings window" in prompt
    assert "local" in prompt.lower()
