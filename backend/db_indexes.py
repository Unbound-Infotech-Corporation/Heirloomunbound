"""Idempotent MongoDB index creation. Called once at app startup.

Indexes are the single biggest production-readiness win on this app:
- `user_sessions.session_token` is hit on every authenticated request.
- `users.user_id` is hit on every authenticated request (after session lookup).
- `entries.user_id` / `companion_devices.token` / `heirs.release_token` are hit
  on every archive query, every companion poll, and every public-heir-portal
  view respectively.

Mongo's `create_index` is idempotent — if an index with the same spec already
exists, this is a no-op. Safe to run on every cold start.
"""
from __future__ import annotations

import logging

from deps import db

logger = logging.getLogger(__name__)


async def ensure_indexes() -> None:
    """Create production indexes on hot-path collections. Idempotent."""
    plans: list[tuple[str, list, dict]] = [
        # Auth — hit on every request
        ("user_sessions", [("session_token", 1)], {"unique": True, "name": "session_token_uniq"}),
        ("user_sessions", [("user_id", 1)], {"name": "user_id"}),
        ("users", [("user_id", 1)], {"unique": True, "name": "user_id_uniq"}),
        ("users", [("email", 1)], {"name": "email"}),

        # Archive — hit on Library, Twin, Dashboard, Interviewer
        ("entries", [("user_id", 1), ("created_at", -1)], {"name": "user_created"}),
        ("entries", [("user_id", 1), ("entry_type", 1)], {"name": "user_type"}),
        ("conversations", [("user_id", 1), ("started_at", -1)], {"name": "user_started"}),
        ("conversations", [("conversation_id", 1)], {"unique": True, "name": "conv_id_uniq"}),

        # Companion — hit on every poll cycle (2s) from local PC
        ("companion_devices", [("token", 1)], {"unique": True, "sparse": True, "name": "token_uniq"}),
        ("companion_devices", [("user_id", 1)], {"name": "user_id"}),

        # Heirs + public portal — release_token lookup on every portal page hit
        ("heirs", [("user_id", 1)], {"name": "user_id"}),
        ("heirs", [("release_token", 1)], {"sparse": True, "name": "release_token"}),

        # Letters
        ("letters", [("user_id", 1), ("created_at", -1)], {"name": "user_created"}),

        # Long-term memory (twin system prompt builds this every turn)
        ("memories", [("user_id", 1), ("kind", 1)], {"name": "user_kind"}),
        ("identity_facts", [("user_id", 1)], {"name": "user_id"}),

        # Skills + reminders
        ("skills", [("user_id", 1)], {"name": "user_id"}),
        ("reminders", [("user_id", 1), ("due_at", 1)], {"name": "user_due"}),

        # Personas + assistants + rooms + nudges + dashboard
        ("personas", [("user_id", 1)], {"name": "user_id"}),
        ("assignments", [("user_id", 1), ("updated_at", -1)], {"name": "user_updated"}),
        ("assignments", [("assignment_id", 1)], {"unique": True, "name": "assignment_id_uniq"}),
        ("approvals", [("user_id", 1), ("status", 1)], {"name": "user_status"}),
        ("approvals", [("approval_id", 1)], {"unique": True, "name": "approval_id_uniq"}),
        ("approvals", [("assignment_id", 1)], {"name": "assignment_id"}),
        ("connectors", [("user_id", 1), ("provider", 1)], {"unique": True, "name": "user_provider"}),
        ("twin_assistants", [("user_id", 1)], {"name": "user_id"}),
        ("owner_style", [("user_id", 1)], {"unique": True, "name": "owner_style_user"}),
        ("twin_assistants", [("assistant_id", 1)], {"unique": True, "name": "assistant_id_uniq"}),
        ("clone_messages", [("user_id", 1), ("clone_id", 1), ("created_at", 1)], {"name": "user_clone_created"}),
        ("clone_approvals", [("approval_id", 1)], {"unique": True, "name": "clone_approval_uniq"}),
        ("clone_approvals", [("user_id", 1), ("status", 1)], {"name": "clone_approval_status"}),
        ("clone_routines", [("routine_id", 1)], {"unique": True, "name": "clone_routine_uniq"}),
        ("clone_routines", [("user_id", 1), ("clone_id", 1)], {"name": "clone_routine_user"}),
        ("clone_memories", [("user_id", 1), ("clone_id", 1)], {"name": "clone_memory_user"}),
        ("clone_knowledge_gaps", [("user_id", 1), ("clone_id", 1), ("status", 1)], {"name": "clone_gap_status"}),
        ("clone_knowledge_gaps", [("gap_id", 1)], {"unique": True, "name": "clone_gap_uniq"}),
        ("clone_learning_settings", [("user_id", 1)], {"unique": True, "name": "clone_learning_user"}),
        ("clone_learning_digests", [("user_id", 1), ("created_at", -1)], {"name": "clone_digest_user"}),
        ("clone_learning_audit", [("user_id", 1), ("created_at", 1)], {"name": "clone_audit_user"}),
        ("clone_learning_spend", [("user_id", 1), ("day", 1)], {"name": "clone_spend_day"}),
        ("clone_persona_proposals", [("proposal_id", 1)], {"unique": True, "name": "clone_proposal_uniq"}),
        ("clone_persona_proposals", [("user_id", 1), ("status", 1)], {"name": "clone_proposal_status"}),
        ("rooms", [("user_id", 1), ("created_at", -1)], {"name": "user_created"}),
        ("rooms", [("room_id", 1)], {"unique": True, "name": "room_id_uniq"}),
        ("nudges", [("user_id", 1), ("date", -1)], {"name": "user_date"}),
        ("nudges", [("user_id", 1), ("kind", 1), ("date_key", -1)], {"name": "user_kind_date"}),
        ("safety_events", [("user_id", 1), ("created_at", -1)], {"name": "user_created"}),
        ("safety_events", [("event_id", 1)], {"unique": True, "name": "event_id_uniq"}),

        # Photos
        ("photos", [("user_id", 1), ("created_at", -1)], {"name": "user_created"}),

        # Avatar talks (D-ID)
        ("avatar_talks", [("user_id", 1)], {"name": "user_id"}),
        ("avatar_talks", [("talk_id", 1)], {"unique": True, "name": "talk_id_uniq"}),

        # Imports + sources
        ("imports", [("user_id", 1), ("created_at", -1)], {"name": "user_created"}),
        ("sources", [("user_id", 1)], {"name": "user_id"}),

        # Billing / fulfillment
        ("checkout_sessions", [("session_id", 1)], {"unique": True, "name": "session_uniq"}),
        ("magic_links", [("token", 1)], {"unique": True, "sparse": True, "name": "token_uniq"}),

        # Stripe webhook event-level idempotency
        ("stripe_events", [("event_id", 1)], {"unique": True, "name": "event_id_uniq"}),

        # Twin phone line
        ("twin_phone_lines", [("user_id", 1)], {"unique": True, "name": "user_id_uniq"}),
        ("twin_phone_lines", [("e164", 1)], {"unique": True, "sparse": True, "name": "e164_uniq"}),
        ("twin_phone_settings", [("user_id", 1)], {"unique": True, "name": "user_id_uniq"}),
        ("twin_phone_calls", [("user_id", 1), ("started_at", -1)], {"name": "user_started"}),
        ("twin_phone_calls", [("call_id", 1)], {"unique": True, "name": "call_id_uniq"}),
        ("twin_phone_webhook_events", [("event_key", 1)], {"unique": True, "name": "event_key_uniq"}),

        # OAuth account-linking
        ("oauth_connections", [("user_id", 1), ("provider", 1)], {"unique": True, "name": "user_provider_uniq"}),
        ("oauth_states", [("state", 1)], {"unique": True, "name": "state_uniq"}),
    ]

    created = 0
    skipped = 0
    for coll_name, keys, opts in plans:
        try:
            await db[coll_name].create_index(keys, **opts)
            created += 1
        except Exception as exc:  # noqa: BLE001
            # Most common cause: an existing index with the same name but
            # different options. Log and continue — the app still works,
            # just not optimally on this collection.
            logger.warning(f"Skipped index on {coll_name} ({opts.get('name')}): {exc}")
            skipped += 1

    logger.info(f"DB indexes ensured: {created} created/verified, {skipped} skipped")
