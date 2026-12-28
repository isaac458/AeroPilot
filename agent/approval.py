"""Which tool calls need the user's yes first: delete, buy, send, subscribe, install.

The model is asked to declare the risk, and the words of the call are checked as well,
so a missing declaration alone does not let an action through. It reads descriptions,
not the screen: it lowers the risk of a wrong action but is not a security boundary.
"""
import json
import re

from agent import lang

LABELS = {"delete": "حذف", "purchase": "شراء أو دفع", "send": "إرسال أو نشر",
          "subscribe": "اشتراك", "install": "تثبيت",
          "command": "تنفيذ أمر في الطرفية",
          "power": "إطفاء أو إعادة تشغيل أو تسجيل خروج"}
LABELS_EN = {"delete": "Delete", "purchase": "Buy or pay", "send": "Send or publish",
             "subscribe": "Subscribe", "install": "Install",
             "command": "Run a terminal command",
             "power": "Shut down, restart or sign out"}
# An Arabic word start with common prefixes, and an end that allows object pronouns (احذفها).
_AR = r"(?<![\u0621-\u064a])(?:و|ف|ب|ل|ه|ح|ر[اح])?(?:ال)?"
_END = r"(?:ها|هم|ه|لي|ني)?(?![\u0621-\u064a])"


def _words(latin, arabic, unspaced):
    """Whole words for spaced scripts, Arabic with dialect forms, substrings for CJK."""
    return rf"\b(?:{latin})\b|{_AR}(?:{arabic}){_END}|(?:{unspaced})"


WORDS = {
    "delete": _words(
        "delete|remove|trash|uninstall|erase|discard|supprimer?|supprimez|effacer?|eliminar|elimina|"
        "borrar|borra|löschen|lösche|excluir|cancella|sil|hapus|удалить|удали",
        "[اأإ]?حذف|امسح|مسح|امحي|فسخ|نحي|شيل|[إا]زال[ةه]", "删除|刪除|削除|삭제"),
    "purchase": _words(
        "buy|purchase|pay|checkout|check out|place (?:the )?order|order now|acheter|achète|payer|"
        "comprar|compra|pagar|kaufen|bezahlen|acquista|satın al|bayar|купить|оплатить",
        "شراء|[اأإ]?شتري?|[اأإ]?دفع|[اأإ]شري", "购买|購買|支付|購入|구매|결제"),
    "send": _words(
        "send|publish|post|reply|tweet|envoyer|envoie|publier|enviar|envía|envia|publicar|senden|"
        "veröffentlichen|invia|gönder|kirim|отправить|отправь",
        "[اأإ]رسال|[اأإ]?رسل|نشر|انشر|[اأإ]?بعت|[اأإ]?بعث|دز", "发送|發送|送信|보내기"),
    "subscribe": _words(
        "subscribe|free trial|s'abonner|abonner|suscribirse|suscribir|abonnieren|abone ol|подписаться",
        "[اأإ]شتراك|[اأإ]?شترك", "订阅|訂閱|구독"),
    "install": _words(
        "install|installer|setup|instalar|installieren|installare|установить",
        "تثبيت|ثبت|تنصيب|نصب|سطب", "安装|安裝|インストール|설치"),
}
WORDS = {kind: re.compile(pattern, re.IGNORECASE) for kind, pattern in WORDS.items()}
CLICKS = {"Click", "browser_click", "modifier_click"}
TYPING = {"Type", "browser_type", "browser_fill_form"}


TERMINALS = {"powershell.exe", "pwsh.exe", "cmd.exe", "windowsterminal.exe", "conhost.exe",
             "openconsole.exe", "wsl.exe", "bash.exe", "mintty.exe"}
_SHELL_LINE = re.compile(r"^\s*(?:powershell|pwsh|cmd)(?:\.exe)?\s+\S", re.IGNORECASE)


