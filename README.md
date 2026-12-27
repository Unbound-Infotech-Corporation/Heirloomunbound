# Heirloom Unbound

Heirloom Unbound is a local-first digital twin and family archive. You sit with your Twin in a quiet chat window. The Twin speaks from what you filed. Ask does not file. File this sitting is explicit.

Product version: **0.5.1**

## What you open

The Windows studio is the owner product (`desktop/Heirloom/`). After Getting started it lands on the chat-first Twin.

- **File → Settings** holds look, vault folder, tokens, and optional bridges.
- **+ Capabilities** opens Tell Your Story, Voice and Avatar, Memory Vault, Letters and Heir Portal, Workstation and Add-Ons, Grok Bot, Cursor, Ask another AI, and Share Screen.
- Workstation Mode keeps Assist, Models, Mixer, and the rest of the suite. Chat stays here when you come back.

The React app is the public, marketing, and heir-token surface. Heirs inherit the Twin, not Assist.

## Local models first

The talking mind starts at the **Standard** floor: `qwen3.5:9b` or `qwen3:14b`. Weak 1B–3B tags are never the default.

| Quality | Daily mind | When it fits |
|---|---|---|
| Standard | `qwen3.5:9b` / `qwen3:14b` | 16 GB RAM or an 8–12 GB GPU |
| Pro | `qwen4:35b-a3b`, escalate to 122B–125B MoE | 32 GB RAM or 24 GB GPU |
| Studio | `qwen3.5:122b-a10b` / `qwen3.8-flash-next` | 100 GB RAM or 48 GB GPU |
| Dedicated PC | `qwen3.5:397b-a17b` / `deepseek-v4-flash` | Twin Box class hardware |

Share Screen stays off until you opt in and confirm. Captures stay on this computer. Local Ollama vision is `qwen2.5vl:7b` or `qwen2.5vl:3b`.

Ollama can keep models on another drive. Set `OLLAMA_MODELS` before pulling if this disk is small.

## Getting started

One button: **Get everything ready**. Default vault: `Documents\HeirloomVault`. No tokens, no vendor email, no model SKUs on that path.

Install sizes follow free disk:

- **Small** 5–12 GB — hearing and a lite vault
- **Medium** 40–70 GB — Standard talking mind
- **Large** 100–160 GB — local vision and likeness engines
- **Dedicated PC** 200 GB+ — this machine exists for Heirloom Unbound

Then clone your voice and take three photos when you are ready. Optional copied-voice vendors stay in Settings, never on first-run.

Grok Bot, Cursor, Bring Your Own AI, and Share Screen are opt-in. Your local Twin stays private and in charge. Confirm before any note or question leaves this computer.

## Optional bridges

- **Grok Bot** — grok.com helper. Free tier first. Paid only if you choose to upgrade. Confirm prepares a local note. You open Grok Bot and paste it.
- **Cursor** — optional workstation tool. Heirloom Unbound writes a task brief in a project folder.
- **Bring Your Own AI** — Claude (Anthropic), OpenAI, Grok (xAI), Gemini (Google), or an OpenAI-compatible endpoint. Keys stay in Credential Locker. Test connection sends a tiny check and reports in plain language.

## Run locally

Backend:

```bash
cd backend
uvicorn server:app --host 0.0.0.0 --port 8001 --reload
```

Frontend:

```bash
cd frontend
yarn start
```

Auth for API tests: seeded Mongo session Bearer token. See `backend/tests/conftest.py` and `auth_testing.md`.

Windows studio publish:

```text
dotnet publish desktop/Heirloom/Heirloom.csproj -c Release -r win-x64 -o desktop/dist/Heirloom-ready /p:WindowsPackageType=None /p:PublishTrimmed=false
```

Installer notes: [`desktop/installer/README.md`](desktop/installer/README.md). Twin Box: [`box/README.md`](box/README.md). Rooms and clones: [`UNBOUND.md`](UNBOUND.md). VR: [`docs/VR.md`](docs/VR.md).

## Tests

```bash
cd backend && python -m pytest -q
```
