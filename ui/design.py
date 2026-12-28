"""Shared visual tokens for the AeroPilot desktop workspace."""
from dataclasses import dataclass


@dataclass(frozen=True)
class Design:
    surface0: str = "#000000"
    surface1: str = "#050505"
    surface2: str = "#000000"
    surface3: str = "#0D0D0D"
    selected: str = "#161616"
    divider: str = "#2C2C2C"
    border: str = "#3A3A3A"
    ink: str = "#EDEDED"
    secondary: str = "#8A8A8A"
    muted: str = "#8A8A8A"
    line: str = "#3A3A3A"
    white: str = "#ffffff"
    accent: str = "#EDEDED"
    accent_soft: str = "#161616"
    teal: str = "#EDEDED"
    danger: str = "#ef4444"
    status_green: str = "#55D6A4"
    status_amber: str = "#E8A33D"
    status_red: str = "#F07878"
    radius: int = 6
    composer_radius: int = 10
    spacing: int = 4
    fast: int = 140
    normal: int = 230
    icon: int = 18


D = Design()
_accent = D.accent
ACCENTS = {
    "Mono": ("#EDEDED", "#161616"),
    "Amber": ("#E8A33D", "#3A2F1E"),
    "Indigo": ("#6366F1", "#25263B"),
    "Ocean": ("#57d8d0", "#203f45"),
    "Plum": ("#c29ae3", "#453451"),
}


def accent_colors(_name=None):
    return ACCENTS["Mono"]


def set_accent(_name=None):
    global _accent
    _accent = ACCENTS["Mono"][0]


def accent():
    return _accent

