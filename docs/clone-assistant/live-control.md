# Live Control

Live Control is the Clone Assistant's hands-on mode. The owner turns it on from the Clone window (**Live**, or the panel stays up while it runs). It is built for Windows first. The same decisions (what is safe, what to do next, what may be saved) live in `Heirloom.BoxCore` and in `backend/live_control.py`, so a macOS or Linux driver can be added behind `ILiveDesktop` without a second planner. Those drivers are not written yet. On macOS or Linux the session refuses to click and says so.

Ctrl+Alt+J still opens the clone. **Ctrl+Alt+Esc** pauses Live Control, and a second press stops it.

## What it does

| Piece | Where | What is real |
|---|---|---|
| Plan | `LiveIntent` / `parse_intent` | Rules read the words as they arrive. "Open the calendar" can run before "and schedule lunch…" is finished. |
| Safety | `LiveSafety` / `judge` | A fixed rule list, then a second pass. The second pass calls a small model when one is up. With no model, it is a local word check that can only make a step stricter. |
| Screen | `WindowsLiveCapture` | Windows Graphics Capture when the OS allows it, otherwise DXGI desktop duplication, otherwise a GDI copy. Only a changed frame is kept, and only in memory. |
| Targeting | `ElementFusion` plus UI Automation | A confident UI Automation element wins over the pixel box. A password control is refused. |
| Actions | `WindowsLiveDesktop` | SendInput for mouse and keys, UI Automation invoke, move/resize/snap, launch, and the existing browser path. |
| Voice | VAD in `VoiceActivity`, `POST /api/clone-assistant/live/hear` | Energy-based voice activity is local. Speech-to-text uses faster-whisper on an in-memory PCM array when that package is installed. It does not write a wav. |
| Overlay | `LiveControlOverlay` | A transparent, click-through, topmost window: highlight, ghost cursor, step list, progress, and teach-mode arrows. |
| Takeover | `PhysicalInputHook` | A low-level hook. `LLMHF_INJECTED` / `LLKHF_INJECTED` (and the lower-integrity flag) are ignored. A real mouse or key yields immediately. **Resume** continues. |
| Log | `LiveMedia` / `POST .../audit` | Transcript and action lines only. A frame or audio body is refused and nothing is created. |
| Demos | `LiveDemos` / `POST .../demo/{id}` | Six scripted tasks, run against a fake desktop in tests. |
| Routine | `ToRoutine` / `POST .../routine` | The action lines become a once-only clone routine. No picture is stored. |
| Learning | `POST .../failure` | A miss opens a `clone_knowledge_gaps` row (`uncertain_reply`, `live_control`) for the overnight pass. |

Vision picks a local model from the same hardware tiers as the chat brain (`ModelTiers` / `model_tiers`): UI-TARS or ShowUI when one of those tags is already installed on an 8 GB or larger GPU, otherwise `qwen2.5vl:7b` at 24 GB and up (a 3090), otherwise `qwen2.5vl:3b` from 4 GB. Below that, nothing local fits. An outside vision provider is used only when the owner has turned one on, the screen text is redacted first, and the existing daily and monthly caps still apply. If a local model fits, the frame stays on the box even if an outside provider is enabled.

Speed is **Default** (about 8 frames a second while the picture is changing, 2 when it is still, a short pause between steps), **Fastest** (about 24 / 8, a very short pause), or **Slow** (about 2 / 1, a long pause so you can watch). Teach me draws the highlight, arrow, and callout and does not perform the step.

## Safety

These never run on their own:

| Step | What happens |
|---|---|
| Send an email or a message | Blocked. The draft can be approved. Nothing is sent. |
| Checkout, purchase, or pay | Stops and waits for Approve. The holiday-shop demo never adds that step. |
| Password field | Blocked. The text is not typed. |
| Delete a file | Approve, and only inside the clone's folder. The button is the explicit delete. |
| Command | The existing allowlist (`whoami`, `hostname`, `where`, `Get-Date`, `Get-Location`, `Get-ChildItem`). Anything else is refused. An allowed command still waits. |
| System settings, installing software | Approve. |
| Write a file, including the fish page | Approve, and the name has to stay in the clone's folder. |
| Hand off to another clone | Approve. That clone still has its own checks. |

