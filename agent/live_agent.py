"""Gemini Live host for OpenSkydive's Windows execution engine.

The persistent event loop and cancellable function-call pattern are adapted
from OpenSkydive v0.1.4's MIT-licensed LiveAgent design. Mouse, keyboard and
text input use its Windows Executor under AeroPilot's approval and Control.
"""
import copy
from dataclasses import dataclass
import logging
import os
import re
import threading
import time

from PySide6.QtCore import QObject, Qt, Signal
from PIL import Image

log = logging.getLogger(__name__)

# How long a speech pause may wait for a transcript (noise never produces one).
VOICE_PAUSE_TIMEOUT_SECONDS = 3.0
# Give the target app time to repaint before the verification frame is taken.
SCREEN_SETTLE_SECONDS = 0.25
APP_WINDOW_STARTUP_TIMEOUT_SECONDS = 12.0

from agent import lang
from agent.click_gate import verify_click_target
from agent.contracts import Bounds, Decision, Observation, describe
from agent.control import ActionInterrupted, Cancelled, Control, ReplanRequested
from agent.interruption import InputMonitor
from agent.orchestrator import Events as AgentEvents
from agent.openskydive_task import OpenSkydiveTaskAgent, create_openskydive_provider
from agent.openskydive_execution import OpenSkydiveWindowsExecutor
from agent.planning import PlanningServices
from agent.validation import KEYS, is_global_hotkey, is_sensitive_action, requires_approval, validate
from audio.commands import voice_command
from audio.openskydive_live import OpenSkydiveVoice
from audio.voice import VoiceEvents
from computer.accessibility import element_at_point, elements as uia_elements, taskbar_hwnd
from computer.browser_bridge import SHARED_BRIDGE
from computer.capture import difference, observe_image, region_difference, scene_changed, zoom_region_with_grid
from computer.ocr import warm_ocr_worker
from computer.office_tools import create_excel_workbook, create_word_document, open_office_file
from computer.driver import (
    APP_NAME_ALIASES, APP_PROCESSES, APP_TITLES, DesktopDriver, StaleObservation,
    launch_installed_app,
)
from computer.observation_stream import DesktopStream
from agent.task_diagnostics import emit as diagnostic
from computer.target_resolver import (
    resolve_target, subscription_intent, subscription_label_conflicts,
)
from computer import windows as win
from providers.connection import warm_endpoint
from providers.manager import create_provider
from agent.openskydive_bridge import (
    command_to_action, command_to_draw, parse_command,
)
from vendor.openskydive.openskydive import draw as openskydive_draw
from vendor.openskydive.openskydive.live.agent import TOOLS as OPEN_SKYDIVE_TOOLS


OPEN_SKYDIVE_SYSTEM_INSTRUCTION = """AeroPilot Windows host rules:
- Mouse, keyboard and text commands execute through OpenSkydive's Windows Executor. AeroPilot supplies the current frame and enforces validation, consent, approval, pause, takeover and emergency-stop controls around each command. Never claim an action succeeded unless the tool result says it did.
- Do not bypass the user's saved approval mode. Sensitive actions always require the separate AeroPilot approval flow.
- Do not request or transmit screen frames when screen-sharing consent is off. Local observation consent and provider-sharing consent are separate.
- Before any request to create, build, design or edit a multi-step artifact inside an app, call task(op="delegate", text=...) with the user's complete goal. This includes a new CapCut project, video edit, Blockbench model, 3D object, presentation or spreadsheet, even when it is all in one app. When AeroPilot has an explicitly consented whole-desktop Windows-MCP helper, that task is routed there; otherwise AeroPilot uses OpenSkydive's task planner. This rule overrides generic advice to open an app and act directly. Do not stop after opening the app or replace the delegated workflow with a few direct clicks.
- Use direct act/find only for a single simple action or a quick screen question. After three failed searches for the same target, try a different approach or report that the control was not found; do not repeat the search.
- Wait for the delegated task's result before claiming completion. If its app setup or action fails, report the specific failure to the user.
- Keep spoken replies brief and in the user's language.
- On-screen guides teach, they never decorate. Draw only when the user explicitly asks where something is, how to do it, or to be shown. When the user asks you to do it, act and draw nothing. Never draw around a routine action.
- Guide one step at a time: one mark on the control needed now, with a label of 1-4 words in the user's language. When the user has done that step, clear it and mark the next. Use an answer card only for an explanation that needs sentences. Clear all marks when the guide ends or the topic changes.
"""


COORDINATE_SPACE = "full_desktop_0_1000"


def arrow_to_element(rect, bounds, reach=90.0):
    """Return an outside-to-edge arrow for a fresh UIA/OCR target rectangle.

    Arrow coordinates are global physical pixels. The origin is selected from
    a screen-safe corner and the tip stops a few pixels outside the control so
    the arrowhead does not obscure the exact click target.
    """
    left, top, right, bottom = (float(v) for v in rect)
    if right < left:
        left, right = right, left
    if bottom < top:
        top, bottom = bottom, top
    center_x, center_y = (left + right) / 2.0, (top + bottom) / 2.0
    bound_left = float(getattr(bounds, "left", 0))
    bound_top = float(getattr(bounds, "top", 0))
    bound_right = bound_left + float(getattr(bounds, "width", 0))
    bound_bottom = bound_top + float(getattr(bounds, "height", 0))
    margin = 12.0
    candidates = []
    for dx, dy in ((-1, -1), (1, -1), (-1, 1), (1, 1)):
        start = ((left if dx < 0 else right) + dx * reach,
                 (top if dy < 0 else bottom) + dy * reach * 0.6)
        in_bounds = (bound_left + margin <= start[0] <= bound_right - margin and
                     bound_top + margin <= start[1] <= bound_bottom - margin)
        candidates.append((not in_bounds, start))
    start = next((point for invalid, point in candidates if not invalid), candidates[0][1])

    # Intersect the ray with a six-pixel-expanded target box: the tip visibly
    # lands on the control without drawing across the label or its hit centre.
    half_w = max(1.0, (right - left) / 2.0 + 6.0)
    half_h = max(1.0, (bottom - top) / 2.0 + 6.0)
    dx, dy = start[0] - center_x, start[1] - center_y
    tx = float("inf") if abs(dx) < 1e-9 else half_w / abs(dx)
    ty = float("inf") if abs(dy) < 1e-9 else half_h / abs(dy)
    scale = min(tx, ty, 1.0)
    end = (center_x + dx * scale, center_y + dy * scale)
    return tuple(int(round(v)) for v in (*start, *end))


def _is_blockbench_outliner_heading(target_info, app_context):
    """Identify the noninteractive OUTLINER title, not its nearby menu icon."""
    app = " ".join(str(app_context or "").casefold().split())
    if "blockbench" not in app:
        return False
    role = " ".join(str((target_info or {}).get("type", "")).casefold().split())
    label = " ".join(str((target_info or {}).get("name", "")).casefold().split()).strip(" :")
    return role in {"text", "statictext", "textblock", "heading"} and label == "outliner"

KNOWN_ENUM_APPS = {"notepad", "calculator", "paint", "browser", "chrome",
                   "explorer", "vscode", "word", "settings", "chatgpt"}

BILINGUAL_UI_ALIASES = (
    ("desktop", "سطح المكتب", "ديسكتوب", "الديسكتوب", "إظهار سطح المكتب"),
    ("downloads", "التنزيلات", "تنزيلات"),
    ("documents", "المستندات", "مستندات"),
    ("pictures", "الصور", "صور"),
    ("music", "الموسيقى", "موسيقى"),
    ("videos", "الفيديوهات", "فيديو"),
    ("this pc", "هذا الكمبيوتر", "جهاز الكمبيوتر", "الكمبيوتر"),
    ("recycle bin", "سلة المحذوفات", "سلة المهملات"),
    ("don't save", "dont save", "عدم الحفظ", "لا تحفظ", "بدون حفظ"),
    ("unsubscribe", "إلغاء الاشتراك", "الغاء الاشتراك", "إلغاء الإشتراك", "الغي الاشتراك", "ألغ الاشتراك"),
    ("subscribed", "مشترك", "مشتركة", "مشتركه"),
    ("subscribe", "اشتراك", "إشتراك", "اشترك", "اشتركي"),
    ("skip", "skip ad", "skip ads", "تخطي", "تخطي الإعلان", "تخطي الاعلان", "تخطي الإعلانات", "تجاوز"),
    ("fullscreen", "full screen", "ملء الشاشة", "شاشة كاملة"),
    ("seek slider", "video seek bar", "playback position", "شريط التمرير", "شريط التقدم", "موضع الفيديو", "تقدم الفيديو"),
    ("play", "pause", "تشغيل", "إيقاف مؤقت"),
    ("save", "حفظ"),
    ("cancel", "إلغاء", "الغاء", "إلغاء الأمر"),
    ("close", "إغلاق", "اغلاق"),
    ("ok", "موافق", "حسنا"),
    ("yes", "نعم"),
    ("no", "لا"),
    ("search", "بحث", "البحث"),
    ("settings", "الإعدادات", "إعدادات", "اعدادات"),
    ("volume", "sound", "speakers", "audio", "eartrumpet", "الصوت", "صوت", "مكبر الصوت", "السماعات"),
    ("mute", "كتم", "كتم الصوت"),
    ("start", "بدء", "ابدأ", "ابدا", "قائمة ابدأ", "قائمة بدء"),
    ("clock", "الساعة", "ساعة النظام", "ساعة"),
    ("action center", "notification", "مركز الصيانة", "الإعلامات", "الإشعارات"),
    ("network", "wifi", "wi-fi", "internet", "الشبكة", "الإنترنت", "واي فاي"),
    ("language", "مؤشر أدوات الإدخال", "اللغة", "لغة الإدخال"),
    ("command prompt", "cmd", "موجه الأوامر", "سطر الأوامر"),
    ("file explorer", "explorer", "مستكشف الملفات", "ملفات"),
    ("back", "رجوع", "للخلف"),
    ("forward", "تقدم", "للأمام"),
    ("refresh", "تحديث"),
    ("home", "الرئيسية", "الصفحة الرئيسية"),
    ("address bar", "شريط العنوان", "عنوان"),
    ("new tab", "علامة تبويب جديدة", "تبويب جديد"),
    ("file", "ملف"),
    ("edit", "تحرير"),
    ("view", "عرض"),
    ("copy", "نسخ"),
    ("paste", "لصق"),
    ("delete", "حذف"),
    ("rename", "إعادة تسمية", "تغيير الاسم"),
    ("open", "فتح"),
    ("run", "تشغيل"),
)

_BIDI_MARKS = re.compile(r"[\u200e\u200f\u202a-\u202e\u2066-\u2069]")
_ARABIC_MARKS = re.compile(r"[\u0640\u064b-\u065f\u0670]")


def _clean_ui_label(text):
    return _BIDI_MARKS.sub("", str(text or "")).strip()


def _normalize_ui_text(text):
    cleaned = _ARABIC_MARKS.sub("", _clean_ui_label(text)).casefold()
    return (cleaned.replace("أ", "ا").replace("إ", "ا").replace("آ", "ا")
            .replace("ى", "ي").replace("ة", "ه"))


def _expand_ui_query(query):
    normalized = _normalize_ui_text(query)
    if not normalized:
        return ()
    terms = [normalized]
    is_unsubscribe = any(tok in normalized for tok in ("unsubscribe", "الغاء الاشتراك", "الغي الاشتراك", "الغ الاشتراك"))
    for group in BILINGUAL_UI_ALIASES:
        norm_group = tuple(_normalize_ui_text(alias) for alias in group)
        if is_unsubscribe and "subscribe" in norm_group and "unsubscribe" not in norm_group:
            continue
        matched = any(
            normalized == alias or (len(alias) >= 4 and alias in normalized)
            for alias in norm_group
        )
        if matched:
            for alias in norm_group:
                if alias not in terms:
                    terms.append(alias)
    return tuple(terms)


def _score_control_match(name, terms):
    lowered = _normalize_ui_text(name)
    best = 0
    for idx, term in enumerate(terms):
        if not term:
            continue
        penalty = 0 if idx == 0 else 1
        if lowered == term:
            score = 100 - penalty
        elif lowered.startswith(term):
            score = 80 - penalty
        elif term in lowered:
            score = 60 - penalty
        else:
            continue
        if score > best:
            best = score
    return best

