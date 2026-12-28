"""Three-tier semantic target resolver (UIA + DOM -> WinRT OCR -> background planner).

Combines OpenSkydive's coordinate-free voice targeting + ambiguity guard with
AeroPilot's normalized Arabic/English matching, Chrome DOM bridge, and local WinRT OCR.
"""
from dataclasses import dataclass
import re

from computer.ocr import ocr_elements

_BIDI_MARKS = re.compile(r"[\u200e\u200f\u202a-\u202e\u2066-\u2069]")
_ARABIC_MARKS = re.compile(r"[\u0640\u064b-\u065f\u0670]")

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
    ("join", "انضمام"),
    ("skip", "skip ad", "skip ads", "تخطي", "تخطي الإعلان", "تخطي الاعلان", "تخطي الإعلانات", "تجاوز"),
    ("fullscreen", "full screen", "ملء الشاشة", "شاشة كاملة", "تكبير الشاشة", "كبر الشاشة"),
    ("seek slider", "شريط التمرير", "شريط التقدم", "تقديم الفيديو"),
    ("play", "pause", "تشغيل", "إيقاف مؤقت"),
    ("save", "حفظ"),
    ("cancel", "إلغاء", "الغاء", "إلغاء الأمر"),
    ("close", "إغلاق", "اغلاق"),
    ("ok", "موافق", "حسنا"),
    ("yes", "نعم"),
    ("no", "لا"),
    ("search", "بحث", "البحث", "مربع البحث"),
    ("settings", "الإعدادات", "إعدادات", "اعدادات"),
    ("volume", "sound", "speakers", "audio", "eartrumpet", "الصوت", "صوت", "مكبر الصوت", "السماعات"),
    ("mute", "كتم", "كتم الصوت"),
    ("start", "بدء", "ابدأ", "ابدا", "قائمة ابدأ", "قائمة بدء"),
    ("clock", "الساعة", "ساعة النظام", "ساعة"),
    ("address bar", "شريط العنوان", "عنوان"),
    ("new tab", "علامة تبويب جديدة", "تبويب جديد", "التبويب الجديد"),
    ("back", "رجوع", "للخلف"),
    ("forward", "تقدم", "للأمام"),
    ("refresh", "تحديث"),
    ("home", "الرئيسية", "الصفحة الرئيسية"),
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

_ORDINALS = {
    "first": 1, "1st": 1, "الاول": 1, "الاولي": 1, "اول": 1,
    "second": 2, "2nd": 2, "الثاني": 2, "الثانيه": 2, "ثاني": 2, "تاني": 2,
    "third": 3, "3rd": 3, "الثالث": 3, "الثالثه": 3, "ثالث": 3, "تالت": 3,
    "fourth": 4, "4th": 4, "الرابع": 4, "رابع": 4,
    "fifth": 5, "5th": 5, "الخامس": 5, "خامس": 5,
    "last": -1, "الاخير": -1, "الاخيره": -1, "اخير": -1,
}

_TEXT_ROLES = {"Edit", "Document", "ComboBox"}
_BUTTON_ROLES = {"Button", "MenuItem", "Hyperlink", "TabItem", "CheckBox", "RadioButton", "SplitButton"}
_ROLE_WORDS = {
    "field": _TEXT_ROLES, "box": _TEXT_ROLES, "input": _TEXT_ROLES, "searchbox": _TEXT_ROLES,
    "حقل": _TEXT_ROLES, "مربع": _TEXT_ROLES, "خانه": _TEXT_ROLES, "شريط": _TEXT_ROLES,
    "button": _BUTTON_ROLES, "زر": _BUTTON_ROLES, "كبسه": _BUTTON_ROLES,
    "link": {"Hyperlink"}, "رابط": {"Hyperlink"},
    "tab": {"TabItem"}, "تبويب": {"TabItem"},
    "menu": {"MenuItem"}, "قائمه": {"MenuItem"},
}

_STOP_WORDS = {
    "the", "a", "an", "on", "in", "of", "to", "at", "for", "please", "button", "field",
    "على", "في", "من", "الى", "زر", "حقل", "مربع", "اضغط", "انقر", "اكتب", "افتح",
}


