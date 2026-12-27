"""Optional Emergent SDK imports.

``emergentintegrations`` is not published for native Windows. Local Ollama
providers must boot without it. Cloud chat, speech, and Stripe checkout
load the real package only when that path actually runs.
"""
from __future__ import annotations

from typing import Any

_MISSING = (
    "emergentintegrations is not installed. "
    "Set HEIRLOOM_LLM_PROVIDER=ollama for local chat, or install the cloud SDK."
)


class EmergentUnavailable(RuntimeError):
    """A cloud Emergent call was made without the optional SDK."""


def _missing(*_args: Any, **_kwargs: Any) -> Any:
    raise EmergentUnavailable(_MISSING)


try:
    from emergentintegrations.llm.chat import (  # noqa: F401
        ImageContent,
        LlmChat,
        StreamDone,
        TextDelta,
        UserMessage,
    )

    EMERGENT_CHAT_AVAILABLE = True
except ImportError:
    EMERGENT_CHAT_AVAILABLE = False

    class ImageContent:  # type: ignore[no-redef]
        def __init__(self, *args: Any, **kwargs: Any) -> None:
            _missing()

    class LlmChat:  # type: ignore[no-redef]
        def __init__(self, *args: Any, **kwargs: Any) -> None:
            _missing()

    class UserMessage:  # type: ignore[no-redef]
        def __init__(self, *args: Any, **kwargs: Any) -> None:
            _missing()

    class TextDelta:  # type: ignore[no-redef]
        content = ""

    class StreamDone:  # type: ignore[no-redef]
        pass


try:
    from emergentintegrations.llm.openai import (  # noqa: F401
        OpenAISpeechToText,
        OpenAITextToSpeech,
    )

    EMERGENT_SPEECH_AVAILABLE = True
except ImportError:
    EMERGENT_SPEECH_AVAILABLE = False

    class OpenAISpeechToText:  # type: ignore[no-redef]
        def __init__(self, *args: Any, **kwargs: Any) -> None:
            _missing()

    class OpenAITextToSpeech:  # type: ignore[no-redef]
        def __init__(self, *args: Any, **kwargs: Any) -> None:
            _missing()


try:
    from emergentintegrations.payments.stripe.checkout import (  # noqa: F401
        CheckoutSessionRequest,
        CheckoutSessionResponse,
        CheckoutStatusResponse,
        StripeCheckout,
    )

    EMERGENT_STRIPE_AVAILABLE = True
except ImportError:
    EMERGENT_STRIPE_AVAILABLE = False

    class CheckoutSessionRequest:  # type: ignore[no-redef]
        def __init__(self, *args: Any, **kwargs: Any) -> None:
            _missing()

    class CheckoutSessionResponse:  # type: ignore[no-redef]
        pass

    class CheckoutStatusResponse:  # type: ignore[no-redef]
        pass

    class StripeCheckout:  # type: ignore[no-redef]
        def __init__(self, *args: Any, **kwargs: Any) -> None:
            _missing()
