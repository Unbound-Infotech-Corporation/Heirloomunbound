"""Observer notes in the Twin prompt. Lower priority than filed vault entries."""
from __future__ import annotations

from dataclasses import dataclass

from observer_learn import jaccard, tokenize
from observer_store import HIGH_CONFIDENCE, ObserverStore, observer_dir, observer_enabled

WATCHED_SOURCE = "from what I've watched"

# The prompt carries a short, relevant slice of watched notes, never the whole store.
# Thousands of pending notes once made a 1.3 MB system prompt that timed out every turn.
OBSERVER_PROMPT_NOTES = 24
OBSERVER_NOTE_CHARS = 280
OBSERVER_BLOCK_CHARS = 6000


@dataclass(frozen=True)
class ObserverAttach:
    block: str
    citation: str
    relied: bool


def relies_on_watched(query: str, notes: list[dict]) -> bool:
    query_tokens = set(tokenize(query))
    if not query_tokens:
        return False
    for note in notes:
        note_tokens = set(note.get("tokens") or tokenize(str(note.get("text") or "")))
        if not note_tokens:
            continue
        if len(query_tokens & note_tokens) >= 2:
            return True
        if jaccard(query_tokens, note_tokens) >= 0.34:
            return True
    return False


def observer_prompt_block(notes: list[dict]) -> str:
    if not notes:
        return ""
    lines = [
        "OBSERVER BACKGROUND (lower priority than CORE, STABLE FACTS, and PASSAGES the owner filed. "
        "These are inferences from watching the screen, not filed memory. "
        "If an answer depends on this section, the source label is "
        f"\"{WATCHED_SOURCE}\". If neither the filed passages nor this section answer, "
        "say you don't remember. Never present a watched inference as something they filed.):"
    ]
    used = len(lines[0])
    for note in notes:
        kind = note.get("kind") or "note"
        confidence = float(note.get("confidence") or 0)
        status = note.get("status") or "pending"
        text = " ".join(str(note.get("text") or "").split())
        if len(text) > OBSERVER_NOTE_CHARS:
            text = text[: OBSERVER_NOTE_CHARS - 1].rstrip() + "\u2026"
        line = f"- ({kind}, {status}, confidence {confidence:.2f}) {text}"
        if used + len(line) + 1 > OBSERVER_BLOCK_CHARS:
            break
        lines.append(line)
        used += len(line) + 1
    return "\n".join(lines)


def select_for_prompt(notes: list[dict], query: str, limit: int = OBSERVER_PROMPT_NOTES) -> list[dict]:
    """Most relevant notes first, then accepted, confidence, and recency. Near-duplicates drop."""
    if len(notes) <= limit:
        return list(notes)
    query_tokens = set(tokenize(query or ""))

    def rank(item: tuple[int, dict]) -> tuple:
        index, note = item
        tokens = set(note.get("tokens") or tokenize(str(note.get("text") or "")))
        overlap = len(query_tokens & tokens) if query_tokens else 0
        score = jaccard(query_tokens, tokens) if query_tokens and tokens else 0.0
        accepted = str(note.get("status") or "").strip().lower() == "accepted"
        return (overlap >= 2 or score >= 0.34, accepted, score, float(note.get("confidence") or 0), str(note.get("created_at") or ""), index)

    picked: list[dict] = []
    seen: set[str] = set()
    for _, note in sorted(enumerate(notes), key=rank, reverse=True):
        key = " ".join(str(note.get("text") or "").lower().split())[:120]
        if not key or key in seen:
            continue
        seen.add(key)
        picked.append(note)
        if len(picked) >= limit:
            break
    return picked


def apply_source_label(citation: str, relied: bool) -> str:
    if not relied:
        return citation or ""
    current = (citation or "").strip()
    if WATCHED_SOURCE in current:
        return current
    if current:
        return f"{current} · {WATCHED_SOURCE}"
    return WATCHED_SOURCE


def block_grounded_miss(grounded_miss: bool, watched_relied: bool) -> bool:
    """Vault silence stands unless a watched note actually bears on the question."""
    return bool(grounded_miss) and not watched_relied


def notes_for_prompt(notes: list[dict], *, audience: str, heir_surface: bool = False) -> list[dict]:
    """Accepted notes, plus the owner's high-confidence pending notes."""
    heir = heir_surface or (audience or "").strip().lower() == "heir"
    picked: list[dict] = []
    for note in notes:
        if str(note.get("source") or "") == "vr_gaze":
            continue
        status = str(note.get("status") or "pending").strip().lower()
        if status == "accepted":
            picked.append(note)
        elif not heir and float(note.get("confidence") or 0) >= HIGH_CONFIDENCE:
            picked.append(note)
    return picked


def attach_observer_context(
    citation: str,
    query: str,
    *,
    audience: str = "owner",
    heir_surface: bool = False,
    notes: list[dict] | None = None,
    enabled: bool | None = None,
    store: ObserverStore | None = None,
) -> ObserverAttach:
    """No-op unless the observer is on. Heirs only receive accepted notes."""
    if enabled is None:
        enabled = observer_enabled()
    if not enabled:
        return ObserverAttach("", citation or "", False)
    if notes is None:
        try:
            active = store or ObserverStore(observer_dir())
            notes = active.background_notes(audience=audience, heir_surface=heir_surface)
        except OSError:
            notes = []
    notes = notes_for_prompt(notes, audience=audience, heir_surface=heir_surface)
    notes = select_for_prompt(notes, query)
    block = observer_prompt_block(notes)
    relied = bool(block) and relies_on_watched(query, notes)
    return ObserverAttach(block, apply_source_label(citation, relied), relied)


def nightly_digest_markdown() -> str:
    if not observer_enabled():
        return ""
    try:
        return ObserverStore(observer_dir()).digest_section()
    except OSError:
        return ""