def clean_ui_label(text):
    return _BIDI_MARKS.sub("", str(text or "")).strip()


def normalize_ui_text(text):
    cleaned = _ARABIC_MARKS.sub("", clean_ui_label(text)).casefold()
    return (cleaned.replace("أ", "ا").replace("إ", "ا").replace("آ", "ا")
            .replace("ى", "ي").replace("ة", "ه"))


def subscription_intent(text):
    """Return an explicit subscription-state intent, if present in a target."""
    normalized = normalize_ui_text(text)
    words = set(normalized.split())
    if any(value in normalized for value in ("unsubscribe", "الغاء الاشتراك", "الغي الاشتراك", "الغ الاشتراك")):
        return "unsubscribe"
    if "subscribed" in words or words.intersection({"مشترك", "مشتركه"}):
        return "subscribed"
    if "subscribe" in words or words.intersection({"اشتراك", "اشترك", "اشتركي"}):
        return "subscribe"
    return ""


def subscription_label_conflicts(intent, label):
    """Prevent matching a button whose visible state contradicts the request."""
    if not intent:
        return False
    normalized = normalize_ui_text(label)
    words = set(normalized.split())
    is_unsubscribe = "unsubscribe" in normalized or "الغاء الاشتراك" in normalized
    is_subscribed = "subscribed" in words or words.intersection({"مشترك", "مشتركه"})
    is_subscribe = "subscribe" in words or words.intersection({"اشتراك", "اشترك", "اشتركي"})
    if intent == "subscribe":
        return is_unsubscribe or (is_subscribed and not is_subscribe)
    if intent == "unsubscribe":
        return not is_unsubscribe and (is_subscribe or is_subscribed)
    if intent == "subscribed":
        return not is_subscribed
    return False


def expand_ui_query(query):
    normalized = normalize_ui_text(query)
    if not normalized:
        return ()
    terms = [normalized]
    is_unsubscribe = any(tok in normalized for tok in ("unsubscribe", "الغاء الاشتراك", "الغي الاشتراك", "الغ الاشتراك"))
    for group in BILINGUAL_UI_ALIASES:
        norm_group = tuple(normalize_ui_text(alias) for alias in group)
        if is_unsubscribe and "subscribe" in norm_group and "unsubscribe" not in norm_group:
            continue
        matched = any(normalized == alias or (len(alias) >= 4 and alias in normalized) for alias in norm_group)
        if matched:
            for alias in norm_group:
                if alias not in terms:
                    terms.append(alias)
    return tuple(terms)


def score_control_match(name, terms, role_filter=None, control_type=""):
    lowered = normalize_ui_text(name)
    if not lowered:
        return 0.0
    best = 0.0
    for idx, term in enumerate(terms):
        if not term:
            continue
        penalty = 0.0 if idx == 0 else 2.0
        if lowered == term:
            score = 100.0 - penalty
        elif lowered.startswith(term):
            score = 84.0 - penalty
        elif term in lowered:
            score = 68.0 - penalty
        else:
            words = [w for w in term.split() if len(w) >= 2 and w not in _STOP_WORDS and w not in _ORDINALS]
            if not words:
                continue
            hits = sum(1 for w in words if w in lowered)
            if hits == 0:
                continue
            score = (hits / len(words)) * (62.0 if idx == 0 else 58.0)
        if score > best:
            best = score
    if best <= 0:
        return 0.0
    if role_filter and control_type in role_filter:
        best += 8.0
    return best