def terminal_command(name, args, window, typed=""):
    """(command this call would run or None, text left waiting at the prompt).

    Decided by the program in front ("name.exe: title"), not by what the model says.
    A shell line with arguments typed elsewhere, such as the Run box, counts too.
    """
    if name not in ("Type", "Shortcut"):
        return None, typed
    terminal = window.split(":", 1)[0].strip().lower() in TERMINALS
    if name == "Type":
        text = str(args.get("text", ""))
        line = text if str(args.get("clear", "")).lower() == "true" else typed + text
        if not (terminal or _SHELL_LINE.search(line)):
            return None, ""
        runs = str(args.get("press_enter", "")).lower() == "true" or "\n" in text or "\r" in text
        return (line, "") if runs else (None, line)
    keys = str(args.get("shortcut", "")).lower()
    if re.search(r"\b(?:enter|return)\b", keys) and (terminal or typed):
        return typed or "Enter", ""
    return None, typed


_PC = r"\s+(?:the\s+|this\s+|my\s+)?(?:ال)?(?:pc|computer|laptop|جهاز|كمبيوتر|حاسوب|لابتوب)"
ASKED = {
    "shutdown": r"shut ?down|power off|éteins|éteindre|apagar?|herunterfahren|выключ|关机|(?:turn off|[اأإ]?طف[يئ])" + _PC + r"|[إا]طفاء|[إا]يقاف التشغيل",
    "restart": r"restart|reboot|redémarr|reinicia|neu ?start|перезагруз|重启|ريستارت|(?:[إا]عاد[ةه]|[أا]عد) ?تشغيل",
    "sign_out": r"sign ?out|déconnect|cerrar sesión|abmelden|выйти|注销|log ?(?:off|out)|تسجيل (?:ال)?خروج",
}


def power_unasked(name, args, request):
    """A shutdown, restart or sign-out that the user's own words did not ask for."""
    words = ASKED.get(str(args.get("action", ""))) if name == "power" else None
    return bool(words) and not re.search(words, request, re.IGNORECASE)


def risk(name, args, intent, declared=""):
    """The sensitive kind of this call, or None."""
    if declared in LABELS:
        return declared
    if name in ("word_delete", "delete_item") or (name == "word_replace" and not args.get("replace")):
        return "delete"
    keys = json.dumps(args, ensure_ascii=False).lower() if name in ("Shortcut", "browser_press_key") else ""
    if re.search(r"\bdel(?:ete)?\b", keys):
        return "delete"
    if re.search(r"ctrl\W{0,4}enter", keys):
        return "send"
    if name in CLICKS:
        text = f"{intent} {args.get('element', '')}"
    elif keys and "enter" in keys:
        text = intent
    elif name in TYPING and (args.get("press_enter") or args.get("submit")):
        text = intent  # not the typed text: writing the word "send" sends nothing
    elif name == "App":
        text = str(args.get("name", ""))
    else:
        return None
    return next((kind for kind, words in WORDS.items() if words.search(text)), None)


def summary(kind, name, args, intent, window, request=""):
    """One fact per line, so the approval card can give each its own direction."""
    said = request if any(c.isalpha() for c in request) else intent
    label = lang.tr(LABELS_EN[kind], LABELS[kind], said)
    title = f"{lang.tr('Sensitive action', 'فعل حساس', said)}: {label}"
    where = lang.tr("Window", "النافذة", said)
    if kind == "command":  # the user must see what will run, both ends of it
        line = str(args.get("text", ""))
        if len(line) > 200:
            line = f"{line[:130]} … {line[-60:]}"
        return f"{title}\n{line}\n{where}: {window[:40]}"[:300]
    detail = json.dumps(args, ensure_ascii=False, default=str)[:120]
    warning = ""
    if kind == "delete" and not WORDS["delete"].search(request):
        warning = lang.tr("Warning: you did not ask to delete",
                          "تحذير: أمرك ما طلب الحذف", said) + "\n"
    unknown = lang.tr("unknown", "غير معروفة", said)
    return (f"{warning}{title}\n{intent[:100]}\n"
            f"{where}: {window[:60] or unknown}\n{name} {detail}")[:300]
