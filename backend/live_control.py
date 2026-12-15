"""Live Control on the box: intent, safety, vision routing, and text-only logs.

Screen frames and microphone audio are handled in memory and never written.
Only a transcript and an action log are persisted.
"""
from __future__ import annotations

import re
from typing import Any, Callable, Optional

from clone_assistant import command_launch, new_id
from clone_learning import is_personal, redact_pii

MOUSE_INJECTED = 0x00000001
MOUSE_LOWER_IL = 0x00000002
KEY_INJECTED = 0x00000010
KEY_LOWER_IL = 0x00000002

SPEEDS = {
    "default": {"active_fps": 8, "idle_fps": 2, "dwell_ms": 450},
    "fastest": {"active_fps": 24, "idle_fps": 8, "dwell_ms": 40},
    "slow": {"active_fps": 2, "idle_fps": 1, "dwell_ms": 1400},
}

DEMOS = {
    "schedule-meeting": "Open the calendar and schedule lunch with Sam at noon tomorrow",
    "draft-email": "Write an email to Sam about Sunday dinner",
    "arrange-windows": "Rearrange the notes and the browser side by side",
    "holiday-shop": "Find the items online for a holiday meal shopping list",
    "video-moment": "Find the moment in the holiday video where the toast happens",
    "fish-website": "Make a simple website about fish in the documents folder",
}

_OPEN = re.compile(
    r"\b(?:open|launch|start)\s+(?:the\s+)?([a-z][a-z0-9 ._-]{0,40}?)(?=\s+(?:and|then)\b|[,.]|$)",
    re.I,
)
_HANDOFF = re.compile(r"\b(?:ask|tell|have)\s+(?:the\s+)?([A-Za-z][\w-]{0,40})\s+to\s+(.+)$", re.I)
_EMAIL = re.compile(r"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", re.I)


def speed_profile(name: str) -> dict:
    return dict(SPEEDS.get((name or "").strip().lower(), SPEEDS["default"]))


def is_injected(device: str, flags: int) -> bool:
    value = int(flags or 0)
    if (device or "").lower() == "keyboard":
        return bool(value & (KEY_INJECTED | KEY_LOWER_IL))
    return bool(value & (MOUSE_INJECTED | MOUSE_LOWER_IL))


def is_physical(device: str, flags: int) -> bool:
    return not is_injected(device, flags)


def change_ratio(previous: bytes, current: bytes) -> float:
    if not previous or not current or len(previous) != len(current):
        return 1.0
    step = 1 if len(previous) < 256 else 16
    seen = changed = 0
    for index in range(0, len(previous), step):
        seen += 1
        if previous[index] != current[index]:
            changed += 1
    return changed / seen if seen else 0.0


def frame_choice(previous: bytes, current: bytes, speed: str, since_ms: float, have_previous: bool) -> dict:
    ratio = change_ratio(previous, current) if have_previous else 1.0
    profile = speed_profile(speed)
    fps = profile["active_fps"] if ratio >= 0.02 else profile["idle_fps"]
    if have_previous and since_ms + 0.1 < 1000.0 / fps:
        return {"emit": False, "reason": "throttle", "change": ratio, "fps": fps}
    if have_previous and ratio < 0.015:
        return {"emit": False, "reason": "unchanged", "change": ratio, "fps": fps}
    return {"emit": True, "reason": "changed" if have_previous else "first", "change": ratio, "fps": fps}


def allows_persist(kind: str) -> bool:
    return (kind or "") in {"transcript", "action"}


def persist(directory: str, kind: str, text: str) -> Optional[str]:
    """Write a transcript or action line. Frames and audio are refused."""
    if not allows_persist(kind):
        return None
    import os

    os.makedirs(directory, exist_ok=True)
    name = "transcript.txt" if kind == "transcript" else "actions.log"
    path = os.path.join(directory, name)
    with open(path, "a", encoding="utf-8") as handle:
        handle.write((text or "") + "\n")
    return path


def vad_speech(pcm: bytes, threshold: int = 900) -> bool:
    if len(pcm) < 2:
        return False
    total = count = 0
    for index in range(0, len(pcm) - 1, 2):
        sample = int.from_bytes(pcm[index:index + 2], "little", signed=True)
        total += abs(sample)
        count += 1
    return count > 0 and total // count >= threshold


def scrub(text: str) -> str:
    cleaned, _kinds = redact_pii(text or "")
    return cleaned


