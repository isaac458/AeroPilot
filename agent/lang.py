"""The language of AeroPilot's own messages: Arabic for Arabic requests, English otherwise.

The model already answers in any language. This covers only the fixed strings the app writes itself.
"""
import re

_ARABIC = re.compile(r"[\u0621-\u064a\u0671-\u06d3]")
_current = "en"


def detect(text):
    text = str(text or "")
    letters = sum(c.isalpha() for c in text)
    return "ar" if letters and len(_ARABIC.findall(text)) / letters >= 0.3 else "en"


def note(text):
    """Remember the language of the latest user request."""
    global _current
    if any(c.isalpha() for c in str(text or "")):
        _current = detect(text)


def tr(english, arabic, text=None):
    language = detect(text) if any(c.isalpha() for c in str(text or "")) else _current
    return arabic if language == "ar" else english
