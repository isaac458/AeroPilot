"""The small, explicit set of actions understood by the application."""
from dataclasses import dataclass, field
from copy import deepcopy
from typing import Literal
from pydantic import BaseModel, ConfigDict, Field, model_validator


AnnotationStyle = Literal["box", "circle", "arrow", "pointer", "label", "line", "underline"]
AnnotationColor = Literal["accent", "blue", "green", "amber", "violet", "red"]
StepKind = Literal[
    "click", "double_click", "right_click", "type", "key", "wait",
    "open_app", "switch_window", "maximize_window", "minimize_window",
]
AppName = Literal[
    "none", "notepad", "calculator", "paint", "browser", "chrome",
    "explorer", "vscode", "word", "settings",
]


class ActionStep(BaseModel):
    model_config = ConfigDict(extra="forbid")
    kind: StepKind
    x: int = 0
    y: int = 0
    element_id: int = -1
    window_id: int = -1
    text: str = ""
    key: str | None = None
    app: AppName = "none"
    amount: int = 0

    @model_validator(mode="after")
    def require_key_for_key_step(self):
        if self.kind == "key" and (not isinstance(self.key, str) or not self.key.strip()):
            raise ValueError("A keyboard key is required for step kind='key'.")
        return self


class Annotation(BaseModel):
    model_config = ConfigDict(extra="forbid")
    style: AnnotationStyle
    color: AnnotationColor
    number: int
    label: str
    x: int
    y: int
    x2: int
    y2: int


class Decision(BaseModel):
    model_config = ConfigDict(extra="forbid")
    kind: Literal["answer", "done", "ask", "inspect", "open_app", "close_app", "click", "double_click",
                  "right_click", "move", "scroll", "drag", "type", "key",
                  "highlight", "wait", "switch_window", "minimize_window", "maximize_window"]
    message: str
    plan: list[str]
    annotation_style: AnnotationStyle
    annotations: list[Annotation]
    x: int
    y: int
    x2: int
    y2: int
    element_id: int
    window_id: int
    text: str
    # Text insertion and key presses are different actions. Keep this optional
    # in the shared JSON schema, then enforce it only for kind="key" below.
    key: str | None = None
    app: AppName
    amount: int
    steps: list[ActionStep] = Field(default_factory=list)

    @model_validator(mode="after")
    def require_key_for_key_action(self):
        if self.kind == "key" and (not isinstance(self.key, str) or not self.key.strip()):
            raise ValueError("A keyboard key is required for kind='key'.")
        return self

    def action_steps(self):
        """Return batched Decision items when steps are supplied, else [self]."""
        if not self.steps or self.kind in {"answer", "done", "ask", "highlight"}:
            return [self]
        if len(self.steps) > 5:
            raise ValueError("At most 5 batched steps may be returned at once.")
        items = []
        for idx, step in enumerate(self.steps, 1):
            items.append(Decision(
                kind=step.kind,
                message=f"{self.message} ({idx}/{len(self.steps)})" if self.message else f"Step {idx}: {step.kind}",
                plan=self.plan if idx == 1 else [],
                annotation_style="box",
                annotations=[],
                x=step.x,
                y=step.y,
                x2=step.x,
                y2=step.y,
                element_id=step.element_id,
                window_id=step.window_id,
                text=step.text,
                key=step.key,
                app=step.app,
                amount=step.amount,
            ))
        return items

    @classmethod
    def structured_json_schema(cls):
        """Return Gemini-compatible schema with conditional key requirements.

        Pydantic emits ``$defs``/``$ref`` for nested models. Those references are
        not accepted by Gemini's OpenAI-compatible structured-output endpoint,
        so inline every sub-schema cleanly before sending the contract.
        """
        base = cls.model_json_schema()
        other_kinds = [kind for kind in base["properties"]["kind"]["enum"] if kind != "key"]
        result = deepcopy(base)
        defs = result.pop("$defs", {})
        for field_schema in result["properties"].values():
            ref = field_schema.get("items", {}).get("$ref", "")
            if ref.startswith("#/$defs/"):
                def_name = ref.split("/", 2)[2]
                if def_name in defs:
                    field_schema["items"] = deepcopy(defs[def_name])
        result["anyOf"] = [
            {"properties": {"kind": {"enum": ["key"]}}, "required": ["key"]},
            {"properties": {"kind": {"enum": other_kinds}}},
        ]
        return result


@dataclass(frozen=True)
class Bounds:
    left: int
    top: int
    width: int
    height: int

    def point(self, x: int, y: int):
        if not (0 <= x <= 1000 and 0 <= y <= 1000):
            raise ValueError("Coordinates must be between 0 and 1000")
        return (self.left + round(x * (self.width - 1) / 1000),
                self.top + round(y * (self.height - 1) / 1000))


@dataclass
class Observation:
    hwnd: int
    title: str
    bounds: Bounds
    jpeg: bytes
    fingerprint: bytes
    elements: list
    windows: list = field(default_factory=list)
    captured_at: float = 0.0
    visual_description: str = ""
    snapshot_id: int = 0


def describe(decision: Decision):
    if decision.kind == "open_app":
        return "Open " + decision.app
    if decision.kind == "close_app":
        return "Close " + decision.app + " normally (unsaved changes may prompt)"
    if decision.kind == "type":
        return "Type text into the focused field\n" + decision.text[:250]
    if decision.kind == "key":
        return "Press " + decision.key
    if decision.kind in ("click", "double_click", "right_click", "drag", "scroll"):
        return decision.kind.replace("_", " ").title() + " at the proposed target\n" + decision.message
    return decision.message or decision.kind.title()

