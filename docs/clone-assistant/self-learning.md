# What the clone learns overnight

Every question, reply, and tool step stays with that clone. Once a day the box looks back at what it could not answer, tries again from what is already on the PC, and only then asks an outside model you turned on. Personal questions stay here.

Open it from the Clone Assistant window (**History**, **Learned**, **Sources**) or from Settings on the web, under the clone list.

## History

A turn stores the text you typed or the line the microphone heard, the reply, and each tool step. Search is per clone. **Copy** exports the visible history as plain text. The same list is `GET /api/clone-assistant/learning/history` and `GET /api/clone-assistant/learning/history/export?format=text`.

Retention defaults to **keep forever**. You can also keep 1 year, 90 days, 30 days, or 7 days. Older lines drop on the next nightly pass, and search hides them as soon as you change the setting. The cap on one export is 2,000 lines.

## What becomes a gap

A question is filed in `clone_knowledge_gaps` when any of these are true:

- The reply says it does not know, or the local model is not answering.
- The reply includes a low self-rating, written as `[confidence: 0.2]` (under 0.45).
- The question needed a fact and the grounding was thin (under 0.35).
- You mark the answer wrong, or you correct it.

Status moves from `open` to `researching`, then to `answered` or `needs_user`. Each try is stored with the source and whether it hit, missed, or was blocked. Citations sit on the answer.

## The nightly pass

The box checks every 15 minutes, the same kind of startup loop as the standing routines. It runs once the local clock has reached the quiet hour (default **3:00**) and it has not already run since that hour. The timezone is an IANA name, default `UTC`. **Run now** does the same pass immediately.

For the last day it files preferences you stated ("I prefer…", "remember that…") as reversible memories with the message they came from. A line like "be more brief" becomes a voice change you approve before it is added to that clone's instructions.

Then, for up to 20 open gaps:

1. Notes and `.md` / `.txt` files in that clone's documents folder, on this PC.
2. The local Ollama model, which is always available.
3. If the question is not personal, Odysseus on the LAN, with only the redacted question.
4. If you chose **On its own**, each outside model you enabled, still with only that redacted question. **Ask me first** stops before this step and leaves the gap as something to ask you.

Two sources that agree can close the gap. A single outside page does not. A personal question is never closed on its own; the candidate answer waits as `needs_user`. An accepted answer is written back as a memory the next reply can use. **Revert** drops that memory.

The morning note is **What I learned**, on the Learned tab and in Settings. Counts of gaps opened, answered, and waiting on you sit under it, with the average confidence of the answers it kept.

## Sources

| Source | Kind | On by default |
|---|---|---|
| Local Ollama | on this PC | yes |
| OpenAI, Anthropic, Google Gemini, xAI Grok, Groq, OpenRouter, Mistral, Perplexity | paid, opt in | no |
| OpenRouter free models, Groq free tier | free, opt in | no |

A key is sealed with `HEIRLOOM_BYO_KEY` before it is stored (`enc:v1:`). The screen shows a short preview. The key is not written into the repo, the audit log, or the morning note. Saving a key needs that environment value; without it the box refuses the save.

Spend caps are estimates, not a bill from the vendor: about 1–3 cents per 1,000 tokens depending on the model, with a 1 cent minimum on a paid call. Defaults are $0.50 a day and $5 a month per provider, and $1 a day and $10 a month across all of them. A call that would pass a cap is not sent. Free tiers and Ollama cost nothing toward the cap. Each provider can be limited to specific clone ids; blank means every clone.

**Ask me first** is the default. **On its own** lets an enabled provider run during the nightly pass.

## What never leaves the box

Heir data, vault notes, documents, and personal questions stay local. The outbound text is the question after a redaction pass (email, phone, SSN, card, street address, and any private memory that was quoted) plus a public note that does not contain those memories. Odysseus gets that same redacted question and nothing from the vault.

Every outside attempt, including the ones that were blocked, is an audit row you can read at `GET /api/clone-assistant/learning/audit`. A blocked row has an empty `sent` field and a reason (`personal`, `ask_first`, `provider_daily`, `global_daily`, …).

## Also wired, still limited

- Provider HTTP is real (OpenAI-style, Anthropic, and Gemini). CI exercises it with a stand-in, not a live key.
- If Odysseus is not configured, that step is a miss and the pass continues.
- Folder search reads text files in the clone's documents folder. It does not walk the whole vault.
- A voice change is one approved line added to the instructions, not a rewrite of the persona.
- The pictures below are rendered mocks of the Settings panel and the morning note. The Companion itself builds on the Windows CI job.

## Pictures

- [learning-digest.png](learning-digest.png) — What I learned, with the counts under it
- [learning-settings.png](learning-settings.png) — quiet hour, caps, and sources that start off