LIVE_TOOLS = [
    {
        "name": "click_target",
        "description": (
            "Fast local click by element label/description (e.g. 'Skip', 'Don't Save', 'second search result'). "
            "Resolves cleanly via UIA/DOM/OCR in milliseconds with pre-click verification; automatically escalates to "
            "background planning if visual grounding is needed."
        ),
        "parameters": {
            "type": "object",
            "properties": {
                "target": {"type": "string", "description": "Visible label or description of the UI control to click."},
                "button": {"type": "string", "enum": ["left", "right"], "description": "Mouse button (default left)."},
                "double": {"type": "boolean", "description": "True for double-click (default false)."},
            },
            "required": ["target"],
        },
    },
    {
        "name": "type_target",
        "description": (
            "Fast local typing into a named input box or focused field (with optional Enter submit). "
            "Escalates to background planner if target is not unambiguously visible."
        ),
        "parameters": {
            "type": "object",
            "properties": {
                "text": {"type": "string", "description": "Exact text to type."},
                "target": {"type": "string", "description": "Optional field label/placeholder (e.g. 'Search', 'Address bar')."},
                "submit": {"type": "boolean", "description": "Press ENTER after typing (default false)."},
                "clear_first": {"type": "boolean", "description": "Select-all and clear existing text first."},
            },
            "required": ["text"],
        },
    },
    {
        "name": "do_task",
        "description": (
            "Start any visual, clicking, web browsing, YouTube, Task Manager, Explorer selection, "
            "typing, or multi-step desktop task asynchronously in the background via AeroPilot's dedicated "
            "Vision/Reasoning planner with pre-click verification. Returns accepted + task_id immediately; "
            "do not call again for the same running goal. Use this for complex app workflows too, including "
            "multi-step editing in CapCut. An accepted task is still running, not complete: never say it is done "
            "until the task reports completion and its final visible state has been verified. For a desktop request, "
            "call this tool instead of only saying you will do it."
        ),
        "parameters": {
            "type": "object",
            "properties": {
                "goal": {"type": "string", "description": "Complete user goal to execute end-to-end on the desktop."},
            },
            "required": ["goal"],
        },
    },
    {
        "name": "correct",
        "description": "Send a live correction or extra instruction to the currently running do_task.",
        "parameters": {
            "type": "object",
            "properties": {
                "text": {"type": "string", "description": "The user's correction or updated instruction."},
            },
            "required": ["text"],
        },
    },
    {
        "name": "stop",
        "description": "Immediately stop the currently running desktop task and release any held input.",
        "parameters": {"type": "object", "properties": {}},
    },
    {
        "name": "act",
        "description": (
            "Fast non-visual action only: open_app, close_app, switch_window, key (global/media/shortcuts), or wait. "
            "For ANY clicking, scrolling, dragging, typing into pages, or multi-step visual task, call do_task instead."
        ),
        "parameters": {
            "type": "object",
            "properties": {
                "action": {"type": "string", "enum": ["open_app", "close_app", "switch_window", "key", "wait"]},
                "app": {"type": "string", "description": "App identifier such as notepad, chrome, explorer, settings, word, cmd, powershell, excel, blockbench, etc."},
                "app_name": {"type": "string", "description": "Free-form name of any built-in or installed Windows app to open or close."},
                "window_id": {"type": "integer", "description": "Optional window ID for switch_window."},
                "window": {"type": "string", "description": "Window title text to match for switch_window."},
                "key": {"type": "string", "description": "Global or shortcut key (e.g. VOLUME_UP, VOLUME_DOWN, VOLUME_MUTE, WIN+I, WIN+E, WIN+D, ALT+TAB, PLAY_PAUSE, ENTER, ESC)."},
                "seconds": {"type": "number", "description": "Wait duration, 0.1 to 5 seconds."},
            },
            "required": ["action"],
        },
    },
    {"name": "create_document", "description": (
        "Create a complete, formatted Microsoft Word (.docx) document with proper Arabic RTL layout, headings, "
        "paragraphs, and bullet points, then open it automatically. Use this whenever the user asks to write an essay, "
        "research report, article, or multi-section document in Word/WPS instead of typing slowly word-by-word."
    ), "parameters": {
        "type": "object",
        "properties": {
            "title": {"type": "string", "description": "Document title."},
            "sections": {
                "type": "array",
                "description": "Ordered list of sections, each with heading and body text.",
                "items": {
                    "type": "object",
                    "properties": {
                        "heading": {"type": "string"},
                        "body": {"type": "string"},
                    },
                    "required": ["heading", "body"],
                },
            },
            "body_text": {"type": "string", "description": "Optional markdown body (# headings, - bullets, paragraphs)."},
            "open_after": {"type": "boolean", "description": "Open the saved .docx immediately (default true)."},
        },
        "required": ["title"],
    }},
    {"name": "create_spreadsheet", "description": (
        "Create a formatted Microsoft Excel (.xlsx) spreadsheet with styled headers, numbers, and real Excel formulas "
        "(e.g. '=SUM(B2:B5)'), then open it automatically. Use this for tables, schedules, budgets, and Excel tasks."
    ), "parameters": {
        "type": "object",
        "properties": {
            "title": {"type": "string", "description": "Workbook title."},
            "sheet_name": {"type": "string", "description": "Worksheet tab name."},
            "headers": {"type": "array", "items": {"type": "string"}, "description": "Column header labels."},
            "rows": {
                "type": "array",
                "description": "Data rows; values may be strings, numbers, or formulas starting with '='.",
                "items": {"type": "array", "items": {"type": "string"}},
            },
            "open_after": {"type": "boolean", "description": "Open the saved .xlsx immediately (default true)."},
        },
        "required": ["title", "headers", "rows"],
    }},
    {"name": "draw", "description": (
        "OpenSkydive-style teaching overlay: draw numbered click-through circles/boxes/curved arrows on screen "
        "plus an optional floating explanation card (answer). Prefer target (element label) whenever visible so "
        "shapes lock onto exact UIA/DOM/OCR bounds. A target that cannot be uniquely resolved must fail visibly; "
        "do not guess coordinates or point at a nearby control. For an arrow targeting a named control, the app "
        "starts the arrow outside the control and ends it at the control edge. Keep labels short (1-4 words) and put full steps/details in answer. "
        "Set clear=true to erase all drawings."
    ), "parameters": {
        "type": "object",
        "properties": {
            "target": {"type": "string", "description": "Optional visible UI control name to lock the shape onto exact bounds."},
            "x": {"type": "integer", "description": "Left/start X coordinate (0..1000) when target is omitted."},
            "y": {"type": "integer", "description": "Top/start Y coordinate (0..1000) when target is omitted."},
            "x2": {"type": "integer", "description": "Right/end X coordinate (0..1000)."},
            "y2": {"type": "integer", "description": "Bottom/end Y coordinate (0..1000)."},
            "label": {"type": "string", "description": "Short 1-5 word label attached beside the shape."},
            "style": {"type": "string", "enum": ["circle", "box", "arrow", "pointer", "underline"]},
            "color": {"type": "string", "enum": ["accent", "blue", "green", "amber", "violet", "red"]},
            "number": {"type": "integer", "description": "Optional badge number (1..99)."},
            "items": {
                "type": "array",
                "description": "Up to 6 numbered marks drawn together (each: target or x/y/x2/y2, label, style, color, number).",
                "items": {
                    "type": "object",
                    "properties": {
                        "target": {"type": "string"},
                        "x": {"type": "integer"},
                        "y": {"type": "integer"},
                        "x2": {"type": "integer"},
                        "y2": {"type": "integer"},
                        "label": {"type": "string"},
                        "style": {"type": "string", "enum": ["circle", "box", "arrow", "pointer", "underline"]},
                        "color": {"type": "string", "enum": ["accent", "blue", "green", "amber", "violet", "red"]},
                        "number": {"type": "integer"},
                    },
                },
            },
            "answer": {"type": "string", "description": "Optional full written explanation shown in the glass AnswerCard."},
            "keep": {"type": "boolean", "description": "True to keep drawings until cleared instead of auto-fading."},
            "clear": {"type": "boolean", "description": "True to erase all current drawings and the answer card."},
        },
    }},
    {"name": "say", "description": "Show a brief, temporary status message to the user; keep it short.",
     "parameters": {"type": "object", "properties": {"text": {"type": "string"}}, "required": ["text"]}},
]

# These are OpenSkydive's actual LiveAgent declarations. The realtime provider
# now starts the upstream agent directly; AeroPilot-specific task, document,
# correction and stop schemas are intentionally not sent as competing tools.
# Complex work is delegated through upstream task(op="delegate").
LIVE_TOOLS = [
    {"name": tool.name, "description": tool.description, "parameters": tool.parameters}
    for tool in OPEN_SKYDIVE_TOOLS
]
for _live_tool in LIVE_TOOLS:
    if _live_tool["name"] == "task":
        _live_tool["description"] += (
            " Mandatory for any request to create/build/design/edit a multi-step project or artifact in an app, "
            "including a new CapCut project or a Blockbench 3D model. Delegate before opening or clicking."
        )
    elif _live_tool["name"] == "act":
        _live_tool["description"] += (
            " Use only for one simple action. Never use act as a substitute for task delegation when creating or editing a project."
        )
    elif _live_tool["name"] == "draw":
        _live_tool["description"] += (
            " Use only when the user explicitly asks where something is, how to do it, or to be shown. "
            "One mark for the current step with a 1-4 word label; clear it before the next. "
            "Never draw while carrying out a task for the user."
        )


TASK_LIVE_TOOLS = [
    {
        "name": "task",
        "description": (
            "Delegate desktop work to AeroPilot's Windows-MCP worker. Use op=delegate and include the complete user request in text. "
            "Use op=status to check progress and op=stop to cancel an active task. An accepted task is not complete."
        ),
        "parameters": {
            "type": "object",
            "properties": {
                "op": {"type": "string", "enum": ["delegate", "status", "stop"]},
                "text": {"type": "string"},
            },
            "required": ["op"],
        },
    },
    {
        "name": "say",
        "description": "Show a brief status update. Do not use it as a substitute for desktop task execution.",
        "parameters": {
            "type": "object",
            "properties": {"text": {"type": "string"}},
            "required": ["text"],
        },
    },
]

TASK_LIVE_SYSTEM_INSTRUCTION = """You are AeroPilot's voice interface. Desktop tasks run only through the Windows-MCP worker.
- For any requested desktop action, call task(op=\"delegate\", text=the complete request). Do not claim you acted unless the task result confirms it.
- Use task(op=\"status\") to check progress. Use task(op=\"stop\") when the user asks to stop.
- Do not use direct clicks, keys, screen descriptions, or drawing tools in this voice session. Windows-MCP owns desktop observation and execution.
- Keep spoken responses brief and in the user's language. Acknowledging a task is not reporting its completion.
"""


@dataclass
class ApprovalRequest:
    details: str
    respond: object