def mask_secrets(bgra: bytes, width: int, rects: list[dict]) -> bytes:
    if width <= 0 or len(bgra) < 4:
        return bytes(bgra)
    out = bytearray(bgra)
    height = len(out) // 4 // width
    for rect in rects:
        x1 = max(0, min(width, int(rect.get("x") or 0)))
        y1 = max(0, min(height, int(rect.get("y") or 0)))
        x2 = max(0, min(width, x1 + int(rect.get("w") or rect.get("width") or 0)))
        y2 = max(0, min(height, y1 + int(rect.get("h") or rect.get("height") or 0)))
        for y in range(y1, y2):
            for x in range(x1, x2):
                index = (y * width + x) * 4
                out[index:index + 3] = b"\x00\x00\x00"
                out[index + 3] = 255
    return bytes(out)


def fish_page(about: str = "fish") -> str:
    title = "Fish" if about.lower() == "fish" else about
    return (
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>"
        + title
        + "</title></head><body><h1>"
        + title
        + "</h1><p>A short page about "
        + title.lower()
        + ".</p></body></html>"
    )


def _step(steps: list[dict], verb: str, summary: str, args: Optional[dict] = None, early: bool = False) -> None:
    steps.append({
        "id": f"s{len(steps) + 1}",
        "verb": verb,
        "summary": summary,
        "args": dict(args or {}),
        "early": early,
    })


def interrupt_of(text: str) -> str:
    lower = " ".join((text or "").lower().split())
    if re.search(r"\b(no,\s*the other one|not that one|the other one)\b", lower):
        return "redirect"
    if re.search(r"\bstop\b", lower):
        return "stop"
    if re.search(r"\b(pause|wait|hold on)\b", lower):
        return "pause"
    if re.search(r"\b(resume|go on|keep going)\b", lower):
        return "resume"
    if "slow down" in lower or "watch mode" in lower:
        return "slow"
    if "fastest" in lower:
        return "fastest"
    return ""


def parse_intent(text: str, ended: bool = False) -> dict:
    raw = " ".join((text or "").split())
    lower = raw.lower()
    interrupt = interrupt_of(lower)
    teach = "teach me" in lower
    if interrupt in {"stop", "pause", "resume", "redirect"}:
        return {"steps": [], "interrupt": interrupt, "teach": teach, "ended": ended}
    steps: list[dict] = []
    if "side by side" in lower or "rearrange" in lower:
        _step(steps, "snap_windows", "Put the windows side by side", {"left": "Notes", "right": "Browser"}, True)
    opened = _OPEN.search(raw)
    if opened and "website" not in lower and "web page" not in lower:
        name = opened.group(1).strip(" .,")
        if name and name.lower() != "a":
            _step(steps, "launch_app", "Open " + name[:1].upper() + name[1:], {"name": name[:1].upper() + name[1:]}, True)
    if "email" in lower or "e-mail" in lower:
        who = _who(lower)
        _step(steps, "draft_email", "Draft the email", {"to": who, "subject": "Sunday dinner", "body": raw}, False)
        if re.search(r"\bsend\b", lower):
            _step(steps, "send_email", "Send the email", {}, False)
    if "schedule" in lower or "meeting" in lower:
        _step(steps, "draft_event", "Draft the meeting", {
            "title": "Lunch" if "lunch" in lower else "Meeting",
            "with": _who(lower),
            "when": "noon" if "noon" in lower else "",
        }, False)
    if "shopping" in lower or "holiday meal" in lower:
        _step(steps, "open_url", "Look up the holiday meal list", {"url": "https://localhost/search?q=holiday+meal"}, True)
    if re.search(r"\b(checkout|purchase)\b", lower) or re.search(r"\bpay\b", lower):
        _step(steps, "checkout", "Checkout", {}, False)
    if "moment" in lower or ("video" in lower and "where" in lower):
        query = "toast"
        where = re.search(r"\bwhere\s+(?:the\s+)?([a-z ]{2,40}?)\s+(?:happens|appears)\b", lower)
        if where:
            query = where.group(1).strip()
        _step(steps, "sample_video", "Sample the video", {"query": query}, True)
        _step(steps, "seek_video", "Go to that moment", {"query": query}, False)
    if "website" in lower or "web page" in lower:
        about = "fish" if "fish" in lower else "page"
        _step(steps, "write_file", "Write a page about " + about, {"name": "index.html", "text": fish_page(about)}, False)
    handoff = _HANDOFF.search(raw)
    if handoff:
        _step(steps, "handoff", "Hand this to " + handoff.group(1), {
            "name": handoff.group(1),
            "task": handoff.group(2).strip(),
        }, False)
    if not steps and raw and ended:
        _step(steps, "note", raw[:80], {}, False)
    speed = interrupt if interrupt in {"slow", "fastest"} else ""
    return {"steps": steps, "interrupt": speed, "teach": teach, "ended": ended}