def match_candidates(target, candidates, *, min_score=58.0):
    """Return ('matched', element, score), ('ambiguous', best, tied), or ('miss', None, 0)."""
    if not target or not candidates:
        return "miss", None, 0.0
    norm_tokens = normalize_ui_text(target).split()
    intent = subscription_intent(target)
    ordinal = next((_ORDINALS[tok] for tok in norm_tokens if tok in _ORDINALS), None)
    role_filter = set()
    content_tokens = []
    for tok in norm_tokens:
        if tok in _ROLE_WORDS:
            role_filter.update(_ROLE_WORDS[tok])
        elif tok not in _ORDINALS and tok not in _STOP_WORDS:
            content_tokens.append(tok)
    query_for_aliases = " ".join(content_tokens) if content_tokens else target
    terms = expand_ui_query(query_for_aliases) or expand_ui_query(target)
    if not terms:
        return "miss", None, 0.0
    scored = []
    for el in candidates:
        if el.get("enabled") is False:
            continue
        name = clean_ui_label(el.get("name", ""))
        if not name:
            continue
        if subscription_label_conflicts(intent, name):
            continue
        score = score_control_match(name, terms, role_filter or None, str(el.get("type", "")))
        if score >= min_score:
            scored.append((score, el))
    if not scored:
        return "miss", None, 0.0
    best = max(s for s, _ in scored)
    if ordinal is not None:
        band = sorted(
            (el for s, el in scored if s >= best - 14.0),
            key=lambda c: (round(int(c.get("y", 0)) / 10), int(c.get("x", 0))),
        )
        if not band:
            return "miss", None, 0.0
        idx = len(band) - 1 if ordinal == -1 else ordinal - 1
        if 0 <= idx < len(band):
            return "matched", band[idx], best
        return "miss", None, 0.0
    tied = [el for s, el in scored if abs(s - best) <= 2.0]
    interactive_tied = [el for el in tied if str(el.get("type", "")) in (_BUTTON_ROLES | _TEXT_ROLES | {"ListItem", "TreeItem"})]
    pool = interactive_tied if interactive_tied else tied
    distinct = []
    for el in pool:
        cx, cy = int(el.get("x", 0)), int(el.get("y", 0))
        if not any(abs(cx - px) <= 18 and abs(cy - py) <= 18 for px, py in distinct):
            distinct.append((cx, cy))
    if len(distinct) > 1:
        return "ambiguous", pool, best
    chosen = max(pool, key=lambda c: (c.get("source") == "dom", -int(c.get("y", 0))))
    return "matched", chosen, best


@dataclass(frozen=True)
class ResolvedTarget:
    status: str  # matched | ambiguous | not_found
    via: str     # dom | uia | ocr | none
    element: dict | None = None
    x_norm: int = 0
    y_norm: int = 0
    score: float = 0.0
    candidates: tuple = ()


def resolve_target(target, observation, image=None, *, use_ocr=True):
    """Resolve a target description locally across DOM/UIA and fallback Windows OCR."""
    bounds = getattr(observation, "bounds", None)
    elements = list(getattr(observation, "elements", ()) or ())
    status, match, score = match_candidates(target, elements)
    if status == "matched" and match is not None and bounds and bounds.width > 1 and bounds.height > 1:
        xn = max(0, min(1000, round((match["x"] - bounds.left) * 1000 / max(1, bounds.width))))
        yn = max(0, min(1000, round((match["y"] - bounds.top) * 1000 / max(1, bounds.height))))
        via = str(match.get("source") or "uia")
        return ResolvedTarget("matched", via, match, xn, yn, score)
    if status == "ambiguous":
        return ResolvedTarget("ambiguous", "none", None, 0, 0, score, tuple(match[:4]))
    if use_ocr and image is not None and bounds and bounds.width > 1 and bounds.height > 1:
        ocr_items = ocr_elements(image, bounds, limit=35)
        o_status, o_match, o_score = match_candidates(target, ocr_items)
        if o_status == "matched" and o_match is not None:
            xn = max(0, min(1000, round((o_match["x"] - bounds.left) * 1000 / max(1, bounds.width))))
            yn = max(0, min(1000, round((o_match["y"] - bounds.top) * 1000 / max(1, bounds.height))))
            return ResolvedTarget("matched", "ocr", o_match, xn, yn, o_score)
        if o_status == "ambiguous":
            return ResolvedTarget("ambiguous", "ocr", None, 0, 0, o_score, tuple(o_match[:4]))
    return ResolvedTarget("not_found", "none")
