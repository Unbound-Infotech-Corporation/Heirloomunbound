"""Quiet expected Twin Box guardrail logs.

``model_router`` still emits the refusal. On ``HEIRLOOM_BOX=1`` that line is
the local-only policy working, so it is recorded at DEBUG rather than ERROR.
"""
from __future__ import annotations

import logging


class QuietBoxSpeechGuard(logging.Filter):
    """Expected HEIRLOOM_BOX speech refusals are guardrails, not request failures."""

    _NEEDLES = (
        "HEIRLOOM_BOX refused cloud speech provider",
        "HEIRLOOM_BOX refused cloud speech-to-text",
    )

    def filter(self, record: logging.LogRecord) -> bool:
        if record.levelno < logging.ERROR:
            return True
        try:
            message = record.getMessage()
        except Exception:  # noqa: BLE001
            return True
        if any(needle in message for needle in self._NEEDLES):
            record.levelno = logging.DEBUG
            record.levelname = "DEBUG"
        return True


def install_box_speech_log_filter() -> None:
    logging.getLogger("model_router").addFilter(QuietBoxSpeechGuard())