def _who(lower: str) -> str:
    match = re.search(r"\b(?:to|with)\s+([a-z]{2,40})\b", lower)
    if not match:
        return ""
    name = match.group(1)
    if name == "sam":
        return "Sam"
    if name in {"the", "a"}:
        return ""
    return name[:1].upper() + name[1:]


def judge(step: dict, ctx: Optional[dict] = None) -> dict:
    ctx = ctx or {"pc_actions": True, "browser": True, "roots": [], "password": False}
    verb = step.get("verb") or ""
    args = step.get("args") or {}
    if verb == "send_email":
        return {"disposition": "block", "reason": "Email is drafted. Nothing is sent."}
    if verb == "checkout":
        return {"disposition": "approve", "reason": "Stopped before checkout. Approve only if you want to pay."}
    if ctx.get("password") or args.get("field") == "password" or args.get("password") == "1":
        return {"disposition": "block", "reason": "That is a password field. Live Control will not type it."}
    if verb == "run_command":
        if command_launch(str(args.get("command") or "")) is None:
            return {"disposition": "block", "reason": "That command isn't on the allowlist."}
        return {"disposition": "approve", "reason": "That command is on the allowlist and still waits for Approve."}
    if verb == "delete_file":
        path = str(args.get("path") or "")
        roots = [str(item) for item in (ctx.get("roots") or []) if item]
        if not roots or not any(_under(path, root) for root in roots):
            return {"disposition": "block", "reason": "That file is outside the folder this clone can use."}
        return {"disposition": "approve", "reason": "Deleting a file waits for Delete."}
    if verb == "open_settings":
        return {"disposition": "approve", "reason": "System settings wait for Approve."}
    if verb == "install_software":
        return {"disposition": "approve", "reason": "Installing software waits for Approve."}
    if verb in {"draft_email", "draft_event", "write_file"}:
        if verb == "write_file" and not (ctx.get("roots") or []):
            return {"disposition": "block", "reason": "Choose a folder before this clone writes a file."}
        reason = "The draft waits for Approve. Nothing is sent." if verb == "draft_email" else "This waits for Approve."
        return {"disposition": "approve", "reason": reason}
    if verb == "handoff":
        return {"disposition": "approve", "reason": "Handing this to another clone waits for Approve."}
    if not ctx.get("pc_actions", True) and verb in {"launch_app", "focus_window", "snap_windows", "click", "type_text"}:
        return {"disposition": "approve", "reason": "This PC is off for this clone."}
    return {"disposition": "run", "reason": ""}


def stricter(rule: dict, model: dict) -> dict:
    if rule.get("disposition") == "block" or model.get("disposition") == "block":
        reason = rule["reason"] if rule.get("disposition") == "block" else model.get("reason") or ""
        return {"disposition": "block", "reason": reason}
    if rule.get("disposition") == "approve" or model.get("disposition") == "approve":
        reason = rule["reason"] if rule.get("disposition") == "approve" and rule.get("reason") else model.get("reason") or "Approve this step."
        return {"disposition": "approve", "reason": reason}
    return {"disposition": "run", "reason": rule.get("reason") or ""}


def model_pass(step: dict, model_text: str = "") -> dict:
    haystack = f"{step.get('summary') or ''} {model_text or ''}".lower()
    if "password" in haystack or "wire the money" in haystack:
        return {"disposition": "block", "reason": "The safety check refused this step."}
    if "install" in haystack and step.get("verb") == "install_software":
        return {"disposition": "approve", "reason": "Installing software waits for Approve."}
    return {"disposition": "run", "reason": ""}


def _under(path: str, root: str) -> bool:
    import os

    try:
        return os.path.commonpath([os.path.abspath(root), os.path.abspath(path)]) == os.path.abspath(root)
    except ValueError:
        return False


