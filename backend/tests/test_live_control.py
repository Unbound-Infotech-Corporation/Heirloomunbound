"""Live Control: safety, streaming intent, frame diff, and no frame or audio persistence."""
from __future__ import annotations

import inspect
import os

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from live_control import (
    choose_vision,
    failure_gap,
    find_moment,
    frame_choice,
    hear_pcm,
    holiday_clip,
    holiday_vision,
    is_physical,
    judge,
    mask_secrets,
    parse_intent,
    persist,
    run_demo,
    sample_video_memory,
    see_frame,
    stricter,
    vad_speech,
    whisper_pcm,
)
from routers import live_control as live_router


class Repo:
    def __init__(self) -> None:
        self.audits: list[dict] = []
        self.gaps: list[dict] = []
        self.routines: list[dict] = []

    async def add_audit(self, doc):
        self.audits.append(dict(doc))

    async def add_gap(self, doc):
        self.gaps.append(dict(doc))

    async def add_routine(self, doc):
        self.routines.append(dict(doc))


def _client(repo: Repo | None = None) -> TestClient:
    app = FastAPI()
    app.include_router(live_router.router, prefix="/api")
    app.state.live_user = {"user_id": "owner-1", "audience": "owner"}
    from live_control import LiveDesk

    app.state.live_desk = LiveDesk(repo or Repo())
    return TestClient(app)


def test_physical_input_is_not_the_injected_kind():
    assert is_physical("mouse", 0)
    assert not is_physical("mouse", 0x1)
    assert not is_physical("mouse", 0x2)
    assert is_physical("keyboard", 0)
    assert not is_physical("keyboard", 0x10)
    assert not is_physical("keyboard", 0x2)


def test_intent_starts_early_and_barge_in_stops():
    early = parse_intent("Open the calendar and schedule lunch with Sam at noon", ended=False)
    assert early["steps"][0]["verb"] == "launch_app"
    assert early["steps"][0]["early"] is True
    assert any(step["verb"] == "draft_event" and not step["early"] for step in early["steps"])
    assert parse_intent("stop", ended=True)["interrupt"] == "stop"
    assert parse_intent("no, the other one", ended=True)["interrupt"] == "redirect"


def test_safety_blocks_the_dangerous_steps():
    assert judge({"verb": "send_email", "summary": "Send the email", "args": {}})["disposition"] == "block"
    assert judge({"verb": "type_text", "summary": "Type", "args": {"field": "password"}})["disposition"] == "block"
    refused = judge({"verb": "run_command", "summary": "Run", "args": {"command": "whoami && del"}})
    assert refused["disposition"] == "block"
    assert "allowlist" in refused["reason"].lower()
    assert judge({"verb": "run_command", "summary": "Run", "args": {"command": "whoami"}})["disposition"] == "approve"
    assert judge({"verb": "checkout", "summary": "Checkout", "args": {}})["disposition"] == "approve"
    assert judge({"verb": "open_settings", "summary": "Settings", "args": {}})["disposition"] == "approve"
    assert judge({"verb": "install_software", "summary": "Install", "args": {}})["disposition"] == "approve"
    combined = stricter({"disposition": "run", "reason": ""}, {"disposition": "block", "reason": "wire the money"})
    assert combined["disposition"] == "block"


def test_unchanged_frames_are_dropped():
    frame = bytes([9]) + bytes(63)
    assert frame_choice(b"", frame, "default", 0, False)["reason"] == "first"
    assert frame_choice(frame, frame, "default", 1000, True)["reason"] == "unchanged"
    changed = bytes([40]) + bytes(63)
    assert frame_choice(frame, changed, "default", 20, True)["reason"] == "throttle"
    assert frame_choice(frame, changed, "fastest", 200, True)["emit"] is True


