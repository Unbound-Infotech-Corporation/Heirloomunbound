# Clone Assistant

A pop-out window in the Windows Companion for talking to more than one clone. The owner's twin is the default clone. Every other clone has its own name, icon, persona, voice, model tier, skills, chat, and memory scope. The model is the one already on the box (Ollama). Nothing in this window calls a cloud model.

Open it from the tray (**Clone Assistant**) or with **Ctrl+Alt+J**.

## What you see

The window is the dark studio chrome (`#121110` / `#1C1A18`, gold `#D4A373`).

- The clone's icon sits in a circle at the top, with the name under it. Until you pick another, that icon is the gilded bust.
- A row of small avatars switches clones. **+** opens the new-clone dialog: name, one of the three bundled icons (or a PNG/JPEG you upload), persona, voice, model tier, skills, and the extra tools below.
- The conversation is under that. A multi-line box, **Mic** (click to leave it on, hold to talk and send), **Send**, and **Speak** for a spoken reply.
- Tool work shows up in the thread (`Searching files...`). Anything that changes a file, a draft, or this PC waits on an **Approve** card. **Not now** drops it. A delete says **Delete** and does not run on a plain approve from any other card.

Edit, duplicate, and delete are on the window. The twin cannot be deleted. Duplicate makes a specialist with its own chat, not a second twin.

The same three icons show on the clones list in Settings.

## Where it lives

| Piece | Where |
|---|---|
| Profiles | `twin_assistants` (the existing clone collection), plus `icon`, `instructions`, `voice`, `model_tier`, `skills`, `memory_scope`, `phase2`, `documents_folder`, `is_default` |
| Chat | `clone_messages`, one history per clone |
| Approvals | `clone_approvals`. A pending card runs once. Approving it again does not run it again. |
| Routines | `clone_routines`. Listing what is due does not run it. |
| Window | `desktop/Heirloom.Companion/CloneAssistantWindow.xaml` |
| Icons | `backend/static/clone-icons/` and `desktop/Heirloom.Companion/Assets/clone-icons/` |

`GET /api/clones` still lists them for the phone and the web. The window's turn, hearing, speech, and approvals are under `/api/clone-assistant`. Hearing is local Whisper. Speech is Chatterbox on this box. If either isn't installed, the window says so.

Memory: the twin reads approved vault cards (the same grounding as Twin chat). Any other clone remembers only what it kept for itself. `none` remembers nothing.

Skills, off until you turn them on for that clone: calendar, email, file search, notes, reminders, web, vault search. They are the local tools from the skills work. Email and calendar only read and draft. There is no send.

## Safety

- No cloud model, no cloud speech. A failed local model says the model isn't answering.
- Heirs get `owner_only`. This window is the owner's.
- Read tools run and show their work. Drafts, notes, reminders, file changes, clipboard writes, screenshots, form fills, and submits wait for **Approve**.
- Delete and form submit are marked explicit. The card is the confirmation.
- Commands are an allowlist: `whoami`, `hostname`, `where <name>`, `Get-Date`, `Get-Location`, `Get-ChildItem`. Anything with a pipe, redirect, or extra statement is refused.
- File move, copy, rename, and delete have to stay inside the folder you set on the clone. A `..` in a document name is reduced to the file name inside that folder.
- A routine that comes due is only a prompt. It runs when you approve that run. It does not send mail on its own.
- Handing work to another clone waits for Approve. The other clone still has to get its own approval for anything that changes something. A handoff cannot start another handoff.
- The twin's PC tools stay off unless you opt that clone in.

## Also wired, still limited

These are off until the clone's own switch is on.

| Switch | What it does now |
|---|---|
| This PC | Open an app or http(s) link, move/rename/copy/delete inside the folder, the command allowlist, clipboard, screenshot. The Companion does it after Approve. |
| Browser | Read can be offered when Playwright is installed. Fill and submit wait for Approve. Submit is explicit. If Playwright isn't installed, the reply says browser automation is not installed. |
| Planner | Splits a request on "then" and marks the step that needs Approve. It does not run those steps by itself. |
| Routines | Daily, weekly, or once, stored on the box. `GET /api/clone-assistant/due` only lists them. |
| Handoff | "Ask Research to …" becomes an approval, then a turn on that clone. |
| Images | If ComfyUI is not answering on `127.0.0.1:8188`, the reply is that image generation is not installed. A workflow is not submitted. |
| Documents | Markdown or a docx name, written by the Companion into the clone's folder after Approve. |

## Overnight

History, the questions it could not answer, and the 3 a.m. pass are in [self-learning.md](self-learning.md). Outside models stay off until you turn one on.

## Live Control

Driving the PC from the same window — screen stream, voice, overlay, and the safety stop — is in [live-control.md](live-control.md).

## What's left

- ComfyUI is detected, not driven. There is no default graph.
- Playwright is detected. The Companion opens the link; it does not fill a page by itself yet.
- Hearing and speech need Whisper and Chatterbox on the box. The window does not download them.
- The screenshots in this folder are rendered mocks of the WPF window (empty, a turn with a file search and an email approval, the new-clone dialog, the switcher). The Companion itself builds on the Windows CI job.
- Power actions (sleep, shutdown, restart) are not on this window.

## Screenshots

- [empty.png](empty.png) — twin selected, nothing said yet
- [conversation.png](conversation.png) — file search in the thread, email draft waiting
- [new-clone.png](new-clone.png) — name, icon, persona, voice, tier, skills
- [switcher.png](switcher.png) — the three bundled icons, twin first