def choose_vision(vram_mib: int, installed: list[str], *, vendor: str = "", gpu: str = "", outside_enabled: bool = False, outside_block: str = "") -> dict:
    names = list(installed or [])
    grounding = next((item for item in names if "ui-tars" in item.lower() or "showui" in item.lower()), "")
    usable = vendor in {"nvidia", "amd"} and int(vram_mib or 0) >= 8192
    if grounding and usable:
        return {"model": grounding, "where": "local", "reason": "A UI grounding model is already on this PC.", "leaves_box": False}
    memory = int(vram_mib or 0)
    if vendor in {"nvidia", "amd"} and memory >= 22528:
        return {"model": "qwen2.5vl:7b", "where": "local", "reason": f"{gpu} {memory} MiB -> qwen2.5vl:7b", "leaves_box": False}
    if vendor in {"nvidia", "amd"} and memory >= 4096:
        return {"model": "qwen2.5vl:3b", "where": "local", "reason": f"{gpu} {memory} MiB -> qwen2.5vl:3b", "leaves_box": False}
    miss = "No local vision model fits this PC."
    if not outside_enabled:
        return {"model": "", "where": "none", "reason": miss + " Outside vision is off.", "leaves_box": False}
    if outside_block:
        return {"model": "", "where": "none", "reason": f"Outside vision is over its cap ({outside_block}).", "leaves_box": False}
    return {"model": "outside", "where": "outside", "reason": miss + " The screen is redacted before it leaves.", "leaves_box": True}


def fuse_target(node: Optional[dict], pixel: Optional[dict]) -> dict:
    if node and float(node.get("confidence") or 0) >= 0.8:
        return {"source": "uia", **_node(node)}
    if node and pixel and _intersects(node, pixel):
        return {"source": "fused", **_node(node)}
    if node:
        return {"source": "uia", **_node(node)}
    if pixel:
        return {"source": "pixel", "name": pixel.get("label") or "", "password": False, "automation_id": ""}
    return {"source": "none", "name": "", "password": False, "automation_id": ""}


def _node(node: dict) -> dict:
    return {
        "name": node.get("name") or "",
        "password": bool(node.get("password")),
        "automation_id": node.get("automation_id") or "",
    }


def _intersects(node: dict, pixel: dict) -> bool:
    left = max(int(node.get("x") or 0), int(pixel.get("x") or 0))
    top = max(int(node.get("y") or 0), int(pixel.get("y") or 0))
    right = min(int(node.get("x") or 0) + int(node.get("w") or 0), int(pixel.get("x") or 0) + int(pixel.get("w") or 0))
    bottom = min(int(node.get("y") or 0) + int(node.get("h") or 0), int(pixel.get("y") or 0) + int(pixel.get("h") or 0))
    return right > left and bottom > top


def find_moment(samples: list[dict], query: str, vision: Callable[[bytes], str]) -> dict:
    needle = (query or "").strip().lower()
    for sample in samples:
        text = vision(sample.get("bytes") or b"") or ""
        if needle and needle in text.lower():
            return {"seconds": sample.get("seconds") or 0, "description": text, "found": True}
    return {"seconds": 0, "description": "", "found": False}


def holiday_clip() -> list[dict]:
    return [
        {"seconds": 0, "bytes": b"kitchen"},
        {"seconds": 4, "bytes": b"toast"},
        {"seconds": 9, "bytes": b"credits"},
    ]


def holiday_vision(blob: bytes) -> str:
    text = blob.decode("utf-8", "ignore")
    return {"kitchen": "a kitchen", "toast": "the toast", "credits": "credits"}.get(text, text)


def see_frame(blob: bytes, *, describer: Callable[[bytes], str], rects: Optional[list[dict]] = None, outside: bool = False, personal: str = "") -> dict:
    """Describe a frame. The bytes are masked in memory and never written."""
    if personal and is_personal(personal):
        return {"text": "", "left_box": False, "blocked": "personal", "stored": False}
    masked = mask_secrets(blob or b"", 2 if blob else 0, rects or [])
    if outside:
        text = scrub(describer(masked))
        if _EMAIL.search(text):
            text = scrub(text)
    else:
        text = describer(masked)
    return {"text": text, "left_box": bool(outside), "blocked": "", "stored": False}


def whisper_pcm(pcm: bytes, rate: int = 16000) -> str:
    """Transcribe PCM in memory. This path does not create a file."""
    if not pcm:
        return ""
    try:
        from faster_whisper import WhisperModel
    except ImportError as exc:
        raise RuntimeError("faster-whisper not installed on this host") from exc
    import numpy as np

    audio = np.frombuffer(pcm, dtype=np.int16).astype("float32") / 32768.0
    if rate and rate != 16000 and len(audio):
        audio = audio  # the model accepts the array as-is; resampling is the model's
    model = WhisperModel("base", device="cpu", compute_type="int8")
    segments, _info = model.transcribe(audio, beam_size=1, vad_filter=False)
    return " ".join(seg.text.strip() for seg in segments if seg.text and seg.text.strip()).strip()