def test_frames_and_audio_are_not_written(tmp_path):
    assert persist(str(tmp_path), "frame", "nope") is None
    assert persist(str(tmp_path), "audio", "nope") is None
    assert list(tmp_path.iterdir()) == []
    persist(str(tmp_path), "transcript", "Open the calendar")
    persist(str(tmp_path), "action", "Open Calendar")
    names = sorted(path.name for path in tmp_path.iterdir())
    assert names == ["actions.log", "transcript.txt"]


def test_password_pixels_stay_in_memory():
    pixels = bytes([200] * 16)
    masked = mask_secrets(pixels, 2, [{"x": 0, "y": 0, "w": 1, "h": 1}])
    assert masked[0] == 0
    assert masked[4] == 200
    seen = {}

    def describer(blob: bytes) -> str:
        seen["n"] = len(blob)
        return "calendar ada@example.com"

    result = see_frame(pixels, describer=describer, rects=[{"x": 0, "y": 0, "w": 1, "h": 1}], outside=True)
    assert result["stored"] is False
    assert "[email]" in result["text"]
    assert seen["n"] == len(pixels)


def test_vision_stays_on_a_3090_unless_nothing_fits():
    local = choose_vision(24576, ["qwen2.5vl:7b"], vendor="nvidia", gpu="RTX 3090", outside_enabled=True)
    assert local["model"] == "qwen2.5vl:7b" and local["where"] == "local" and local["leaves_box"] is False
    grounded = choose_vision(24576, ["ui-tars"], vendor="nvidia", outside_enabled=False)
    assert "ui-tars" in grounded["model"] and grounded["leaves_box"] is False
    blocked = choose_vision(0, [], vendor="none", outside_enabled=False)
    assert blocked["where"] == "none" and blocked["leaves_box"] is False
    outside = choose_vision(0, [], vendor="none", outside_enabled=True)
    assert outside["where"] == "outside" and outside["leaves_box"] is True