class LiveAgent(QObject):
    """One Live session backed by AeroPilot's shared Control/Driver/Task Agent."""

    state_changed = Signal(str, str)
    approval_requested = Signal(object)
    notice = Signal(str)
    draw_requested = Signal(object)

    def __init__(self, settings, credentials, voice_events=None, parent=None,
                 *, execution_mode="openskydive", task_facade=None):
        super().__init__(parent)
        self.settings, self.credentials = settings, credentials
        if execution_mode not in {"openskydive", "delegate"}:
            raise ValueError("Unsupported Live Agent execution mode.")
        self.execution_mode = execution_mode
        self.task_facade = task_facade
        self.voice_events = voice_events or VoiceEvents()
        self.control = Control()
        self.driver = (None if execution_mode == "delegate"
                       else DesktopDriver(self.control, settings.mouse_speed))
        self._openskydive_executor = None
        self.stream = None
        self.input_monitor = None
        self.voice = None
        self.task_runner = None
        self._shared_planner = None
        self._active_task_id = ""
        self._active_task_goal = ""
        self._last_task_result = None
        self._task_seq = 0
        self.target_hwnd = self._saved_target()
        self.task_approved = False
        self._stopped = False
        self._lock = threading.RLock()
        self._voice_paused = False
        self._voice_paused_at = 0.0
        self._speech_count = 0
        self._last_click_signature = None
        self._last_click_fingerprint = None
        self._same_click_count = 0
        self._cached_controls = []
        self._cached_control_hwnd = 0
        self._cached_windows = []
        self._find_last_query = ""
        self._find_failure_count = 0
        self._find_last_at = 0.0
        self._find_throttle_notified = False

    def _clear_control_cache(self):
        self._cached_controls = []
        self._cached_control_hwnd = 0
        self.voice_events.status.connect(self._voice_status)
        self.voice_events.speech_started.connect(self._speech_ui_started)
        self.voice_events.final.connect(self._heard_text)
        self.voice_events.assistant_text.connect(self._assistant_text)

    @property
    def active(self):
        return self.voice is not None and not self._stopped

    @property
    def error_detail(self):
        """Last sanitized Live transport failure, retained after its worker exits."""
        return str(getattr(self.voice, "last_error", "") or "")

    def start(self):
        """Start capture only after the owning UI has checked explicit consent."""
        if self.active:
            return
        if self.settings.provider != "Gemini" or self.settings.offline_mode:
            raise ValueError("Gemini Live requires Gemini as the active provider.")
        routed = self.settings
        key = self.credentials.get(routed)
        if not key:
            raise ValueError("No Gemini credential is saved for the active provider.")
        if not self.settings.send_audio:
            raise PermissionError("Microphone sharing is off. Enable it in Settings before starting Live.")
        if (getattr(self.settings, "observation_scope", "desktop") == "window"
                and not self.target_hwnd):
            raise ValueError("Select a visible target window in Settings → Observation first.")
        self._stopped = False
        self.control = Control()
        self.control.can_takeover = self._has_active_control_work
        self.driver = (None if self.execution_mode == "delegate"
                       else DesktopDriver(self.control, self.settings.mouse_speed))
        if self.settings.capture_enabled and self.execution_mode != "delegate":
            self.stream = DesktopStream(min(1280, int(self.settings.image_width)), self._frame_changed,
                                        interval_ms=self.settings.observation_interval_ms)
            self.stream.active = lambda: (self.control.running.is_set() or self._voice_paused) and not self.control.cancelled.is_set()
            # MSS monitor 0 is the virtual screen covering all displays. Window
            # scope instead captures the saved app while preserving local coords.
            screen_target = (0 if getattr(self.settings, "observation_scope", "desktop") == "desktop"
                             else self.target_hwnd)
            self.stream.start(screen_target)
            threading.Thread(
                target=warm_ocr_worker,
                name="AeroPilotWarmOCR",
                daemon=True,
            ).start()
            if self.settings.send_screen:
                SHARED_BRIDGE.start()
        else:
            self.stream = None
        if self.execution_mode == "delegate":
            self.input_monitor = None
        else:
            self.input_monitor = InputMonitor(self.control, on_error=self._input_hook_failed)
            self.input_monitor.start()
        model = self.settings.gemini_live_model
        if not self.settings.offline_mode:
            threading.Thread(
                target=warm_endpoint,
                args=(self.settings.endpoint,),
                name="AeroPilotWarmTLS",
                daemon=True,
            ).start()
        delegate_mode = self.execution_mode == "delegate"
        self.voice = OpenSkydiveVoice(
            self.voice_events, model, conversation=bool(self.settings.live_speech_output),
            share_screen=(False if delegate_mode else
                          bool(self.settings.capture_enabled and self.settings.send_screen)),
            voice=self.settings.gemini_voice,
            tools=TASK_LIVE_TOOLS if delegate_mode else LIVE_TOOLS,
            tool_handler=self.handle_tool, tool_cancel_handler=self.cancel_tool,
            speech_handler=self._voice_speech_started,
            system_instruction=("" if delegate_mode else OPEN_SKYDIVE_SYSTEM_INSTRUCTION),
            agent_prompt=(TASK_LIVE_SYSTEM_INSTRUCTION if delegate_mode else None),
            transcript_task_fallback=delegate_mode,
            host_agent=self, decider_factory=None if delegate_mode else self._openskydive_decider,
        )
        log.info("live_session_started model=%s", model)
        self.state_changed.emit("Thinking", "Connecting to Gemini Live")
        self.voice.start(key, continuous=True, device=self.settings.audio_device)

    def _openskydive_decider(self):
        """Use OpenSkydive's typed verifier with AeroPilot's selected provider profile."""
        from vendor.openskydive.openskydive.decide.structured import StructuredDecider

        provider = create_openskydive_provider(self.settings, self.credentials)
        return StructuredDecider(provider)

    def _has_active_control_work(self):
        runner = self.task_runner
        runner_active = bool(runner and runner.thread and runner.thread.is_alive())
        bridge_active = False
        if self.task_facade is not None:
            try:
                bridge_active = bool(self.task_facade.snapshot().active)
            except Exception:
                bridge_active = False
        return bool(self.control.in_action or self.control.voice_hold or self.control.awaiting
                    or runner_active or bridge_active)

    def resume(self):
        if self.active and not self.control.cancelled.is_set():
            self._voice_paused = False
            self.control.resume()
            self.state_changed.emit("Listening", "Live session resumed")

    def _input_hook_failed(self, message):
        text = str(message or "Input hooks unavailable.")[:180]
        self.notice.emit(text)

    def _consent_blocker(self, *, needs_observation=False, needs_screen_share=False, action_label="This action"):
        missing = []
        details = []
        if needs_observation and not self.settings.capture_enabled:
            missing.append("capture_enabled")
            details.append('"Allow local screen observation" (Settings → Observation)')
        if needs_screen_share and not self.settings.send_screen:
            missing.append("send_screen")
            details.append('"Allow images and window titles to be sent to the provider" (Settings → Observation)')
        if not missing:
            return None
        message = f"{action_label} is blocked until you enable " + " and ".join(details) + "."
        log.info("action_blocked_consent action=%s missing=%s", action_label, ",".join(missing))
        self.notice.emit(message[:180])
        self.state_changed.emit("Waiting", message[:220])
        return {"ok": False, "blocked_by": missing, "error": message}

    def _execute_openskydive_line(self, line, *, from_task=False):
        """Execute parsed OpenSkydive commands with its native Windows Executor.

        AeroPilot retains application discovery/open/close, screen consent,
        approval policy, Control and fresh-screen verification.
        """
        self.control.checkpoint()
        if self.stream is None:
            return {"ok": False, "error": "Local screen observation is off."}
        frame = self.stream.snapshot(after=time.monotonic() - 0.4, timeout=2.0, control=self.control)
        image = getattr(frame, "image", None)
        width, height = getattr(image, "size", (0, 0))
        if width <= 0 or height <= 0:
            return {"ok": False, "error": "The latest screen frame has no usable dimensions."}
        try:
            command = parse_command(line, int(width), int(height))
            if command.verb in openskydive_draw.ALL_DRAW_VERBS:
                return self._draw(command_to_draw(command, int(width), int(height)))
            action = command_to_action(command, int(width), int(height))
            if action.get("action") == "say":
                message = str(action.get("text", "")).strip()[:180]
                if message:
                    self.notice.emit(message)
                return {"ok": True, "shown": bool(message)}
            if action.get("action") in {"open_app", "close_app"}:
                # Keep AeroPilot's more reliable Windows discovery and normal
                # WM_CLOSE path; the upstream executor owns actual input events.
                return self.handle_tool("act", action, from_task=from_task)
            if action.get("action") == "wait":
                seconds = max(0.1, min(5.0, float(action.get("seconds", 1))))
                self.control.sleep(seconds)
                return {"ok": True, "waited": seconds}
            return self._execute_openskydive_command(command, action, frame, line, from_task=from_task)
        except (ValueError, RuntimeError, PermissionError, TimeoutError, ActionInterrupted, Cancelled,
                ReplanRequested) as exc:
            return {"ok": False, "error": str(exc)[:200] or type(exc).__name__}

    def _get_openskydive_executor(self):
        executor = self._openskydive_executor
        if executor is None or executor.control is not self.control:
            executor = OpenSkydiveWindowsExecutor(self.control)
            self._openskydive_executor = executor
        return executor

    def _execute_openskydive_command(self, command, action, source_frame, raw_line, *, from_task=False):
        """Apply AeroPilot policy, then hand the unchanged command upstream."""
        speech_count = self._speech_count
        action_name = str(action.get("action", "")).casefold()
        pointer = action_name in {"click", "double_click", "right_click", "move", "drag", "scroll"}
        if pointer:
            blocker = self._consent_blocker(
                needs_observation=True, needs_screen_share=True,
                action_label=action_name.replace("_", " "))
            if blocker:
                return blocker
        elif action_name in {"type", "key"}:
            blocker = self._consent_blocker(
                needs_observation=True, needs_screen_share=False, action_label=action_name)
            if blocker:
                return blocker

        observation = source_frame.observation(with_elements=False)
        if pointer:
            observation.hwnd = 0
            observation.title = "Desktop"
        elif action_name in {"type", "key"}:
            foreground = int(win.user.GetForegroundWindow() or 0)
            foreground_valid = bool(
                foreground and win.window_available(foreground)
                and win.process_id(foreground) != os.getpid())
            target = foreground if foreground_valid else self.target_hwnd
            if not target or not win.window_available(target):
                return {"ok": False, "error": "Open or focus a target application before typing or pressing keys."}
            observation.hwnd = target
            observation.title = win.title_of(target) or observation.title

        decision = self._decision(action_name, action)
        decision = decision.model_copy(update={"message": f"OpenSkydive command: {raw_line[:220]}"})
        validate(decision, observation)

        click_signature = None
        if action_name == "click":
            click_signature = (decision.x, decision.y)
        elif action_name in {"double_click", "right_click"}:
            click_signature = (decision.x, decision.y, action_name)
        if click_signature is not None and self._repeated_click_blocked(click_signature, observation):
            return {"ok": False, "action": action_name, "visible_change": False,
                    "error": "Stopped a repeated click with no visible change. Recheck the target first."}

        if action_name in {"click", "double_click", "right_click"}:
            try:
                px, py = observation.bounds.point(decision.x, decision.y)
                target_info = element_at_point(px, py)
                app_context = ""
                try:
                    target_hwnd = int(self.target_hwnd or 0)
                    if target_hwnd:
                        app_context = " ".join((win.title_of(target_hwnd), win.process_name(target_hwnd)))
                except (OSError, RuntimeError, ValueError):
                    app_context = ""
                if from_task and _is_blockbench_outliner_heading(target_info, app_context):
                    return {
                        "ok": False,
                        "action": action_name,
                        "visible_change": False,
                        "error": (
                            "That click hit the OUTLINER heading text, not its options button. "
                            "Inspect the small vertical three-dot icon beside the heading and click the icon."
                        ),
                    }
                target_names = (target_info or {}).get("names", [])
                target_label = " ".join(str(item) for item in target_names if item)[:100]
                if target_label:
                    decision = decision.model_copy(update={
                        "message": f"OpenSkydive command: {raw_line[:160]} · target: {target_label}"})
            except Exception:
                # Hit testing is extra review context. Missing UIA data does not
                # change the parsed command or silently change its coordinates.
                pass

        if not self._approve(decision, observation):
            return {"ok": False, "error": "The action was not approved."}
        if speech_count != self._speech_count:
            return {"ok": False, "interrupted": True, "action": action_name,
                    "may_have_executed": False,
                    "error": "Not executed: the user spoke during approval. Listen before acting."}
        self.control.checkpoint()

        # Approval may take several seconds. Recheck the same target against a
        # newer local frame before injecting the upstream event.
        latest = source_frame
        if pointer:
            latest = self.stream.snapshot(after=source_frame.captured_at, timeout=2.0,
                                           control=self.control)
            if latest.bounds != source_frame.bounds:
                return {"ok": False, "action": action_name,
                        "error": "The screen geometry changed while awaiting approval. Recheck the target."}
            if action_name in {"click", "double_click", "right_click"} and region_difference(
                    source_frame.fingerprint, latest.fingerprint, decision.x, decision.y) > 0.18:
                return {"ok": False, "action": action_name,
                        "error": "The visible target changed while awaiting approval. Recheck before clicking."}

        if action_name in {"type", "key"}:
            win.focus(observation.hwnd)
        self.control.in_action = True
        self.stream.set_busy(True)
        started = time.monotonic()
        before_fingerprint = latest.fingerprint
        executor = self._get_openskydive_executor()
        try:
            result = executor.execute(command, latest)
            if result.error or not result.injected:
                message = result.error or "OpenSkydive did not inject an input event."
                return {"ok": False, "action": action_name, "error": message[:200]}

            fresh = None
            try:
                fresh = self.stream.snapshot(after=started, timeout=2.0, control=self.control)
                self._publish_frame(fresh, urgent=True)
            except (ActionInterrupted, TimeoutError, RuntimeError):
                fresh = None
            changed = bool(
                fresh and fresh.bounds == latest.bounds
                and difference(before_fingerprint, fresh.fingerprint) > 0.006)
            verified = bool(fresh and fresh.captured_at > latest.captured_at)
            if action_name in {"click", "double_click", "right_click"}:
                if changed:
                    self._reset_click_guard()
                else:
                    self._record_click_result(click_signature, fresh or latest, changed=False)
            log.info(
                "openskydive_action_returned verb=%s injected=true fresh_observation=%s visible_change=%s",
                command.verb, verified, changed)
            return {
                "ok": True, "action": action_name, "engine": "OpenSkydive Executor",
                "fresh_observation": verified, "visible_change": changed,
                "verification_error": "fresh screen frame unavailable" if not fresh else "",
            }
        except (ActionInterrupted, Cancelled, ReplanRequested):
            executor.release_all()
            return {"ok": False, "interrupted": True, "action": action_name,
                    "may_have_executed": True,
                    "error": "Action was interrupted; inspect the screen before retrying."}
        finally:
            self.control.in_action = False
            self.stream.set_busy(False)
            self.control.reset_input()
            if not self.control.cancelled.is_set() and self.control.running.is_set():
                self.state_changed.emit("Listening", "Ready for the next request")

    def stop(self):
        """Cancel first; then release driver-held input and close owned resources."""
        with self._lock:
            if self._stopped:
                return
            self._stopped = True
            log.info("live_session_stopped")
            self._voice_paused = False
            self._cached_controls = []
            self._cached_control_hwnd = 0
            self._cached_windows = []
            self.control.stop()
            if self.task_facade is not None:
                try:
                    self.task_facade.cancel_task()
                except Exception as exc:
                    log.info("task_cancel_failed error=%s", type(exc).__name__)
            runner = self.task_runner
            abort_fn = getattr(runner, "abort", None)
            if callable(abort_fn):
                abort_fn()
            if self.driver is not None:
                self.driver.release_held()
            self._release_openskydive_input()
            voice, stream, monitor = self.voice, self.stream, self.input_monitor
            planner, self._shared_planner = self._shared_planner, None
            SHARED_BRIDGE.stop()
            if voice:
                voice.stop(cancel=True)
            if monitor:
                monitor.stop()
            if planner and hasattr(planner, "close"):
                try:
                    planner.close()
                except Exception:
                    pass
            if stream:
                # DesktopStream.stop joins for at most one second; keep the UI
                # Stop button responsive while its capture thread exits.
                threading.Thread(target=stream.stop, name="AeroPilotCaptureStop", daemon=True).start()
            self.state_changed.emit("Stopped", "Live session stopped")

    def _release_openskydive_input(self):
        executor = self._openskydive_executor
        if executor is not None:
            try:
                executor.release_all()
            except Exception as exc:
                log.info("openskydive_release_failed error=%s", type(exc).__name__)

    def close(self):
        self.stop()
        if self.task_facade is not None:
            try:
                self.task_facade.close_session(timeout=1.0)
            except Exception as exc:
                log.info("task_session_close_failed error=%s", type(exc).__name__)
        self.voice = None
        self.stream = None
        self.input_monitor = None

    def poll(self):
        if not self.active:
            return None
        result = self.control.poll()
        if (result is None and self._voice_paused and not self.control.in_action
                and time.monotonic() - self._voice_paused_at >= VOICE_PAUSE_TIMEOUT_SECONDS):
            self._voice_paused = False
            self.control.resume()
            log.info("voice_pause_expired reason=no_transcript")
            self.state_changed.emit("Listening", "No correction heard · ready")
        if result == "takeover":
            self._voice_paused = False
            reason = getattr(self.control, "last_takeover_reason", "")
            if reason == "idle_fallback_pointer_or_input":
                self.state_changed.emit(
                    "Waiting", "Paused by coarse idle fallback (input hooks unavailable) · press Resume")
            else:
                self.state_changed.emit("Waiting", "User input has priority · press Start to resume")
        elif result == "stop":
            self.stop()
        return result

    def _saved_target(self):
        if getattr(self.settings, "observation_scope", "desktop") == "desktop":
            return 0
        title = (self.settings.target_window_title or "").casefold()
        process = (self.settings.target_window_process or "").casefold()
        if not title and not process:
            return 0
        for item in win.windows():
            actual_title = (item.title or "").casefold()
            actual_process = win.process_name(item.hwnd).casefold()
            if (not title or title == actual_title) and (not process or process == actual_process):
                return item.hwnd
        return 0

    def _publish_frame(self, frame, urgent=False):
        voice = self.voice
        if not (voice and self.settings.send_screen and self.settings.capture_enabled and frame):
            return
        if urgent:
            try:
                voice.publish(frame, urgent=True)
                return
            except TypeError:
                pass
        voice.publish(frame)

    def _frame_changed(self, frame):
        self._publish_frame(frame, urgent=False)

    def _active_window_info(self):
        if (getattr(self.settings, "observation_scope", "desktop") == "window"
                and self.target_hwnd and win.window_available(self.target_hwnd)):
            return self.target_hwnd, (win.title_of(self.target_hwnd) or "")[:160]
        fg = int(win.user.GetForegroundWindow() or 0)
        if fg and win.window_available(fg) and win.process_id(fg) != os.getpid():
            return fg, (win.title_of(fg) or "")[:160]
        if self.target_hwnd and win.window_available(self.target_hwnd):
            return self.target_hwnd, (win.title_of(self.target_hwnd) or "")[:160]
        return 0, "Desktop"

    def _control_hwnd(self, preferred=0):
        if getattr(self.settings, "observation_scope", "desktop") == "window":
            return (self.target_hwnd if self.target_hwnd and win.window_available(self.target_hwnd) else 0)
        if preferred and win.window_available(preferred) and win.process_id(preferred) != os.getpid():
            return preferred
        fg = int(win.user.GetForegroundWindow() or 0)
        if fg and win.window_available(fg) and win.process_id(fg) != os.getpid():
            return fg
        if self.target_hwnd and win.window_available(self.target_hwnd):
            return self.target_hwnd
        return 0

    @staticmethod
    def _format_control(index, item, bounds):
        x = max(0, min(1000, round((item["x"] - bounds.left) * 1000 / max(1, bounds.width))))
        y = max(0, min(1000, round((item["y"] - bounds.top) * 1000 / max(1, bounds.height))))
        formatted = {"element_id": index, "label": _clean_ui_label(item.get("name", ""))[:120],
                     "role": str(item.get("type", ""))[:60], "x": x, "y": y}
        rect = item.get("rect")
        if isinstance(rect, (list, tuple)) and len(rect) == 4:
            x1 = max(0, min(1000, round((rect[0] - bounds.left) * 1000 / max(1, bounds.width))))
            y1 = max(0, min(1000, round((rect[1] - bounds.top) * 1000 / max(1, bounds.height))))
            x2 = max(0, min(1000, round((rect[2] - bounds.left) * 1000 / max(1, bounds.width))))
            y2 = max(0, min(1000, round((rect[3] - bounds.top) * 1000 / max(1, bounds.height))))
            formatted["bounds_norm"] = [x1, y1, x2, y2]
        if item.get("focused"):
            formatted["focused"] = True
        if item.get("enabled") is False:
            formatted["enabled"] = False
        value = item.get("value")
        if value:
            formatted["value"] = str(value)[:80]
        return formatted

    @staticmethod
    def _cursor_norm(bounds):
        try:
            cx, cy = win.cursor()
            return [max(0, min(1000, round((cx - bounds.left) * 1000 / max(1, bounds.width)))),
                    max(0, min(1000, round((cy - bounds.top) * 1000 / max(1, bounds.height))))]
        except Exception:
            return [0, 0]

    def _scan_controls(self, observation, preferred_hwnd=0, limit=250, max_seconds=0.0):
        control_hwnd = self._control_hwnd(preferred_hwnd)
        controls = []
        if control_hwnd and observation.bounds.width > 1 and observation.bounds.height > 1:
            controls = uia_elements(control_hwnd, observation.bounds, limit=limit, max_seconds=max_seconds)
        elif observation.elements:
            controls = list(observation.elements)
            control_hwnd = observation.hwnd
        self._cached_controls = list(controls)
        self._cached_control_hwnd = control_hwnd
        return control_hwnd, controls

    def _detected_controls_snapshot(self, observation, preferred_hwnd=0, limit=36):
        """Return compact UIA controls with normalized [x, y] centers next to the image.

        Prioritizes main-content interactive controls (below browser/ribbon chrome)
        so giant toolbars do not crowd out page buttons, player controls, or list rows.
        """
        if not self.settings.capture_enabled or observation is None:
            return []
        bounds = getattr(observation, "bounds", None)
        if bounds is None or bounds.width <= 1 or bounds.height <= 1:
            return []
        control_hwnd = self._control_hwnd(preferred_hwnd)
        if not control_hwnd:
            return []
        controls = uia_elements(control_hwnd, bounds, limit=200, max_seconds=0.45)
        if not controls:
            return []
        self._cached_controls = list(controls)
        self._cached_control_hwnd = control_hwnd
        chrome_cutoff = bounds.top + min(130, int(bounds.height * 0.16))
        content_items = []
        chrome_items = []
        for index, item in enumerate(controls):
            name = _clean_ui_label(item.get("name", ""))
            if not name:
                continue
            cx = max(0, min(1000, round((item["x"] - bounds.left) * 1000 / max(1, bounds.width))))
            cy = max(0, min(1000, round((item["y"] - bounds.top) * 1000 / max(1, bounds.height))))
            entry = {
                "element_id": index,
                "name": name[:80],
                "role": str(item.get("type", ""))[:40],
                "center": [cx, cy],
            }
            if item["y"] >= chrome_cutoff:
                content_items.append(entry)
            else:
                chrome_items.append(entry)
        selected = content_items[:max(1, limit - 8)]
        remaining = max(0, limit - len(selected))
        selected.extend(chrome_items[:remaining])
        if len(selected) < limit:
            used = {item["element_id"] for item in selected}
            selected.extend(item for item in content_items if item["element_id"] not in used)
        return selected[:limit]

    def _scan_taskbar_controls(self, observation, limit=120):
        tray = taskbar_hwnd()
        if not tray or observation.bounds.width <= 1 or observation.bounds.height <= 1:
            return 0, []
        return tray, uia_elements(tray, observation.bounds, limit=limit)

    def _dialog_buttons(self, observation, preferred_hwnd=0, limit=8):
        _, controls = self._scan_controls(observation, preferred_hwnd=preferred_hwnd)
        button_roles = {"button", "menuitem", "hyperlink", "listitem", "tabitem"}
        buttons = [
            self._format_control(index, item, observation.bounds)
            for index, item in enumerate(controls)
            if item.get("name") and str(item.get("type", "")).casefold() in button_roles
        ]
        return buttons[:limit]

    def _list_open_windows(self):
        items = []
        for index, item in enumerate(win.windows()[:12]):
            items.append({"window_id": index, "hwnd": item.hwnd, "title": (item.title or "")[:100],
                          "process": win.process_name(item.hwnd)})
        self._cached_windows = items
        return [{"window_id": w["window_id"], "title": w["title"], "process": w["process"]} for w in items]

    def _voice_speech_started(self):
        # Barge-in interrupts speech and any in-flight desktop action. The
        # model receives the correction on the same Live session.
        paused_action = False
        with self._lock:
            self._speech_count += 1
            self._voice_paused_at = time.monotonic()
            runner = self.task_runner
            runner_active = bool(runner and runner.thread and runner.thread.is_alive())
            if not runner_active:
                self.task_approved = False
            if self.control.in_action and self.control.running.is_set():
                self._voice_paused = True
                self.control.voice_hold = True
                self.control.pause("voice_speech")
                paused_action = True
        log.info("voice_speech_started in_action=%s paused_action=%s",
                 bool(self.control.in_action), paused_action)

    def _speech_ui_started(self):
        if self.active:
            self.state_changed.emit("Listening", "Listening")

    def _voice_status(self, status):
        text = str(status)
        lowered = text.casefold()
        if "unavailable" in lowered or "failed" in lowered or "timed out" in lowered or "rejected" in lowered:
            self.state_changed.emit("Error", text[:220])
        elif "speaking" in lowered:
            self.state_changed.emit("Speaking", text)
        elif "paused" in lowered or "takeover" in lowered:
            self.state_changed.emit("Paused", text)
        elif "thinking" in lowered:
            self.state_changed.emit("Thinking", text)
        elif "microphone on" in lowered or "listening" in lowered:
            self.state_changed.emit("Listening", text)
        elif "connecting" in lowered:
            self.state_changed.emit("Thinking", text)
        elif "microphone off" in lowered:
            self.state_changed.emit("Stopped", text)

    def _assistant_text(self, text):
        """Keep silent-mode responses available without playing them back."""
        message = str(text or "").strip()
        if message and not self.settings.live_speech_output:
            self.notice.emit(message[:180])

    def _active_task_runner(self):
        with self._lock:
            runner = self.task_runner
            aborted_ev = getattr(runner, "aborted", None)
            is_aborted = bool(aborted_ev and aborted_ev.is_set() is True)
            if runner and runner.thread and runner.thread.is_alive() and not is_aborted:
                return runner, self._active_task_id, self._active_task_goal
        return None, "", ""

    def _heard_text(self, text):
        text = str(text or "").strip()
        if not text:
            return
        command = voice_command(text)
        if command == "stop":
            self.stop()
            return
        if command == "pause":
            self._voice_paused = self.control.voice_hold = False
            self.control.pause("voice_command")
            self.state_changed.emit("Waiting", "Task paused by voice")
            return
        if command == "resume":
            self.resume()
            return
        with self._lock:
            runner, _, _ = self._active_task_runner()
            if runner is not None:
                # Never forward raw ASR transcripts into an active background task:
                # Gemini Live often emits inputTranscription 1-4s AFTER do_task
                # started (replanning the goal with itself) and picks up echo/noise.
                # Intentional steering arrives explicitly through correct(text=...).
                self._voice_paused = False
                return
            # A voice interruption aborts the current direct action. Once the
            # correction has been transcribed, let Gemini issue its next tool call.
            should_resume = (self._voice_paused and not self.control.cancelled.is_set()
                             and not self.control.takeover_pending)
            if should_resume:
                self._voice_paused = False
        if should_resume:
            self.control.resume()
            self.state_changed.emit("Listening", "Correction received")

    def cancel_tool(self, call_id=""):
        if self.control.cancelled.is_set():
            return
        with self._lock:
            self._voice_paused = False
            runner = self.task_runner
            runner_active = bool(runner and runner.thread and runner.thread.is_alive())
        bridge_active = False
        if self.task_facade is not None:
            try:
                bridge_active = bool(self.task_facade.snapshot().active)
            except Exception:
                bridge_active = False
        log.info("cancel_tool call_id=%s runner_active=%s", call_id or "-", runner_active)
        # Abort only the active direct tool or delegated Task Agent run via
        # per-task abort / shared Control flags without shutting down Live.
        if bridge_active:
            self.task_facade.cancel_task()
        abort_fn = getattr(runner, "abort", None)
        if runner_active and callable(abort_fn):
            abort_fn()
        elif not bridge_active:
            self.control.replanning.set()
            self.control.running.set()
        self.state_changed.emit("Thinking", "Live tool call cancelled")

    def handle_tool(self, name, args, *, from_task=False):
        if self._stopped or self.control.cancelled.is_set():
            return {"ok": False, "error": "AeroPilot is stopping."}
        # These may run beside a desktop action, so they must not reach the
        # cleanup below, which clears that action's cancellation flag.
        if name == "say":
            message = str(args.get("text", "")).strip()[:180]
            if message:
                self.notice.emit(message)
            return {"ok": True, "shown": bool(message)}
        if self.execution_mode == "delegate":
            if name == "task":
                return self._delegated_task(args)
            # A typed stop event can still arrive from an older Live session or
            # a test harness; it always cancels only the worker task.
            if name == "stop":
                return self._delegated_task({"op": "stop"})
            return {
                "ok": False,
                "error": "Direct desktop tools are disabled in Windows-MCP mode; submit the goal through the Windows-MCP task worker.",
            }
        if name == "task" and self.task_facade is not None:
            # OpenSkydive remains the live voice/screen agent. Its delegated
            # multi-step jobs use the optional Windows-MCP helper when the
            # caller explicitly enabled whole-desktop observation.
            return self._delegated_task(args)
        if name == "do_task" and self.task_facade is not None:
            return self._delegated_task({"op": "delegate", "text": str(args.get("goal", ""))})
        if name == "stop":
            if self.task_facade is not None:
                try:
                    if self.task_facade.snapshot().active:
                        return self._delegated_task({"op": "stop"})
                except Exception:
                    pass
            runner, active_id, _ = self._active_task_runner()
            if runner is not None:
                abort_fn = getattr(runner, "abort", None)
                if callable(abort_fn):
                    abort_fn()
                self.driver.release_held()
                self._release_openskydive_input()
                rthread = getattr(runner, "thread", None)
                if isinstance(rthread, threading.Thread) and rthread.is_alive():
                    rthread.join(timeout=0.35)
                self.control.replanning.clear()
                with self._lock:
                    if self.task_runner is runner:
                        self._last_task_result = {
                            "task_id": active_id,
                            "outcome": "stopped",
                            "message": "Task stopped by user.",
                        }
                        self.task_runner = None
                        self._active_task_id = ""
                        self._active_task_goal = ""
                log.info("background_task_stopped_by_tool task_id=%s", active_id or "-")
                self.state_changed.emit("Listening", "Task stopped")
                return {"ok": True, "status": "task_stopped", "task_id": active_id,
                        "message": "Stopped the active background task while keeping Voice Live ready."}
            self.stop()
            return {"ok": True, "status": "stopped"}
        if name == "correct":
            text = str(args.get("text", "")).strip()
            if not text:
                return {"ok": False, "error": "Correction text is required."}
            with self._lock:
                runner = self.task_runner
                if runner and runner.thread and runner.thread.is_alive():
                    runner.add_feedback(text)
                    self._voice_paused = False
                    return {"ok": True, "status": "correction_sent"}
            return {"ok": False, "error": "No running task to correct."}
        if name == "task" and "op" not in args and str(args.get("operation", "status")).casefold() != "delegate":
            return self._task(args)
        try:
            if self.control.replanning.is_set():
                raise ReplanRequested()
            if not self.control.running.is_set() and not self._voice_paused:
                raise ActionInterrupted()
            if name == "do_task":
                return self._start_background_task(str(args.get("goal", "")))
            runner, active_id, active_goal = self._active_task_runner()
            bridge_active = False
            if self.task_facade is not None:
                try:
                    bridge_active = bool(self.task_facade.snapshot().active)
                except Exception:
                    bridge_active = False
            if ((runner is not None or bridge_active) and not from_task
                    and name in {"click_target", "type_target", "act"}):
                log.info("tool_blocked_by_active_task tool=%s task_id=%s", name, active_id or "-")
                return {
                    "ok": False,
                    "status": "busy",
                    "task_id": (active_id or getattr(self.task_facade.snapshot(), "task_id", "")),
                    "active_goal": active_goal,
                    "error": "A delegated desktop task is active. Wait for it or call task(op='stop').",
                }
            if name == "find":
                return self._find(str(args.get("target", "")), str(args.get("scope", "auto")))
            if name == "task" and "op" in args:
                return self._openskydive_task(args)
            if name == "click_target":
                return self._click_target(args)
            if name == "type_target":
                return self._type_target(args)
            if name == "act":
                return self._act(args)
            if name == "find":
                return self._find(str(args.get("target", "")), str(args.get("scope", "auto")))
            if name == "check":
                return self._check(str(args.get("question", "")))
            if name == "inspect":
                return self._inspect(args)
            if name == "create_document":
                return self._create_document(args)
            if name == "create_spreadsheet":
                return self._create_spreadsheet(args)
            if name == "draw":
                return self._draw(args)
            if name == "task":
                return self._task(args)
            return {"ok": False, "error": "Unsupported Live tool."}
        except ReplanRequested:
            runner = self.task_runner
            if not (runner and runner.thread and runner.thread.is_alive()):
                self.control.replanning.clear()
            log.info("action_returned tool=%s ok=false cancelled=true", name)
            result = {"ok": False, "cancelled": True, "error": "The Live tool call was cancelled."}
            if isinstance(args, dict) and args.get("action") == "type":
                result["partial_input_possible"] = True
            return result
        except ActionInterrupted:
            action = str(args.get("action", "")).casefold() if isinstance(args, dict) else ""
            result = {"ok": False, "interrupted": True,
                      "error": "Action was interrupted by speech or user input."}
            if action == "type":
                result["partial_input_possible"] = True
            log.info("action_returned tool=%s action=%s ok=false interrupted=true reason=%s",
                     name, action or "-", self.control.last_interrupt_reason or "-")
            return result
        except (ValueError, RuntimeError, PermissionError, TimeoutError, Cancelled) as exc:
            err = str(exc)[:240] or type(exc).__name__
            log.info("action_returned tool=%s ok=false error=%s", name, err[:120])
            return {"ok": False, "error": err}
        except Exception as exc:
            err = f"{type(exc).__name__}: {exc}"[:240]
            log.info("action_returned tool=%s ok=false error=%s", name, err[:120])
            return {"ok": False, "error": err}
        finally:
            runner = self.task_runner
            if (self.control.replanning.is_set()
                    and not (runner and runner.thread and runner.thread.is_alive())):
                self.control.replanning.clear()

    def _fresh(self, required=False, *, with_elements=True):
        if not self.settings.capture_enabled or self.stream is None:
            if required:
                raise PermissionError("Local screen observation is off. Enable it in Settings first.")
            return self._empty_observation()
        try:
            frame = self.stream.snapshot(after=time.monotonic() - 0.4, timeout=3.0,
                                         control=self.control)
        except win.WindowUnavailable as exc:
            # Keeping a closed or minimized target would fail every later tool,
            # including the open_app that could recover from it.
            self.target_hwnd = 0
            self.stream.set_target(0)
            log.info("target_released reason=window_unavailable")
            if required:
                raise win.WindowUnavailable(f"{exc} Open the app again before acting.") from exc
            return self._empty_observation()
        if (not with_elements
                and getattr(frame, "bounds", None) is not None
                and isinstance(getattr(frame, "image", None), Image.Image)):
            obs = observe_image(frame.hwnd, frame.bounds, frame.image,
                                with_elements=False, encode_jpeg=False)
            obs.captured_at = getattr(frame, "captured_at", obs.captured_at)
            obs.snapshot_id = getattr(frame, "sequence", 0)
            return obs
        observation = frame.observation()
        return observation

    @staticmethod
    def _empty_observation():
        return Observation(0, "Desktop", Bounds(0, 0, 1, 1), b"", b"", [])

    @staticmethod
    def _decision(action, args):
        app_value = str(args.get("app", "none")) if action in {"open_app", "close_app"} else "none"
        return Decision(
            kind=action, message=f"Live action: {action}", plan=[], annotation_style="box", annotations=[],
            x=int(args.get("x", 0)), y=int(args.get("y", 0)),
            x2=int(args.get("x2", args.get("x", 0))), y2=int(args.get("y2", args.get("y", 0))),
            element_id=-1, window_id=-1, text=str(args.get("text", "")),
            key=args.get("key"), app=app_value, amount=int(args.get("amount", 1)))

    def _reset_click_guard(self):
        self._last_click_signature = None
        self._last_click_fingerprint = None
        self._same_click_count = 0

    def _repeated_click_blocked(self, signature, observation):
        if signature != self._last_click_signature or self._last_click_fingerprint is None:
            return False
        try:
            changed = region_difference(self._last_click_fingerprint, observation.fingerprint,
                                        signature[0], signature[1])
        except (TypeError, ValueError):
            changed = 1.0
        if changed > 0.02:
            self._reset_click_guard()
            return False
        return self._same_click_count >= 2

    def _record_click_result(self, signature, after, changed):
        if changed:
            self._reset_click_guard()
            return
        if signature == self._last_click_signature:
            self._same_click_count += 1
        else:
            self._last_click_signature = signature
            self._same_click_count = 1
        self._last_click_fingerprint = after.fingerprint

    def _request_approval(self, details):
        self.control.awaiting = True
        result = {"approved": False}
        finished = threading.Event()
        request = ApprovalRequest(details, lambda answer: (result.update(approved=bool(answer)), finished.set()))
        self.approval_requested.emit(request)
        try:
            deadline = time.monotonic() + 120
            while not finished.wait(0.05):
                if (self.control.cancelled.is_set() or self.control.replanning.is_set()
                        or time.monotonic() >= deadline):
                    return False
            return (result["approved"] and not self.control.cancelled.is_set()
                    and not self.control.replanning.is_set())
        finally:
            self.control.awaiting = False
            self.control.reset_input()

    def _approve(self, decision, observation):
        if not requires_approval(decision, self.settings.approval_mode, observation,
                                 task_approved=self.task_approved):
            return True
        details = describe(decision) + "\nWindow: " + (observation.title or "Desktop")
        sensitive = is_sensitive_action(decision, observation)
        if self.settings.approval_mode == "Task Approval" and not self.task_approved and not sensitive:
            details = "Approve this voice task?\n\nAfter approval, ordinary actions may run until the next request. Sensitive actions still ask separately.\n\n" + details
        self.state_changed.emit("Waiting for approval", details[:220])
        approved = self._request_approval(details)
        if approved and self.settings.approval_mode == "Task Approval" and not sensitive:
            self.task_approved = True
        return approved

    def _act(self, args):
        action = str(args.get("action", "")).casefold()
        speech_count = self._speech_count
        started_at = time.monotonic()

        def reject(reason, payload):
            log.info("action_rejected tool=act action=%s reason=%s", action or "-", reason)
            return payload

        if action == "wait":
            seconds = max(0.1, min(5.0, float(args.get("seconds", 1))))
            self.control.checkpoint()
            self.control.sleep(seconds)
            return {"ok": True, "waited": seconds}
        if action not in {"open_app", "close_app", "switch_window", "click", "double_click", "right_click", "move", "drag", "scroll", "type", "key"}:
            return reject("unsupported_action", {"ok": False, "error": "Unsupported action."})
        if action in {"click", "double_click", "right_click", "move", "drag", "scroll"}:
            blocker = self._consent_blocker(needs_observation=True, needs_screen_share=True,
                                            action_label=action.replace("_", " "))
            if blocker:
                return reject("consent_blocked", blocker)
        elif action in {"type", "key"}:
            blocker = self._consent_blocker(needs_observation=True, needs_screen_share=False,
                                            action_label=action)
            if blocker:
                return reject("consent_blocked", blocker)
        if action == "switch_window":
            self.state_changed.emit("Acting", "Switching window")
            log.info("action_started tool=act action=switch_window")
            target = None
            raw_wid = args.get("window_id")
            if raw_wid is not None and int(raw_wid) >= 0:
                wid = int(raw_wid)
                target = next((w for w in self._cached_windows if w["window_id"] == wid), None)
                if target and not win.window_available(target["hwnd"]):
                    target = None
            if target is None:
                live_windows = win.windows()
                query = str(args.get("window", "") or "").strip().casefold()
                app_name = str(args.get("app", "") or "").strip().casefold()
                if query:
                    match = next((w for w in live_windows if query in (w.title or "").casefold()), None)
                elif app_name in APP_PROCESSES:
                    match = next((w for w in live_windows
                                  if win.process_name(w.hwnd) in APP_PROCESSES[app_name]
                                  or any(t in (w.title or "").casefold() for t in APP_TITLES.get(app_name, ()))), None)
                else:
                    return reject("missing_window_target",
                                  {"ok": False, "error": "Provide window_id, window title, or app for switch_window."})
                if match is not None:
                    target = {"hwnd": match.hwnd, "title": match.title}
            if target is None:
                return reject("window_not_found", {"ok": False, "error": "No matching open window was found."})
            win.focus(target["hwnd"])
            self.target_hwnd = target["hwnd"]
            self._clear_control_cache()
            verified_switch = False
            if self.stream:
                try:
                    frame = self.stream.snapshot(after=time.monotonic() - 0.15, timeout=2.0,
                                                 control=self.control)
                    self._publish_frame(frame, urgent=True)
                    verified_switch = True
                except (TimeoutError, RuntimeError, ActionInterrupted):
                    pass
            _, active_title = self._active_window_info()
            log.info("action_returned tool=act action=switch_window ok=True")
            payload = {"ok": True, "action": "switch_window", "window": active_title,
                    "active_window": active_title, "coordinate_space": COORDINATE_SPACE,
                    "fresh_observation": verified_switch}
            if verified_switch and frame is not None and getattr(frame, "bounds", None) is not None:
                detected = self._detected_controls_snapshot(frame, preferred_hwnd=target["hwnd"])
                if detected:
                    payload["detected_controls"] = detected
            return payload
        if action == "open_app":
            raw_app_name = str(args.get("app_name") or args.get("app") or "").strip()
            canonical_app = APP_NAME_ALIASES.get(raw_app_name.casefold(), raw_app_name.casefold())
            if raw_app_name and canonical_app not in KNOWN_ENUM_APPS:
                obs_hint = self._empty_observation()
                approval_decision = self._decision("open_app", {"app": "none"}).model_copy(
                    update={"message": f"Open {raw_app_name}"})
                if requires_approval(approval_decision, self.settings.approval_mode, obs_hint,
                                     task_approved=self.task_approved):
                    sensitive = is_sensitive_action(approval_decision, obs_hint)
                    details = f"Open {raw_app_name}\nWindow: Desktop"
                    if self.settings.approval_mode == "Task Approval" and not self.task_approved and not sensitive:
                        details = ("Approve this voice task?\n\nAfter approval, ordinary actions may run "
                                   "until the next request. Sensitive actions still ask separately.\n\n" + details)
                    self.state_changed.emit("Waiting for approval", details[:220])
                    approved = self._request_approval(details)
                    if not approved:
                        return reject("not_approved", {"ok": False, "error": "The action was not approved."})
                    if self.settings.approval_mode == "Task Approval" and not sensitive:
                        self.task_approved = True
                self.control.checkpoint()
                if speech_count != self._speech_count:
                    log.info("action_superseded tool=act action=open_app speech_delta=%d elapsed_ms=%d",
                             self._speech_count - speech_count,
                             round((time.monotonic() - started_at) * 1000))
                    return {"ok": False, "interrupted": True, "action": "open_app", "may_have_executed": False,
                            "error": "Not executed: the user started speaking. Listen before acting."}
                self.state_changed.emit("Acting", "Opening " + raw_app_name)
                log.info("action_started tool=act action=open_app custom=true app=%s", canonical_app[:40])
                self.control.in_action = True
                if self.stream:
                    self.stream.set_busy(True)
                try:
                    prior = {w.hwnd for w in win.windows()}
                    launched_name = launch_installed_app(raw_app_name)
                    hwnd = 0
                    verification_interrupted = False
                    deadline = time.monotonic() + APP_WINDOW_STARTUP_TIMEOUT_SECONDS
                    tokens = {launched_name.casefold(), raw_app_name.casefold()}
                    while time.monotonic() < deadline:
                        try:
                            self.control.sleep(0.25)
                        except ActionInterrupted:
                            verification_interrupted = True
                            break
                        current = win.windows()
                        new_windows = [w for w in current if w.hwnd not in prior]
                        if new_windows:
                            fg_now = int(win.user.GetForegroundWindow() or 0)
                            matched = [
                                w for w in new_windows
                                if any(tok and tok in (w.title or "").casefold() for tok in tokens)
                                or any(tok and tok in win.process_name(w.hwnd) for tok in tokens)
                            ]
                            pool = matched or new_windows
                            hwnd = next((w.hwnd for w in pool if w.hwnd == fg_now), pool[0].hwnd)
                            break
                    if not hwnd:
                        # Single-instance apps (Excel/Chrome/Clock/etc.) may
                        # activate an already-open window instead of creating a new one.
                        for w in win.windows():
                            title_low = (w.title or "").casefold()
                            proc_low = win.process_name(w.hwnd)
                            known_procs = APP_PROCESSES.get(launched_name, set())
                            if (proc_low in known_procs
                                    or any(tok and tok in title_low for tok in tokens)):
                                hwnd = w.hwnd
                                break
                    if hwnd:
                        self.target_hwnd = hwnd
                        self._clear_control_cache()
                    verified_open = False
                    if self.stream and not verification_interrupted:
                        try:
                            frame = self.stream.snapshot(after=time.monotonic() - 0.15, timeout=3.0,
                                                         control=self.control)
                            self._publish_frame(frame, urgent=True)
                            verified_open = True
                        except ActionInterrupted:
                            verification_interrupted = True
                        except (TimeoutError, RuntimeError):
                            pass
                    title = win.title_of(hwnd) if hwnd else raw_app_name
                    exists = bool(hwnd and win.window_available(hwnd))
                    ok = bool(exists or verification_interrupted)
                    _, active_title = self._active_window_info()
                    log.info("action_returned tool=act action=open_app custom=true app=%s ok=%s window_exists=%s fresh_observation=%s verification_interrupted=%s",
                             launched_name[:40], ok, exists, verified_open, verification_interrupted)
                    payload = {"ok": ok, "action": "open_app", "launched": launched_name,
                               "window": title[:160], "active_window": active_title,
                               "coordinate_space": COORDINATE_SPACE,
                               "fresh_observation": verified_open, "window_exists": exists}
                    if not exists and not verification_interrupted:
                        payload["detail"] = ("Launch command ran, but no visible window appeared within "
                                             f"{APP_WINDOW_STARTUP_TIMEOUT_SECONDS:g} seconds. "
                                             "Call check to see if the app opened under another title or is still loading.")
                    if verification_interrupted:
                        payload["verification_interrupted"] = True
                    return payload
                finally:
                    self.control.in_action = False
                    if self.stream:
                        self.stream.set_busy(False)
            args = dict(args, app=canonical_app if canonical_app in KNOWN_ENUM_APPS else raw_app_name)
        if action == "close_app":
            raw_close_name = str(args.get("app_name") or args.get("app") or "").strip()
            canonical_close = APP_NAME_ALIASES.get(raw_close_name.casefold(), raw_close_name.casefold())
            if raw_close_name and canonical_close not in KNOWN_ENUM_APPS:
                obs_hint = self._empty_observation()
                approval_decision = self._decision("close_app", {"app": "none"}).model_copy(
                    update={"message": f"Close {raw_close_name}"})
                if requires_approval(approval_decision, self.settings.approval_mode, obs_hint,
                                     task_approved=self.task_approved):
                    details = f"Close {raw_close_name} normally (unsaved changes may prompt)\nWindow: Desktop"
                    self.state_changed.emit("Waiting for approval", details[:220])
                    if not self._request_approval(details):
                        return reject("not_approved", {"ok": False, "error": "The action was not approved."})
                self.control.checkpoint()
                if speech_count != self._speech_count:
                    return {"ok": False, "interrupted": True, "action": "close_app", "may_have_executed": False,
                            "error": "Not executed: the user started speaking. Listen before acting."}
                self.state_changed.emit("Acting", "Closing " + raw_close_name)
                log.info("action_started tool=act action=close_app custom=true app=%s", canonical_close[:40])
                self.control.in_action = True
                if self.stream:
                    self.stream.set_busy(True)
                try:
                    remaining_hwnd = self.driver.close_app(canonical_close, self.target_hwnd)
                    self.target_hwnd = remaining_hwnd
                    after = None
                    verification_interrupted = False
                    if self.stream:
                        try:
                            after = self.stream.snapshot(after=time.monotonic() - 0.15, control=self.control)
                            self._publish_frame(after, urgent=True)
                        except ActionInterrupted:
                            verification_interrupted = True
                        except (TimeoutError, RuntimeError):
                            after = None
                    closed = not bool(remaining_hwnd and win.window_available(remaining_hwnd))
                    dialog_buttons = []
                    if closed:
                        self._clear_control_cache()
                    elif self.settings.capture_enabled:
                        dialog_obs = after.observation(False) if after else self._empty_observation()
                        dialog_buttons = self._dialog_buttons(dialog_obs, preferred_hwnd=remaining_hwnd)
                    _, active_title = self._active_window_info()
                    log.info("action_returned tool=act action=close_app custom=true app=%s ok=%s window_still_open=%s dialog_buttons=%d verification_interrupted=%s",
                             canonical_close[:40], closed, not closed, len(dialog_buttons), verification_interrupted)
                    payload = {"ok": closed, "action": "close_app", "closed": closed,
                               "window_still_open": not closed, "active_window": active_title,
                               "coordinate_space": COORDINATE_SPACE,
                               "detail": ("Window closed." if closed else
                                          "A close request was sent, but the window is still open. Use dialog_buttons with act(action=click, element_id=...) if needed."),
                               "fresh_observation": bool(after)}
                    if dialog_buttons:
                        payload["dialog_buttons"] = dialog_buttons
                    if verification_interrupted:
                        payload["verification_interrupted"] = True
                    return payload
                finally:
                    self.control.in_action = False
                    if self.stream:
                        self.stream.set_busy(False)
            args = dict(args, app=canonical_close if canonical_close in KNOWN_ENUM_APPS else raw_close_name)
        raw_element_id = args.get("element_id")
        requested_element = int(raw_element_id) if raw_element_id is not None else -1
        needs_elements = (
            action not in {"open_app", "close_app", "type", "key", "move", "scroll", "drag"}
            and requested_element < 0
        ) or requested_element >= 0
        observation = self._fresh(
            required=action not in {"open_app", "close_app"},
            with_elements=needs_elements,
        )
        pre_frame_hwnd = observation.hwnd
        if self.stream and observation.hwnd:
            # Keep pointer actions and validation in invariant full-desktop space.
            if action in {"click", "double_click", "right_click", "move", "drag", "scroll"}:
                observation = copy.copy(observation)
                observation.hwnd = 0
                observation.title = "Desktop"
        elif action != "open_app" and self.target_hwnd and action in {"type", "key"}:
            observation.hwnd = self.target_hwnd
            observation.title = win.title_of(self.target_hwnd) or observation.title
        exec_observation = observation
        if action in {"click", "double_click", "right_click"} and requested_element >= 0:
            if not (0 <= requested_element < len(self._cached_controls)):
                return reject("stale_element_id",
                              {"ok": False, "error": "element_id is unavailable; call find or check first."})
            if self._cached_control_hwnd and not win.window_available(self._cached_control_hwnd):
                self._clear_control_cache()
                return reject("cached_window_closed",
                              {"ok": False, "error": "The previous target window closed; call find or check before clicking."})
            selected = self._cached_controls[requested_element]
            exec_observation = copy.copy(observation)
            exec_observation.hwnd = self._cached_control_hwnd
            exec_observation.title = win.title_of(self._cached_control_hwnd) or observation.title
            exec_observation.elements = list(self._cached_controls)
            norm_x = max(0, min(1000, round((selected["x"] - observation.bounds.left) * 1000 / max(1, observation.bounds.width))))
            norm_y = max(0, min(1000, round((selected["y"] - observation.bounds.top) * 1000 / max(1, observation.bounds.height))))
            args = dict(args, x=norm_x, y=norm_y)
        decision = self._decision(action, args)
        if action in {"click", "double_click", "right_click"} and requested_element >= 0:
            decision = decision.model_copy(update={"element_id": requested_element})
        validate(decision, exec_observation)
        click_signature = None
        if action == "click":
            click_signature = (decision.x, decision.y)
        elif action in {"double_click", "right_click"}:
            click_signature = (decision.x, decision.y, action)
        if click_signature is None:
            self._reset_click_guard()
        elif self._repeated_click_blocked(click_signature, observation):
            return reject("repeated_click_blocked",
                          {"ok": False, "action": action, "visible_change": False,
                           "error": "Stopped the same click after two attempts with no visible change. Call find or check before trying another target."})
        if not self._approve(decision, exec_observation):
            return reject("not_approved", {"ok": False, "error": "The action was not approved."})
        self.control.checkpoint()
        if speech_count != self._speech_count:
            log.info("action_superseded tool=act action=%s speech_delta=%d elapsed_ms=%d",
                     action, self._speech_count - speech_count,
                     round((time.monotonic() - started_at) * 1000))
            return {"ok": False, "interrupted": True, "action": action, "may_have_executed": False,
                    "error": "Not executed: the user started speaking. Listen before acting."}
        if action == "type" and len(decision.text) > 20000:
            return reject("text_too_long",
                          {"ok": False, "error": "Text exceeds AeroPilot's 20,000 character action limit."})
        if action == "type" and not decision.text:
            return reject("empty_text", {"ok": False, "error": "No text was provided."})

        if action == "open_app":
            self.state_changed.emit("Acting", "Opening " + decision.app)
            log.info("action_started tool=act action=open_app")
            self.control.in_action = True
            if self.stream:
                self.stream.set_busy(True)
            try:
                hwnd = self.driver.execute(decision, observation)
                self.target_hwnd = hwnd
                verified_open = False
                verification_interrupted = False
                title = ""
                if self.stream:
                    # Keep stream on full desktop (hwnd=0) so coordinates never
                    # teleport between cropped windows and full-screen views.
                    try:
                        frame = self.stream.snapshot(after=time.monotonic() - 0.15, timeout=3.0,
                                                     control=self.control)
                        self._publish_frame(frame, urgent=True)
                        title = win.title_of(hwnd) or frame.observation(False).title
                        verified_open = True
                    except ActionInterrupted:
                        verification_interrupted = True
                        title = win.title_of(hwnd)
                    except (TimeoutError, RuntimeError):
                        title = win.title_of(hwnd)
                else:
                    title = win.title_of(hwnd)
                exists = bool(hwnd and win.window_available(hwnd))
                if exists:
                    self._clear_control_cache()
                _, active_title = self._active_window_info()
                log.info("action_returned tool=act action=open_app app=%s ok=%s fresh_observation=%s verification_interrupted=%s",
                         decision.app, exists, verified_open, verification_interrupted)
                payload = {"ok": exists, "action": "open_app", "window": title[:160],
                           "active_window": active_title, "coordinate_space": COORDINATE_SPACE,
                           "fresh_observation": verified_open, "window_exists": exists}
                if exists and not verification_interrupted and self.stream and self.settings.capture_enabled:
                    detected = self._detected_controls_snapshot(observation, preferred_hwnd=hwnd)
                    if detected:
                        payload["detected_controls"] = detected
                if verification_interrupted:
                    payload["verification_interrupted"] = True
                return payload
            finally:
                self.control.in_action = False
                if self.stream:
                    self.stream.set_busy(False)

        if action == "close_app":
            self.state_changed.emit("Acting", "Closing " + decision.app)
            log.info("action_started tool=act action=close_app")
            self.control.in_action = True
            if self.stream:
                self.stream.set_busy(True)
            try:
                remaining_hwnd = self.driver.execute(decision, observation)
                self.target_hwnd = remaining_hwnd
                after = None
                verification_interrupted = False
                if self.stream:
                    try:
                        after = self.stream.snapshot(after=time.monotonic() - 0.15, control=self.control)
                        self._publish_frame(after, urgent=True)
                    except ActionInterrupted:
                        verification_interrupted = True
                    except (TimeoutError, RuntimeError):
                        after = None
                closed = not bool(remaining_hwnd and win.window_available(remaining_hwnd))
                dialog_buttons = []
                if closed:
                    self._clear_control_cache()
                elif self.settings.capture_enabled:
                    dialog_obs = after.observation(False) if after else observation
                    dialog_buttons = self._dialog_buttons(dialog_obs, preferred_hwnd=remaining_hwnd)
                _, active_title = self._active_window_info()
                log.info("action_returned tool=act action=close_app app=%s ok=%s window_still_open=%s dialog_buttons=%d verification_interrupted=%s",
                         decision.app, closed, not closed, len(dialog_buttons), verification_interrupted)
                payload = {"ok": closed, "action": "close_app", "closed": closed,
                           "window_still_open": not closed, "active_window": active_title,
                           "coordinate_space": COORDINATE_SPACE,
                           "detail": ("Window closed." if closed else
                                      "A close request was sent, but the window is still open (likely an unsaved-changes prompt). Use dialog_buttons with act(action=click, element_id=...) if the user chose how to respond."),
                           "fresh_observation": bool(after)}
                if dialog_buttons:
                    payload["dialog_buttons"] = dialog_buttons
                if verification_interrupted:
                    payload["verification_interrupted"] = True
                return payload
            finally:
                self.control.in_action = False
                if self.stream:
                    self.stream.set_busy(False)

        before = exec_observation
        key_is_global = (action == "key" and is_global_hotkey(decision.key or ""))
        if key_is_global:
            # Global Windows shortcuts (WIN+*, ALT+TAB, VOLUME_*, etc.) never
            # require activating a target window first.
            before = copy.copy(observation)
            before.hwnd = 0
            before.title = "Desktop"
        elif action == "type" or action == "key":
            fg = int(win.user.GetForegroundWindow() or 0)
            fg_valid = bool(fg and win.window_available(fg) and win.process_id(fg) != os.getpid())
            if self.target_hwnd and not win.window_available(self.target_hwnd):
                # A popup/profile picker/tab window closed after the last action;
                # release the stale handle and follow the live foreground window.
                log.info("target_released reason=stale_on_input old_hwnd=%s", self.target_hwnd)
                self.target_hwnd = 0
            if fg_valid:
                # Follow whichever non-AeroPilot window/dialog is actually in
                # front so Run dialogs, Quick Settings, Start Search, and
                # newly clicked apps receive typing/keys directly without
                # yanking focus back to a stale handle.
                before = copy.copy(observation)
                before.hwnd = fg
                before.title = win.title_of(fg) or before.title
            elif self.target_hwnd:
                before = copy.copy(observation)
                before.hwnd = self.target_hwnd
                before.title = win.title_of(self.target_hwnd) or before.title
            else:
                return reject("no_target_window",
                              {"ok": False, "error": "Open or focus a target application before typing or pressing keys."})
        self.state_changed.emit("Acting", action.replace("_", " ").title())
        self.control.in_action = True
        if self.stream:
            self.stream.set_busy(True)
        log.info("action_started tool=act action=%s hwnd=%s target_mode=%s element_id=%d key=%s pt=%d,%d",
                 action, before.hwnd, "window" if before.hwnd else "desktop",
                 decision.element_id if action in {"click", "double_click", "right_click"} else -1,
                 (decision.key or "-") if action == "key" else "-",
                 decision.x if action in {"click", "double_click", "right_click", "move", "drag"} else -1,
                 decision.y if action in {"click", "double_click", "right_click", "move", "drag"} else -1)
        action_dispatched = False
        try:
            if self.stream and action in {"click", "double_click", "right_click", "scroll"}:
                def guard(current_action, initial):
                    latest = self.stream.snapshot(after=time.monotonic() - 0.35, control=self.control)
                    x, y = current_action.x, current_action.y
                    if latest.bounds != initial.bounds or region_difference(initial.fingerprint,
                            latest.fingerprint, x, y) > 0.18:
                        raise StaleObservation("The visible target changed before the click.")
                self.driver.guard = guard
            clear_first = (action == "type" and bool(args.get("clear_first")))
            if clear_first:
                clear_obs = copy.copy(before)
                clear_obs.elements = []
                self.driver.execute(self._decision("key", {"key": "CTRL+A"}), clear_obs)
                self.driver.execute(self._decision("key", {"key": "BACKSPACE"}), clear_obs)
            try:
                result_hwnd = self.driver.execute(decision, before)
            except RuntimeError as exc:
                if ("selected control changed" not in str(exc).casefold()
                        or decision.element_id < 0 or action != "click"):
                    raise
                fresh_controls = (uia_elements(before.hwnd, observation.bounds, limit=150)
                                  if before.hwnd else [])
                target_el = before.elements[decision.element_id]
                matches = [item for item in fresh_controls
                           if str(item.get("name", ""))[:100] == target_el.get("name")
                           and item.get("type") == target_el.get("type")]
                if len(matches) != 1:
                    return reject("control_changed",
                                  {"ok": False, "action": action,
                                   "error": "The control changed on screen. Call find or check again."})
                self._cached_controls = fresh_controls
                self._cached_control_hwnd = before.hwnd
                relocated = copy.copy(observation)
                relocated.hwnd = 0
                relocated.elements = []
                fx = max(0, min(1000, round((matches[0]["x"] - observation.bounds.left) * 1000 / max(1, observation.bounds.width))))
                fy = max(0, min(1000, round((matches[0]["y"] - observation.bounds.top) * 1000 / max(1, observation.bounds.height))))
                fallback_decision = decision.model_copy(update={"element_id": -1, "x": fx, "y": fy})
                result_hwnd = self.driver.execute(fallback_decision, relocated)
            action_dispatched = True
            # Only a frame captured after the input can verify it.
            settled = time.monotonic() + SCREEN_SETTLE_SECONDS
            self.control.checkpoint()
            verified = False
            changed = False
            verification_error = ""
            verification_interrupted = False
            if self.stream:
                try:
                    after = self.stream.snapshot(after=settled, control=self.control)
                    same_size = (len(before.fingerprint) == 128 * 96 and
                                 len(after.fingerprint) == 128 * 96)
                    changed = (after.hwnd != pre_frame_hwnd or after.bounds != before.bounds or
                               difference(before.fingerprint, after.fingerprint) > 0.006 or
                               (same_size and scene_changed(before.fingerprint, after.fingerprint)))
                    verified = bool(after.captured_at > before.captured_at)
                    self._publish_frame(after, urgent=True)
                    if click_signature is not None:
                        self._record_click_result(click_signature, after, changed)
                except ActionInterrupted:
                    # Input already succeeded and passed the post-dispatch
                    # checkpoint; report verification as interrupted instead of
                    # claiming the executed action failed.
                    verification_interrupted = True
                    reason = self.control.last_interrupt_reason or "paused"
                    verification_error = f"interrupted_after_dispatch ({reason})"
                    if click_signature is not None:
                        self._record_click_result(click_signature, before, changed=False)
                except (TimeoutError, RuntimeError) as exc:
                    verification_error = str(exc)[:180] or type(exc).__name__
                    if click_signature is not None:
                        self._record_click_result(click_signature, before, changed=False)
            if action in {"type", "key"} and self.target_hwnd:
                self.target_hwnd = result_hwnd or self.target_hwnd
            elif action in {"click", "double_click", "right_click", "drag"}:
                fg_now = int(win.user.GetForegroundWindow() or 0)
                if fg_now and win.window_available(fg_now) and win.process_id(fg_now) != os.getpid():
                    self.target_hwnd = fg_now
                elif self.target_hwnd and not win.window_available(self.target_hwnd):
                    self.target_hwnd = 0
            log.info("action_returned tool=act action=%s ok=true fresh_observation=%s visible_change=%s verification_interrupted=%s verification_error=%s",
                     action, verified, changed, verification_interrupted, verification_error[:80] or "-")
            _, active_title = self._active_window_info()
            window_hwnd = self.target_hwnd or before.hwnd
            payload = {"ok": True, "action": action, "fresh_observation": verified,
                       "visible_change": changed, "active_window": active_title,
                       "coordinate_space": COORDINATE_SPACE,
                       "cursor": self._cursor_norm(before.bounds),
                       "window": (win.title_of(window_hwnd)[:160] if window_hwnd else active_title)}
            if action == "move":
                px, py = before.bounds.point(decision.x, decision.y)
                payload["x"] = decision.x
                payload["y"] = decision.y
                payload["pointer"] = [px, py]
            if action in {"click", "double_click", "right_click", "scroll", "key"} and not verification_interrupted and self.settings.capture_enabled:
                detected = self._detected_controls_snapshot(before, preferred_hwnd=self.target_hwnd or before.hwnd)
                if detected:
                    payload["detected_controls"] = detected
            if action in {"click", "double_click", "right_click"} and decision.element_id >= 0 and not changed:
                payload["tip"] = ("No visible change detected; if this is a list/tree/tab item, "
                                  f"try a coordinate click at ({decision.x}, {decision.y}) or double_click.")
            if verification_interrupted:
                payload["verification_interrupted"] = True
            if verification_error:
                payload["verification_error"] = verification_error
            return payload
        except ActionInterrupted:
            # The driver may have sent the click immediately before speech or
            # human input paused the task. Mark that result as uncertain and
            # block another identical click until a fresh screen change is seen.
            if click_signature is not None and action_dispatched:
                self._record_click_result(click_signature, before, changed=False)
                self._same_click_count = max(2, self._same_click_count)
            may_have_executed = action_dispatched or action == "type"
            result = {"ok": False, "interrupted": True, "action": action,
                      # Typing can stop part way through, before execute() returns.
                      "may_have_executed": may_have_executed,
                      "error": "Action was interrupted; inspect the screen before retrying."}
            if action == "type":
                result["partial_input_possible"] = True
            log.info("action_returned tool=act action=%s ok=false interrupted=true may_have_executed=%s reason=%s",
                     action, may_have_executed, self.control.last_interrupt_reason or "-")
            return result
        finally:
            self.control.in_action = False
            if self.stream:
                self.stream.set_busy(False)
            self.driver.guard = None
            # Reset the coarse idle baseline after injected agent input so a
            # degraded fallback poll cannot pause the agent on its own action.
            self.control.reset_input()
            if not self.control.cancelled.is_set() and self.control.running.is_set():
                self.state_changed.emit("Listening", "Ready for the next request")

    def _find(self, target, scope="auto"):
        self.state_changed.emit("Thinking", "Finding a visible control")
        if not target.strip():
            return {"ok": False, "error": "Enter a control label to find."}
        mode = (scope or "auto").casefold()
        query_key = f"{mode}:{' '.join(target.casefold().split())}"
        now = time.monotonic()
        if query_key == self._find_last_query and self._find_failure_count >= 3 \
                and now - self._find_last_at <= 30.0:
            if not self._find_throttle_notified:
                self.notice.emit(
                    "I could not find that control after three searches. "
                    "I stopped repeating the same search; try another target or approach."
                )
                self._find_throttle_notified = True
            return {
                "ok": False,
                "found": False,
                "loop_prevented": True,
                "target": target[:120],
                "error": "The same target was not found after three searches. Try a different target or approach.",
            }
        if query_key != self._find_last_query or now - self._find_last_at > 30.0:
            self._find_last_query = query_key
            self._find_failure_count = 0
            self._find_throttle_notified = False
        blocker = self._consent_blocker(needs_observation=True, needs_screen_share=True,
                                        action_label="find")
        if blocker:
            return blocker
        if self.stream and self.settings.send_screen:
            try:
                latest_frame = self.stream.snapshot(after=time.monotonic() - 0.4, timeout=3.0,
                                                    control=self.control)
                self._publish_frame(latest_frame, urgent=True)
                observation = latest_frame.observation()
            except win.WindowUnavailable:
                observation = self._fresh(required=True)
        else:
            observation = self._fresh(required=True)
        if mode == "taskbar":
            control_hwnd, controls = self._scan_taskbar_controls(observation)
            self._cached_controls = list(controls)
            self._cached_control_hwnd = control_hwnd
            source = "taskbar"
        else:
            control_hwnd, controls = self._scan_controls(observation)
            source = "window"
        terms = _expand_ui_query(target)
        scored = []
        intent = subscription_intent(target)
        for index, item in enumerate(controls):
            name = str(item.get("name", ""))
            if not name or subscription_label_conflicts(intent, name):
                continue
            score = _score_control_match(name, terms)
            if score > 0:
                scored.append((score, index, item))
        scored.sort(key=lambda entry: (-entry[0], entry[1]))
        found = [self._format_control(idx, itm, observation.bounds) for _s, idx, itm in scored[:12]]
        if not found and mode == "auto":
            tray_hwnd, tray_controls = self._scan_taskbar_controls(observation)
            tray_scored = []
            intent = subscription_intent(target)
            for index, item in enumerate(tray_controls):
                name = str(item.get("name", ""))
                if not name or subscription_label_conflicts(intent, name):
                    continue
                score = _score_control_match(name, terms)
                if score > 0:
                    tray_scored.append((score, index, item))
            if tray_scored:
                tray_scored.sort(key=lambda entry: (-entry[0], entry[1]))
                control_hwnd = tray_hwnd
                controls = tray_controls
                self._cached_controls = list(tray_controls)
                self._cached_control_hwnd = tray_hwnd
                found = [self._format_control(idx, itm, observation.bounds)
                         for _s, idx, itm in tray_scored[:12]]
                source = "taskbar"
        active_title = ("Taskbar" if source == "taskbar"
                        else (win.title_of(control_hwnd)[:160] if control_hwnd else observation.title[:160]))
        log.info("find_result scope=%s source=%s found=%s count=%d scanned=%d",
                 mode, source, bool(found), len(found), len(controls))
        payload = {"ok": True, "found": bool(found), "target": target[:120], "source": source,
                   "controls": found, "active_window": active_title,
                   "coordinate_space": COORDINATE_SPACE,
                   "cursor": self._cursor_norm(observation.bounds),
                   "captured_at": observation.captured_at}
        if found:
            self._find_failure_count = 0
            self._find_last_at = time.monotonic()
            self._find_throttle_notified = False
        else:
            self._find_failure_count += 1
            self._find_last_at = time.monotonic()
            if self._find_failure_count >= 3:
                payload["loop_prevented"] = True
                payload["error"] = (
                    "The target was not found after three searches. Do not repeat this search; "
                    "try a different target or approach."
                )
                if not self._find_throttle_notified:
                    self.notice.emit(
                        "I could not find that control after three searches. "
                        "I stopped repeating the same search; try another target or approach."
                    )
                    self._find_throttle_notified = True
            button_roles = {"button", "menuitem", "hyperlink", "listitem", "treeitem", "tabitem", "edit"}
            payload["available_buttons"] = [
                self._format_control(index, item, observation.bounds)
                for index, item in enumerate(controls)
                if item.get("name") and str(item.get("type", "")).casefold() in button_roles
            ][:20]
        return payload

    def _check(self, question):
        self.state_changed.emit("Thinking", "Checking the latest screen")
        blocker = self._consent_blocker(needs_observation=True, needs_screen_share=True,
                                        action_label="check")
        if blocker:
            return blocker
        if self.stream and self.settings.send_screen:
            try:
                latest_frame = self.stream.snapshot(after=time.monotonic() - 0.4, timeout=3.0,
                                                    control=self.control)
                self._publish_frame(latest_frame, urgent=True)
                observation = latest_frame.observation()
            except win.WindowUnavailable:
                observation = self._fresh(required=True)
        else:
            observation = self._fresh(required=True)
        control_hwnd, controls = self._scan_controls(observation)
        formatted = [self._format_control(index, item, observation.bounds)
                     for index, item in enumerate(controls) if item.get("name")][:40]
        focused = next((self._format_control(index, item, observation.bounds)
                        for index, item in enumerate(controls) if item.get("focused")), None)
        active_title = (win.title_of(control_hwnd)[:160] if control_hwnd else observation.title[:160])
        payload = {"ok": True, "question": question[:180], "captured_at": observation.captured_at,
                   "window": active_title, "active_window": active_title,
                   "coordinate_space": COORDINATE_SPACE,
                   "screen_resolution": [observation.bounds.width, observation.bounds.height],
                   "cursor": self._cursor_norm(observation.bounds),
                   "open_windows": self._list_open_windows(),
                   "visible_controls": formatted}
        if focused is not None:
            payload["focused_control"] = focused
        return payload

    def _inspect(self, args):
        self.state_changed.emit("Thinking", "Inspecting screen region")
        blocker = self._consent_blocker(needs_observation=True, needs_screen_share=True,
                                        action_label="inspect")
        if blocker:
            return blocker
        if self.stream is None:
            return {"ok": False, "error": "Screen observation stream is unavailable."}
        frame = self.stream.snapshot(after=time.monotonic() - 0.4, timeout=3.0,
                                     control=self.control)
        x = int(args.get("x", 500))
        y = int(args.get("y", 500))
        width = int(args.get("width", 280))
        height = int(args.get("height", 280))
        jpeg, region_norm = zoom_region_with_grid(frame.image, x, y, width, height)
        voice = self.voice
        if voice and self.settings.send_screen and hasattr(voice, "publish_jpeg"):
            voice.publish_jpeg(jpeg)
        log.info("inspect_region center=%d,%d region=%s", x, y, region_norm)
        return {
            "ok": True,
            "region_norm": region_norm,
            "coordinate_space": COORDINATE_SPACE,
            "note": ("A zoomed image covering original full-desktop coordinates "
                     f"x={region_norm[0]}..{region_norm[2]}, y={region_norm[1]}..{region_norm[3]} "
                     "was sent right before this result. Read the exact grid numbers on that zoom to click."),
        }

    def _abort_active_task_if_any(self, reason="superseded"):
        runner, active_id, _ = self._active_task_runner()
        if runner is None:
            return
        abort_fn = getattr(runner, "abort", None)
        if callable(abort_fn):
            abort_fn()
        self.driver.release_held()
        self._release_openskydive_input()
        rthread = getattr(runner, "thread", None)
        if isinstance(rthread, threading.Thread) and rthread.is_alive():
            rthread.join(timeout=0.35)
        self.control.replanning.clear()
        with self._lock:
            if self.task_runner is runner:
                self.task_runner = None
                self._active_task_id = ""
                self._active_task_goal = ""
        log.info("background_task_aborted task_id=%s reason=%s", active_id or "-", reason)

    def _create_document(self, args):
        title = str(args.get("title", "")).strip()
        if not title:
            return {"ok": False, "error": "Document title is required."}
        sections = args.get("sections") if isinstance(args.get("sections"), list) else []
        body_text = str(args.get("body_text", "") or "")
        if not sections and not body_text.strip():
            return {"ok": False, "error": "Provide sections or body_text with the complete document content."}
        open_after = args.get("open_after", True) is not False
        self._abort_active_task_if_any("superseded_by_create_document")
        path = create_word_document(title, sections=sections, body_text=body_text)
        opened = False
        if open_after:
            try:
                open_office_file(path)
                opened = True
            except Exception as exc:
                log.info("office_open_failed file=%s error=%s", path.name, type(exc).__name__)
        log.info("office_document_created path=%s sections=%d opened=%s", path.name, len(sections), opened)
        self.notice.emit(f"{lang.tr('Document created', 'تم إنشاء المستند')}: {path.name}")
        return {"ok": True, "path": str(path), "filename": path.name, "opened": opened}

    def _create_spreadsheet(self, args):
        title = str(args.get("title", "")).strip()
        headers = args.get("headers") if isinstance(args.get("headers"), list) else []
        rows = args.get("rows") if isinstance(args.get("rows"), list) else []
        if not title:
            return {"ok": False, "error": "Spreadsheet title is required."}
        if not headers and not rows:
            return {"ok": False, "error": "Provide headers and rows for the spreadsheet."}
        parsed_rows = []
        for row in rows:
            if not isinstance(row, list):
                continue
            converted = []
            for cell in row:
                if isinstance(cell, str):
                    s = cell.strip()
                    if s and not s.startswith("="):
                        try:
                            converted.append(int(s) if re.fullmatch(r"-?\d+", s) else float(s))
                            continue
                        except ValueError:
                            pass
                    converted.append(cell)
                else:
                    converted.append(cell)
            parsed_rows.append(converted)
        open_after = args.get("open_after", True) is not False
        self._abort_active_task_if_any("superseded_by_create_spreadsheet")
        sheet_name = str(args.get("sheet_name") or "Sheet1")
        path = create_excel_workbook(title, headers, parsed_rows, sheet_name=sheet_name)
        opened = False
        if open_after:
            try:
                open_office_file(path)
                opened = True
            except Exception as exc:
                log.info("office_open_failed file=%s error=%s", path.name, type(exc).__name__)
        log.info("office_spreadsheet_created path=%s rows=%d opened=%s", path.name, len(parsed_rows), opened)
        self.notice.emit(f"{lang.tr('Spreadsheet created', 'تم إنشاء الجدول')}: {path.name}")
        return {"ok": True, "path": str(path), "filename": path.name, "rows": len(parsed_rows), "opened": opened}

    def _draw(self, args):
        if args.get("clear"):
            finished = threading.Event()
            result = {"visible": False}
            self.draw_requested.emit({
                "clear": True,
                "respond": lambda visible: (result.update(visible=bool(visible)), finished.set()),
            })
            deadline = time.monotonic() + 2
            while not finished.wait(0.05):
                self.control.checkpoint()
                if time.monotonic() >= deadline:
                    break
            return {"ok": True, "cleared": True}

        self.state_changed.emit("Acting", "Drawing a screen annotation")
        blocker = self._consent_blocker(needs_observation=True, needs_screen_share=True,
                                        action_label="draw")
        if blocker:
            return blocker

        raw_items = args.get("items") if isinstance(args.get("items"), list) else []
        if not raw_items and (args.get("target") or "x" in args or "y" in args):
            raw_items = [args]
        need_elements = any(bool(str(it.get("target", "")).strip()) for it in raw_items)
        observation = self._fresh(required=True, with_elements=need_elements)
        tray_obs = None
        ocr_frame_image = None
        if need_elements and self.stream is not None:
            try:
                snap = self.stream.snapshot(after=time.monotonic() - 0.5, timeout=1.0, control=self.control)
                ocr_frame_image = getattr(snap, "image", None)
            except Exception:
                ocr_frame_image = None
        resolved_items = []
        for idx, it in enumerate(raw_items[:6]):
            style = str(it.get("style", "circle"))
            color = str(it.get("color", "accent"))
            number = max(1, min(99, int(it.get("number", idx + 1))))
            label = str(it.get("label", ""))[:120]
            target_name = str(it.get("target", "")).strip()
            rect_px = None
            if target_name:
                match = resolve_target(target_name, observation, image=None, use_ocr=False)
                if match.status != "matched":
                    if tray_obs is None:
                        tray_hwnd, tray_controls = self._scan_taskbar_controls(observation, limit=80)
                        if tray_hwnd and tray_controls:
                            tray_obs = copy.copy(observation)
                            tray_obs.hwnd = tray_hwnd
                            tray_obs.elements = tray_controls
                        else:
                            tray_obs = False
                    if tray_obs:
                        tray_match = resolve_target(target_name, tray_obs, image=None, use_ocr=False)
                        if tray_match.status == "matched":
                            match = tray_match
                if match.status != "matched" and ocr_frame_image is not None:
                    ocr_match = resolve_target(target_name, observation, image=ocr_frame_image, use_ocr=True)
                    if ocr_match.status == "matched":
                        match = ocr_match
                if match.status != "matched" or match.element is None:
                    return {
                        "ok": False,
                        "annotated": False,
                        "found": False,
                        "status": match.status,
                        "target": target_name[:80],
                        "error": (f"Could not uniquely locate {target_name!r}; no mark was drawn. "
                                  "Refresh the screen and choose a distinct visible control."),
                    }
                if match.status == "matched" and match.element is not None:
                    r = match.element.get("rect")
                    if isinstance(r, (list, tuple)) and len(r) == 4:
                        rect_px = (int(r[0]), int(r[1]), int(r[2]), int(r[3]))
                    else:
                        cx, cy = int(match.element["x"]), int(match.element["y"])
                        rect_px = (cx - 22, cy - 22, cx + 22, cy + 22)
                    if style == "arrow":
                        rect_px = arrow_to_element(rect_px, observation.bounds)
                    if not label:
                        label = str(match.element.get("name", target_name))[:40]
            if rect_px is None:
                if "x" not in it and "y" not in it:
                    continue
                x = int(it.get("x", 0))
                y = int(it.get("y", 0))
                x2 = int(it.get("x2", x))
                y2 = int(it.get("y2", y))
                if x2 == x and y2 == y and style in ("circle", "box"):
                    x, x2 = max(0, x - 28), min(1000, x + 28)
                    y, y2 = max(0, y - 28), min(1000, y + 28)
                start = observation.bounds.point(x, y)
                end = observation.bounds.point(x2, y2)
                rect_px = (start[0], start[1], end[0], end[1])
            resolved_items.append({
                "x": rect_px[0], "y": rect_px[1], "x2": rect_px[2], "y2": rect_px[3],
                "label": label, "style": style, "color": color, "number": number,
            })

        answer_text = str(args.get("answer", "") or "").strip()[:4000]
        if not resolved_items and not answer_text:
            return {"ok": False, "error": "Provide target/x,y coordinates, items, or answer text to draw."}
        finished = threading.Event()
        result = {"visible": False, "count": 0}

        def acknowledge(visible_count):
            if isinstance(visible_count, bool):
                count = int(visible_count)
            else:
                try:
                    count = max(0, int(visible_count))
                except (TypeError, ValueError):
                    count = 0
            result.update(visible=count > 0, count=count)
            finished.set()

        request = {
            "items": resolved_items,
            "answer": answer_text,
            "keep": bool(args.get("keep", False)),
            "respond": acknowledge,
        }
        if resolved_items:
            request.update(resolved_items[0])
        self.draw_requested.emit(request)
        deadline = time.monotonic() + 3
        while not finished.wait(0.05):
            self.control.checkpoint()
            if time.monotonic() >= deadline:
                break
        visible = result["visible"]
        drawn_count = min(result["count"], len(resolved_items)) if resolved_items else 0
        return {"ok": bool(visible), "annotated": drawn_count > 0, "count": drawn_count,
                "answer_shown": bool(answer_text and visible), "captured_at": observation.captured_at}

    def _click_target(self, args):
        """Three-tier semantic click: UIA/DOM (<50ms) -> WinRT OCR -> background planner."""
        target = str(args.get("target", "")).strip()
        if not target:
            return {"ok": False, "error": "target label is required."}
        blocker = self._consent_blocker(needs_observation=True, needs_screen_share=False,
                                        action_label="click_target")
        if blocker:
            return blocker
        if self.stream is None:
            return self._start_background_task(f"Click on {target}")
        speech_count = self._speech_count
        button = str(args.get("button", "left")).casefold()
        double = bool(args.get("double", False))
        kind = "right_click" if button == "right" else ("double_click" if double else "click")
        escalation_goal = str(args.get("_escalation_goal") or "").strip()
        if not escalation_goal:
            prefix = "Double-click" if double else ("Right-click" if button == "right" else "Click")
            escalation_goal = f"Single step only: {prefix.lower()} '{target}' once on screen, then report done."
        frame = self.stream.snapshot(after=time.monotonic() - 0.35, timeout=3.0, control=self.control)
        observation = observe_image(frame.hwnd, frame.bounds, getattr(frame, "image", None),
                                    with_elements=True, encode_jpeg=False)
        observation.snapshot_id = getattr(frame, "sequence", 0)
        resolved = resolve_target(target, observation, image=getattr(frame, "image", None), use_ocr=False)
        if resolved.status == "not_found":
            tray_hwnd, tray_controls = self._scan_taskbar_controls(observation, limit=80)
            if tray_hwnd and tray_controls:
                for item in tray_controls:
                    item.setdefault("hwnd", tray_hwnd)
                tray_obs = copy.copy(observation)
                tray_obs.hwnd = tray_hwnd
                tray_obs.elements = tray_controls
                tray_resolved = resolve_target(target, tray_obs, image=None, use_ocr=False)
                if tray_resolved.status in {"matched", "ambiguous"}:
                    resolved = tray_resolved
        if resolved.status == "not_found" and getattr(frame, "image", None) is not None:
            resolved = resolve_target(target, observation, image=getattr(frame, "image", None), use_ocr=True)
        if resolved.status != "matched" or resolved.element is None:
            if self.settings.send_screen:
                return self._start_background_task(escalation_goal)
            return {"ok": False, "found": False, "status": resolved.status,
                    "error": f"Could not uniquely locate {target!r} on the screen."}
        el = resolved.element
        decision = self._decision(kind, {"x": resolved.x_norm, "y": resolved.y_norm}).model_copy(
            update={"element_id": int(el.get("id", -1)), "message": f"{kind} {target}"})
        exec_obs = copy.copy(observation)
        if resolved.via == "uia":
            exec_obs.hwnd = int(el.get("hwnd") or self._control_hwnd(observation.hwnd) or observation.hwnd)
        else:
            # For DOM/OCR targets, dispatch smooth coordinate click in full-desktop space.
            exec_obs.hwnd = 0
            exec_obs.elements = []
            decision = decision.model_copy(update={"element_id": -1})
        sig = (resolved.x_norm, resolved.y_norm) if kind == "click" else (resolved.x_norm, resolved.y_norm, kind)
        if self._repeated_click_blocked(sig, observation):
            return {"ok": False, "visible_change": False,
                    "error": "Stopped repeating unchanged click; call do_task to inspect and adjust."}
        if not self._approve(decision, observation):
            return {"ok": False, "error": "The action was not approved."}
        self.control.checkpoint()
        if speech_count != self._speech_count:
            return {"ok": False, "interrupted": True, "action": kind, "may_have_executed": False,
                    "error": "Not executed: the user started speaking. Listen before acting."}
        fresh = self.stream.snapshot(after=time.monotonic() - 0.05, timeout=2.0, control=self.control)
        actual_el = element_at_point(el["x"], el["y"]) if resolved.via == "uia" else None
        gate = verify_click_target(
            before_fingerprint=observation.fingerprint,
            latest_fingerprint=fresh.fingerprint,
            target_xy=(resolved.x_norm, resolved.y_norm),
            expected_name=str(el.get("name", "")) if resolved.via == "uia" else "",
            actual_element=actual_el,
            region_threshold=0.25 if resolved.via == "uia" else 0.14,
        )
        if not gate.ok or fresh.bounds != frame.bounds:
            log.info("click_target_gate_rejected target=%s via=%s reason=%s", target[:40], resolved.via,
                     gate.reason if not gate.ok else "bounds_changed")
            if self.settings.send_screen:
                return self._start_background_task(escalation_goal)
            return {"ok": False, "error": gate.detail or "Window changed before clicking."}
        self.control.checkpoint()
        self.state_changed.emit("Acting", f"Clicking {el.get('name', target)[:40]}")
        self.control.in_action = True
        self.stream.set_busy(True)
        try:
            self.driver.execute(decision, exec_obs)
            self.control.sleep(0.14)
        finally:
            self.control.in_action = False
            self.control.reset_input()
            self.stream.set_busy(False)
        after = self.stream.snapshot(after=time.monotonic(), timeout=2.0, control=self.control)
        changed = (after.hwnd != observation.hwnd
                   or difference(observation.fingerprint, after.fingerprint) > 0.006
                   or scene_changed(observation.fingerprint, after.fingerprint))
        self._publish_frame(after, urgent=True)
        self._record_click_result(sig, after, changed)
        log.info("click_target_done target=%s via=%s label=%s changed=%s",
                 target[:40], resolved.via, str(el.get("name", ""))[:40], changed)
        return {
            "ok": True,
            "via": resolved.via,
            "matched": str(el.get("name", target))[:80],
            "x": resolved.x_norm,
            "y": resolved.y_norm,
            "visible_change": changed,
        }

    def _type_target(self, args):
        """Semantic type (focus named box if provided -> type text -> optional Enter)."""
        text = str(args.get("text", ""))
        if not text:
            return {"ok": False, "error": "text is required."}
        target = str(args.get("target", "")).strip()
        submit = bool(args.get("submit", False))
        clear_first = bool(args.get("clear_first", False))
        blocker = self._consent_blocker(needs_observation=True, needs_screen_share=False,
                                        action_label="type_target")
        if blocker:
            return blocker
        if target:
            if self.stream is None:
                return self._start_background_task(f"Type {text!r} into {target}")
            suffix = " and press Enter" if submit else ""
            click_res = self._click_target({
                "target": target,
                "button": "left",
                "_escalation_goal": f"Single step only: type {text!r} into '{target}'{suffix}, then report done.",
            })
            if not click_res.get("ok") and click_res.get("status") != "accepted":
                return click_res
            if click_res.get("status") == "accepted":
                return click_res
        res = self._act({"action": "type", "text": text, "clear_first": clear_first})
        if not res.get("ok"):
            return res
        if submit:
            key_res = self._act({"action": "key", "key": "ENTER"})
            res["submitted"] = bool(key_res.get("ok"))
        return res

    def _task_approval(self, details, runner):
        request = ApprovalRequest(str(details)[:1600], runner.answer_approval)
        self.approval_requested.emit(request)

    def _get_shared_planner(self):
        with self._lock:
            if self._shared_planner is not None:
                return self._shared_planner
            try:
                planner = PlanningServices(provider_factory=create_provider).create(
                    self.settings,
                    self.credentials,
                    lambda msg: log.info("task_event %s", str(msg)[:200]),
                )
            except Exception:
                return None
            self._shared_planner = planner
            return planner

    @staticmethod
    def _same_goal(a, b):
        na = " ".join(_normalize_ui_text(a).split())
        nb = " ".join(_normalize_ui_text(b).split())
        return bool(na and nb and (na == nb or (min(len(na), len(nb)) >= 10 and (na in nb or nb in na))))

    def _start_background_task(self, goal):
        goal = str(goal or "").strip()
        if not goal:
            return {"ok": False, "error": "A task description is required."}
        blocker = self._consent_blocker(needs_observation=True, needs_screen_share=True,
                                        action_label="Task Agent delegation")
        if blocker:
            return blocker
        with self._lock:
            runner = self.task_runner
            aborted_ev = getattr(runner, "aborted", None)
            is_aborted = bool(aborted_ev and aborted_ev.is_set() is True)
            if runner and runner.thread and runner.thread.is_alive() and not is_aborted:
                if self._same_goal(goal, self._active_task_goal):
                    log.info("task_duplicate_suppressed task_id=%s", self._active_task_id)
                    return {
                        "ok": True,
                        "status": "already_running",
                        "task_id": self._active_task_id,
                        "goal": self._active_task_goal,
                        "message": "This task is already running in the background.",
                    }
                return {
                    "ok": False,
                    "status": "busy",
                    "task_id": self._active_task_id,
                    "active_goal": self._active_task_goal,
                    "error": "Another task is already running. Call correct to modify it or stop to cancel it.",
                }
            self._task_seq += 1
            task_id = f"task-{self._task_seq}"
            self._last_task_result = None
            events = AgentEvents()
            runner = OpenSkydiveTaskAgent(
                self.settings, self.credentials, events, host=self,
            )
            self.task_runner = runner
            self._active_task_id = task_id
            self._active_task_goal = goal
            previous_stream_active = getattr(self.stream, "active", None) if self.stream else None

        started_at = time.monotonic()
        self.state_changed.emit("Acting", f"Running {task_id}")
        lang.note(goal)
        self.notice.emit(f"{lang.tr('Working on', 'جاري تنفيذ')}: {goal[:100]}")
        log.info("task_accepted task_id=%s engine=openskydive_brain", task_id)
        diagnostic("task_started", task_id=task_id,
                   scope=getattr(self.settings, "observation_scope", "desktop"))

        def on_draft(text):
            msg = str(text or "").strip()
            if msg:
                self.notice.emit(msg[:120])
                lowered = msg.casefold()
                phase = "Thinking" if any(word in lowered for word in ("planning", "reading", "thinking")) else "Acting"
                self.state_changed.emit(phase, msg[:120])

        def on_finished(outcome, message):
            elapsed_ms = round((time.monotonic() - started_at) * 1000)
            self.task_approved = False
            with self._lock:
                if self.task_runner is runner:
                    self._last_task_result = {
                        "task_id": task_id,
                        "outcome": str(outcome or "failed"),
                        "message": str(message or "Task ended without a result.")[:220],
                    }
                    self.task_runner = None
                    self._active_task_id = ""
                    self._active_task_goal = ""
            if self.stream:
                if previous_stream_active is not None:
                    self.stream.active = previous_stream_active
                if hasattr(self.stream, "set_target"):
                    self.stream.set_target(
                        0 if getattr(self.settings, "observation_scope", "desktop") == "desktop"
                        else self.target_hwnd)
                try:
                    metrics = self.stream.measurements()
                except (AttributeError, RuntimeError, TypeError, ValueError):
                    metrics = {}
            else:
                metrics = {}
            provider = getattr(runner, "_diagnostic_provider", None)
            def metric_number(name, scale=1):
                value = metrics.get(name, 0)
                if type(value) not in (int, float):
                    return 0
                return round(value * scale)

            diagnostic("task_finished", task_id=task_id,
                       outcome=str(outcome or "failed"), elapsed_ms=elapsed_ms,
                       request_count=int(getattr(provider, "_sequence", 0) or 0),
                       image_parts_provided=int(getattr(provider, "_image_parts_provided", 0) or 0),
                       frames_captured=metric_number("captured"),
                       frames_dropped=metric_number("dropped"),
                       capture_fps_milli=metric_number("capture_fps", 1000))
            log.info("task_finished task_id=%s outcome=%s elapsed_ms=%d engine=openskydive_brain",
                     task_id, outcome, elapsed_ms)
            text = str(message or "").strip()[:220]
            if not self._stopped and not self.control.cancelled.is_set():
                if outcome == "complete":
                    self.state_changed.emit("Listening", text or "Task completed")
                    self.notice.emit(text or lang.tr('Task finished', 'تم تنفيذ المهمة'))
                elif outcome == "question":
                    self.state_changed.emit("Waiting", text or "Needs input")
                    self.notice.emit(text)
                else:
                    self.state_changed.emit("Listening", text or "Task stopped")
                    if text:
                        self.notice.emit(text)
                voice = self.voice
                if voice and hasattr(voice, "context"):
                    voice.context(
                        f"[Background {task_id} {outcome}: {text}. Briefly inform the user and wait for instructions.]",
                        respond=True,
                    )

        events.approval.connect(
            lambda details, current=runner: self._task_approval(details, current),
            Qt.ConnectionType.DirectConnection,
        )
        events.draft.connect(on_draft, Qt.ConnectionType.DirectConnection)
        events.phase.connect(
            lambda phase: self.state_changed.emit(phase, phase),
            Qt.ConnectionType.DirectConnection,
        )
        events.event.connect(
            lambda detail: log.info("task_event %s", str(detail)[:200]),
            Qt.ConnectionType.DirectConnection,
        )
        events.finished.connect(on_finished, Qt.ConnectionType.DirectConnection)
        runner.start(goal, self.target_hwnd, [], ())
        return {
            "ok": True,
            "status": "accepted",
            "task_id": task_id,
            "goal": goal,
            "message": "Task accepted and running in the background.",
        }

    def _openskydive_task(self, args):
        """Map the upstream task list onto the active OpenSkydive Brain job."""
        operation = str(args.get("op", "status")).casefold()
        if operation == "delegate":
            return self._start_background_task(str(args.get("text", "")))
        if operation == "status":
            runner, task_id, goal = self._active_task_runner()
            return {"ok": True, "running": runner is not None,
                    "task_id": task_id, "goal": goal}
        if operation == "add":
            runner, task_id, _goal = self._active_task_runner()
            text = str(args.get("text", "")).strip()
            if runner is not None and text:
                accepted = runner.add_feedback(text)
                return {"ok": bool(accepted), "status": "correction_queued", "task_id": task_id}
            return {"ok": False, "error": "No active task accepts a correction right now."}
        if operation == "stop":
            runner, task_id, _goal = self._active_task_runner()
            if runner is None:
                return {"ok": True, "status": "no_delegated_task"}
            abort_fn = getattr(runner, "abort", None)
            if callable(abort_fn):
                abort_fn()
            self.driver.release_held()
            self._release_openskydive_input()
            return {"ok": True, "status": "task_stopping", "task_id": task_id}
        return {"ok": False, "error": "Unsupported OpenSkydive task operation."}

    def _delegated_task(self, args):
        """Send voice task requests to the isolated Windows-MCP facade."""
        facade = self.task_facade
        if facade is None:
            return {"ok": False, "error": "The Windows-MCP task session is not attached."}
        operation = str(args.get("op", "status") or "status").strip().casefold()
        if operation == "delegate":
            text = str(args.get("text", "") or "").strip()
            if not text:
                return {"ok": False, "error": "The complete desktop task is required."}
            try:
                task_id = facade.submit_task(text)
            except Exception as exc:
                return {"ok": False, "error": f"Windows-MCP could not accept the task ({type(exc).__name__})."}
            self.state_changed.emit("Thinking", "Windows-MCP accepted the desktop task")
            return {"ok": True, "status": "accepted", "task_id": task_id}
        if operation == "status":
            snapshot = facade.snapshot()
            result = {
                "ok": True,
                "state": str(snapshot.state),
                "active": bool(snapshot.active),
            }
            task_id = str(getattr(snapshot, "task_id", "") or "")
            if task_id:
                result["task_id"] = task_id
            outcome = str(getattr(facade, "last_result", "") or "")
            if outcome and not snapshot.active:
                result["result"] = outcome
            return result
        if operation == "stop":
            cancelled = bool(facade.cancel_task())
            if self.driver is not None:
                self.driver.release_held()
            self._release_openskydive_input()
            return {"ok": True, "status": "task_stopping" if cancelled else "no_active_task"}
        return {"ok": False, "error": "Unsupported Windows-MCP task operation."}

    def _task(self, args):
        operation = str(args.get("operation", "status")).casefold()
        runner = self.task_runner
        if operation == "status":
            return {"ok": True, "running": bool(runner and runner.thread and runner.thread.is_alive())}
        if operation == "pause":
            self.control.pause()
            self.state_changed.emit("Paused", "Task paused")
            return {"ok": True, "status": "paused"}
        if operation == "resume":
            self.resume()
            return {"ok": True, "status": "resumed"}
        if operation == "stop":
            self.stop()
            return {"ok": True, "status": "stopped"}
        if operation != "delegate":
            return {"ok": False, "error": "Unsupported task operation."}
        return self._start_background_task(str(args.get("goal", "")))