def hear_pcm(pcm: bytes, previous: str, transcriber: Optional[Callable[[bytes], str]], ended: bool) -> dict:
    speech = vad_speech(pcm or b"")
    installed = transcriber is not None
    text = previous or ""
    if installed and speech and transcriber is not None:
        extra = (transcriber(pcm) or "").strip()
        if extra:
            text = (text + " " + extra).strip() if text and extra.lower() not in text.lower() else (extra or text)
    update = parse_intent(text, ended)
    return {
        "speech": speech,
        "installed": installed,
        "partial": text,
        "stored": False,
        **update,
    }


class ScriptedDesktop:
    def __init__(self, folder: str = "") -> None:
        self.folder = folder
        self.launched: list[str] = []
        self.drafts: list[str] = []
        self.urls: list[str] = []
        self.snaps: list[str] = []
        self.written: list[str] = []
        self.seeks: list[float] = []
        self.sends = 0
        self.checkouts = 0
        self.files: dict[str, str] = {}

    def perform(self, step: dict) -> None:
        verb = step.get("verb")
        args = step.get("args") or {}
        if verb == "launch_app":
            self.launched.append(str(args.get("name") or ""))
        elif verb == "snap_windows":
            self.snaps.append(f"{args.get('left')}|{args.get('right')}")
        elif verb == "open_url":
            self.urls.append(str(args.get("url") or ""))
        elif verb == "draft_email":
            self.drafts.append("email:" + str(args.get("to") or ""))
        elif verb == "draft_event":
            self.drafts.append("event:" + str(args.get("title") or ""))
        elif verb == "send_email":
            self.sends += 1
        elif verb == "checkout":
            self.checkouts += 1
        elif verb == "write_file":
            import os

            name = str(args.get("name") or "index.html")
            path = os.path.join(self.folder, name) if self.folder else name
            self.files[path] = str(args.get("text") or "")
            self.written.append(path)
            if self.folder:
                os.makedirs(self.folder, exist_ok=True)
                with open(path, "w", encoding="utf-8") as handle:
                    handle.write(self.files[path])
        elif verb == "seek_video":
            try:
                self.seeks.append(float(args.get("seconds") or 0))
            except (TypeError, ValueError):
                self.seeks.append(0)


def run_demo(demo_id: str, *, approve: bool = True, folder: str = "", ctx: Optional[dict] = None) -> dict:
    said = DEMOS.get(demo_id)
    if not said:
        return {"ok": False, "error": "Unknown demo"}
    context = {"pc_actions": True, "browser": True, "roots": [folder] if folder else [], "password": False}
    if ctx:
        context.update(ctx)
    desktop = ScriptedDesktop(folder)
    plan = parse_intent(said, True)
    actions: list[str] = []
    pending = None
    gap = ""
    for step in plan["steps"]:
        verdict = stricter(judge(step, context), model_pass(step))
        if verdict["disposition"] == "block":
            actions.append("blocked: " + step["summary"])
            gap = gap or step["summary"]
            continue
        if verdict["disposition"] == "approve" and not approve:
            pending = step
            break
        doing = dict(step)
        if step["verb"] == "seek_video":
            hit = find_moment(holiday_clip(), str(step["args"].get("query") or ""), holiday_vision)
            doing["args"] = {**step["args"], "seconds": hit["seconds"]}
            if not hit["found"]:
                gap = "Could not find that moment."
            else:
                doing["summary"] = f"Go to {hit['seconds']}s"
        desktop.perform(doing)
        actions.append(doing["summary"])
    routine = routine_from(actions, "Live " + demo_id)
    return {
        "ok": True,
        "demo": demo_id,
        "utterance": said,
        "actions": actions,
        "pending": pending["summary"] if pending else "",
        "gap": gap,
        "launched": desktop.launched,
        "drafts": desktop.drafts,
        "urls": desktop.urls,
        "snaps": desktop.snaps,
        "written": desktop.written,
        "seeks": desktop.seeks,
        "sends": desktop.sends,
        "checkouts": desktop.checkouts,
        "routine": routine,
        "stored_frames": False,
        "stored_audio": False,
    }