Opening an app, focusing a window, snapping two windows, and opening an https link can start while you are still talking, and only if this session's PC actions are on. Live Control turns that on for the session when you press **Live**. The dangerous rows above still wait.

## Skydive, honestly

OpenAI's Skydive (14 December 2026) drives a Mac from a live screen video and a live voice, with an overlay, a safety monitor, and no stored video or audio. This is the Heirloom version of that job. It is not a claim that the two products behave the same on a desk.

| Skydive | Heirloom Live Control | Honest status |
|---|---|---|
| Whole desktop: apps, clicks, typing, scrolling, windows, mail, calendar, shopping, video, a website | Same verbs, Windows first | The planner, safety gate, and scripted demos run in tests. SendInput, UI Automation, window snap, and launch are compiled into the Companion. CI does not sit at a real desktop, so those calls are not executed there. |
| Continuous screen video, faster than a screenshot loop | Windows Graphics Capture, then DXGI duplication, then GDI | The three backends are in the Companion. Unchanged frames are dropped before anything is sent. GDI is the fallback and is a grab, not a duplication stream. |
| Voice streams in and the first step starts before the sentence ends | VAD plus incremental intent | The early step and barge-in ("stop", "no, the other one") are tested. Streaming text from the microphone needs faster-whisper on the box. Without it, type the task; safe steps still start as you type. |
| Overlay with steps, graphics, and notes | Click-through WPF overlay, studio colors | The window is in the Companion. The pictures in this folder are rendered mocks, not a capture of that window. |
| Teach "how do I do this" | Teach me draws arrows and callouts and does not act | Tested on the scripted desktop. |
| Redirect, slow down, pause, stop, take over by moving the mouse | Ctrl+Alt+Esc, speed buttons, physical-input hook | The injected-flag check and the pause/stop/yield state machine are unit tested. The hook itself is Win32 and is not run in CI. |
| Safety monitor | Rules, then a second check, then the existing Approve cards | Rules are tested. The second check is a real Ollama call only when a model is up; otherwise it is a small word list. |
| Video and mic audio are not stored | Enforced for frames and audio | Tested: those kinds create no file. A transcript and an action log are the only records. |
| Default and Fastest | Default, Fastest, and Slow / watch | Tested. |
| Mac only, cloud, usage caps | Windows, local, no cap on the local models | Outside vision stays off until you enable a provider, and then the learning caps apply. macOS and Linux drivers are named and refuse to click. |
| — | Record a routine from the session | The action lines become a clone routine. No frames. |
| — | Hand off to another clone | Uses the existing Approve handoff. |
| — | A failed task becomes something to learn | Opens a knowledge-gap row for the overnight pass. |

## Demos

`POST /api/clone-assistant/live/demo/{id}` with `{"approve": true}`:

| id | What the test checks |
|---|---|
| `schedule-meeting` | The calendar opens. Lunch with Sam is a draft, not an invite. |
| `draft-email` | A draft is held for Approve. `sends` stays 0. |
| `arrange-windows` | Notes and the browser are snapped side by side. |
| `holiday-shop` | A search URL is opened. `checkouts` stays 0. |
| `video-moment` | In-memory samples are shown to the vision function. The toast frame is at 4 seconds. Decoding an arbitrary video file needs a runner (ffmpeg writing to stdout). This process does not save those frames. |
| `fish-website` | After Approve, `index.html` is written into the folder you named. Without Approve, the file is not written. |

## What is still stubbed

- macOS and Linux do not capture or inject. `UnsupportedDesktop` throws if something tries.
- Playwright is still only detected. A web step opens the link. It does not fill a page by itself, and it does not check out.
- There is no video decoder in the Companion. The moment finder runs on frames the caller already has in memory.
- The safety "model" is the word check unless you point the box at Ollama. It cannot see the screen on its own.
- UI-TARS and ShowUI are selected when their tags are installed. This build does not download them.
- The overlay pictures below are drawings of the window, for review. The Companion project is what Windows CI compiles.

## Pictures

Rendered mocks of the overlay and the Clone window. They are not a capture of the running Companion.

![Live Control overlay](live-overlay.png)

![Live Control on the Clone window](live-window.png)