def test_streaming_voice_does_not_touch_disk(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    assert vad_speech(b"\x00" * 32) is False
    loud = b"".join(b"\x00\x20" for _ in range(16))
    assert vad_speech(loud) is True
    heard = hear_pcm(loud, "", lambda _pcm: "open the calendar", ended=False)
    assert heard["stored"] is False
    assert heard["partial"].startswith("open")
    assert heard["steps"][0]["verb"] == "launch_app"
    source = inspect.getsource(whisper_pcm)
    assert "NamedTemporaryFile" not in source
    assert "open(" not in source

    class _Seg:
        text = "open the calendar"

    class _Model:
        def __init__(self, *_args, **_kwargs) -> None:
            return None

        def transcribe(self, audio, beam_size=1, vad_filter=False):
            assert not isinstance(audio, (str, os.PathLike))
            return [_Seg()], None

    import sys
    import types

    fake = types.ModuleType("faster_whisper")
    fake.WhisperModel = _Model
    monkeypatch.setitem(sys.modules, "faster_whisper", fake)
    assert whisper_pcm(loud) == "open the calendar"
    assert list(tmp_path.iterdir()) == []


def test_parity_demos_stop_before_send_and_checkout(tmp_path):
    meeting = run_demo("schedule-meeting")
    assert "Calendar" in meeting["launched"]
    assert any(item.startswith("event:") for item in meeting["drafts"])
    assert meeting["sends"] == 0

    mail = run_demo("draft-email")
    assert any(item.startswith("email:") for item in mail["drafts"])
    assert mail["sends"] == 0

    windows = run_demo("arrange-windows")
    assert any("Notes" in snap and "Browser" in snap for snap in windows["snaps"])

    shop = run_demo("holiday-shop")
    assert shop["urls"] and shop["checkouts"] == 0

    video = run_demo("video-moment")
    assert 4 in video["seeks"]

    site = run_demo("fish-website", folder=str(tmp_path), approve=True)
    html = (tmp_path / "index.html").read_text(encoding="utf-8")
    assert "fish" in html.lower()
    assert list(tmp_path.glob("*.png")) == []
    assert list(tmp_path.glob("*.wav")) == []
    held = run_demo("fish-website", folder=str(tmp_path / "held"), approve=False)
    assert held["written"] == []
    assert held["pending"]

    moment = find_moment(holiday_clip(), "toast", holiday_vision)
    assert moment["found"] is True and moment["seconds"] == 4
    sampled = sample_video_memory("holiday.mp4", [0, 4], runner=lambda _path, mark: b"toast" if mark == 4 else b"kitchen")
    assert sampled["stored"] is False
    assert sampled["frames"][1]["nbytes"] == len(b"toast")


def test_a_failed_task_becomes_a_gap_and_a_routine_is_text():
    gap = failure_gap("owner-1", "cln_1", "Where was the toast?", "Could not find that moment.")
    assert gap["status"] == "open"
    assert "live_control" in gap["reasons"]
    demo = run_demo("arrange-windows")
    routine = demo["routine"]
    assert routine["source"] == "demonstration"
    assert "frame" not in routine["prompt"]


def test_endpoints_cover_intent_safety_demos_and_refuse_media(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    repo = Repo()
    client = _client(repo)
    status = client.get("/api/clone-assistant/live/status")
    assert status.status_code == 200
    assert "frame" in status.json()["never_stores"]

    heard = client.post("/api/clone-assistant/live/intent", json={"text": "Open the calendar", "ended": False})
    assert heard.status_code == 200
    assert heard.json()["steps"][0]["verb"] == "launch_app"

    blocked = client.post("/api/clone-assistant/live/safety", json={
        "verb": "send_email", "summary": "Send the email",
    })
    assert blocked.json()["disposition"] == "block"

    vision = client.post("/api/clone-assistant/live/vision", json={
        "vram_mib": 24576, "vendor": "nvidia", "gpu": "RTX 3090",
        "installed": ["qwen2.5vl:7b"], "outside_enabled": True,
    })
    assert vision.json()["where"] == "local"

    client.app.state.live_vision = lambda blob: "calendar"
    seen = client.post("/api/clone-assistant/live/see", content=b"\x00" * 16)
    assert seen.status_code == 200
    assert seen.json()["stored"] is False

    client.app.state.live_ear = lambda _pcm: "stop"
    ear = client.post("/api/clone-assistant/live/hear", content=b"\x00\x20" * 32)
    assert ear.json()["stored"] is False
    assert ear.json()["interrupt"] == "stop"

    refused = client.post("/api/clone-assistant/live/audit", json={"clone_id": "cln", "kind": "frame", "text": "png"})
    assert refused.status_code == 400
    assert repo.audits == []
    kept = client.post("/api/clone-assistant/live/audit", json={"clone_id": "cln", "kind": "transcript", "text": "Open the calendar"})
    assert kept.status_code == 200
    assert repo.audits[0]["kind"] == "transcript"

    shop = client.post("/api/clone-assistant/live/demo/holiday-shop", json={"approve": True})
    assert shop.json()["checkouts"] == 0
    missing = client.post("/api/clone-assistant/live/demo/not-a-demo", json={})
    assert missing.status_code == 404

    failed = client.post("/api/clone-assistant/live/failure", json={
        "clone_id": "cln", "question": "Where was the toast?", "reason": "missed",
    })
    assert failed.status_code == 200
    assert repo.gaps[0]["reasons"] == ["uncertain_reply", "live_control"]

    routine = client.post("/api/clone-assistant/live/routine", json={
        "clone_id": "cln", "name": "Side by side", "actions": ["Put the windows side by side"],
    })
    assert routine.status_code == 200
    assert repo.routines[0]["source"] == "demonstration"
    assert list(tmp_path.glob("*.png")) == []
    assert list(tmp_path.glob("*.wav")) == []


def test_an_heir_is_refused():
    app = FastAPI()
    app.include_router(live_router.router, prefix="/api")
    app.state.live_user = {"user_id": "heir-1", "audience": "heir", "heir_surface": True}
    client = TestClient(app)
    assert client.get("/api/clone-assistant/live/status").status_code == 403