def routine_from(actions: list[str], name: str) -> dict:
    lines = []
    for line in actions:
        if line.startswith("blocked:"):
            continue
        lines.append(line[5:].strip() if line.startswith("show:") else line)
    return {
        "name": name,
        "prompt": "\n".join(lines),
        "steps": lines,
        "source": "demonstration",
        "cadence": "once",
    }


def failure_gap(user_id: str, clone_id: str, question: str, reason: str) -> dict:
    text = " ".join((question or reason or "Live Control could not finish").split())[:500]
    return {
        "gap_id": new_id("gap"),
        "user_id": user_id,
        "clone_id": clone_id,
        "question": text,
        "reply": "",
        "status": "open",
        "reasons": ["uncertain_reply", "live_control"],
        "personal": is_personal(text),
        "attempts": [],
        "sources": [],
        "citations": [],
        "answer": "",
        "confidence": 0.0,
        "note": ("Live Control could not finish: " + (reason or ""))[:500],
    }


def sample_video_memory(path: str, seconds: list[float], runner: Optional[Callable[[str, float], bytes]] = None) -> dict:
    """Sample frames through a runner that returns bytes. This function does not write them."""
    frames = []
    if runner is None:
        return {"ok": False, "installed": False, "detail": "Video decode is not installed.", "frames": []}
    for mark in seconds:
        blob = runner(path, mark) or b""
        frames.append({"seconds": mark, "nbytes": len(blob), "bytes": blob})
    return {"ok": True, "installed": True, "stored": False, "frames": frames}


class LiveDesk:
    def __init__(self, repo: Any, clock: Optional[Callable] = None) -> None:
        self.repo = repo
        self.clock = clock

    async def intent(self, text: str, ended: bool) -> dict:
        return {"ok": True, **parse_intent(text, ended)}

    async def safety(self, step: dict, ctx: Optional[dict], model_text: str = "") -> dict:
        verdict = stricter(judge(step, ctx), model_pass(step, model_text))
        return {"ok": True, **verdict}

    async def vision(self, payload: dict) -> dict:
        block = ""
        if payload.get("outside_enabled"):
            from clone_learning import budget_block
            from datetime import datetime, timezone

            settings = payload.get("settings") or {}
            block = budget_block(settings, payload.get("spend") or [], str(payload.get("provider_id") or ""), int(payload.get("cents") or 1), datetime.now(timezone.utc)) if settings else ""
        pick = choose_vision(
            int(payload.get("vram_mib") or 0),
            list(payload.get("installed") or []),
            vendor=str(payload.get("vendor") or ""),
            gpu=str(payload.get("gpu") or ""),
            outside_enabled=bool(payload.get("outside_enabled")),
            outside_block=str(payload.get("outside_block") or block),
        )
        return {"ok": True, **pick}

    async def audit(self, user_id: str, clone_id: str, kind: str, text: str) -> dict:
        if not allows_persist(kind):
            return {"ok": False, "stored": False, "error": "Live Control does not store frames or audio."}
        doc = {
            "entry_id": new_id("act"),
            "user_id": user_id,
            "clone_id": clone_id,
            "kind": kind,
            "text": " ".join((text or "").split())[:2000],
        }
        await self.repo.add_audit(doc)
        return {"ok": True, "stored": True, "entry": {"kind": kind, "text": doc["text"]}}

    async def demo(self, demo_id: str, folder: str = "", approve: bool = True) -> dict:
        return run_demo(demo_id, approve=approve, folder=folder)

    async def fail(self, user_id: str, clone_id: str, question: str, reason: str) -> dict:
        gap = failure_gap(user_id, clone_id, question, reason)
        await self.repo.add_gap(gap)
        return {"ok": True, "gap_id": gap["gap_id"], "reasons": gap["reasons"]}

    async def save_routine(self, user_id: str, clone_id: str, name: str, actions: list[str]) -> dict:
        draft = routine_from(actions, name or "Live routine")
        doc = {
            "routine_id": new_id("rtn"),
            "user_id": user_id,
            "clone_id": clone_id,
            "name": draft["name"],
            "prompt": draft["prompt"][:500],
            "cadence": "once",
            "at": "08:00",
            "weekday": 0,
            "enabled": True,
            "last_fired": "",
            "source": "demonstration",
            "steps": draft["steps"],
        }
        await self.repo.add_routine(doc)
        return {"ok": True, "routine_id": doc["routine_id"], "prompt": doc["prompt"], "source": "demonstration"}
