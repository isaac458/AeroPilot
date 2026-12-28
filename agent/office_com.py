"""Direct Word and Excel control through Windows COM: no clicking, nothing to install.

The user is asked once per program before AeroPilot controls it, and again before
non-empty Excel cells are replaced. Saving never replaces an existing file.
"""
import json
import os
import re
import sys
from pathlib import Path

from agent import file_tools

# the second id of each is WPS Office
PROGRAMS = {"word": ("Word.Application", "KWPS.Application"),
            "excel": ("Excel.Application", "Ket.Application"),
            "powerpoint": ("PowerPoint.Application", "KWPP.Application"),
            "outlook": ("Outlook.Application",), "photoshop": ("Photoshop.Application",),
            "paint": ()}  # Paint has no interface: we draw the picture and open it there
_REFUSED = set()  # remembered until AeroPilot restarts


def _tool(name, description, properties, required):
    return {"name": name, "description": description,
            "inputSchema": {"type": "object", "properties": properties, "required": required}}


TEXT = {"type": "string"}
FLAG = {"type": "boolean"}
TOOLS = [
    _tool("word_write", "Add text at the end of the open Word document, or of a new one.",
          {"text": TEXT, "new_document": FLAG}, ["text"]),
    _tool("word_headings", "Turn the given lines of the open Word document into headings. Only those "
          "paragraphs change; the body text is left alone.",
          {"headings": {"type": "array", "items": TEXT, "description": "Exact text of each heading line"},
           "level": {"type": "integer", "description": "1 for main titles, 2 for section titles"},
           "size": {"type": "integer", "description": "Optional font size in points"}}, ["headings"]),
    _tool("word_read", "Read the text of the open Word document.", {}, []),
    _tool("excel_write", "Write rows of values or formulas into the active Excel sheet.",
          {"cell": {"type": "string", "description": "Top-left cell, such as A1"},
           "rows": {"type": "array", "items": {"type": "array", "items": TEXT}},
           "new_workbook": FLAG}, ["cell", "rows"]),
    _tool("excel_read", "Read a range of the active Excel sheet, or all used cells.",
          {"range": TEXT}, []),
    _tool("office_save", "Save the open Word or Excel file under a new name, on the desktop if "
          "the user asked for that, else in Documents\\AeroPilot.",
          {"program": {"type": "string", "enum": ["word", "excel", "powerpoint"]}, "name": TEXT,
           "folder": {"type": "string", "enum": ["desktop", "documents"]}},
          ["program", "name"]),
]
NUMBER = {"type": "integer"}
TOOLS += [
    _tool("word_format", "Format only the Word paragraphs that contain the given text, or all if "
          "all_paragraphs is true.",
          {"contains": TEXT, "all_paragraphs": FLAG, "bold": FLAG, "italic": FLAG, "size": NUMBER,
           "font": TEXT, "color": {"type": "string", "description": "#RRGGBB"},
           "align": {"type": "string", "enum": ["left", "center", "right", "justify"]}}, []),
    _tool("word_replace", "Replace text everywhere in the open Word document.",
          {"find": TEXT, "replace": TEXT}, ["find", "replace"]),
    _tool("word_table", "Add a table at the end of the Word document; the first row is the header.",
          {"rows": {"type": "array", "items": {"type": "array", "items": TEXT}}}, ["rows"]),
    _tool("excel_format", "Format a range of the active Excel sheet.",
          {"range": TEXT, "bold": FLAG, "size": NUMBER, "color": TEXT, "fill": TEXT,
           "number_format": TEXT, "autofit": FLAG}, ["range"]),
    _tool("excel_chart", "Add a chart of a range to the active Excel sheet.",
          {"range": TEXT, "kind": {"type": "string", "enum": ["column", "bar", "line", "pie"]},
           "title": TEXT}, ["range"]),
]
TOOLS += [
    _tool("powerpoint_add_slide", "Add a slide with a title and bullet lines.",
          {"title": TEXT, "bullets": {"type": "array", "items": TEXT}, "new_presentation": FLAG}, ["title"]),
    _tool("powerpoint_read", "Read the text of the open presentation.", {}, []),
    _tool("outlook_draft", "Open an email draft for the user to check and send. It is never sent.",
          {"to": TEXT, "subject": TEXT, "body": TEXT}, ["subject", "body"]),
    _tool("paint_draw", "Draw a picture from shapes and open it in Paint.",
          {"width": NUMBER, "height": NUMBER, "shapes": {"type": "array", "items": {
              "type": "object", "properties": {
                  "kind": {"type": "string", "enum": ["rect", "ellipse", "line", "text"]},
                  "x": NUMBER, "y": NUMBER, "w": NUMBER, "h": NUMBER, "color": TEXT, "text": TEXT},
              "required": ["kind", "x", "y"]}}}, ["shapes"]),
    _tool("photoshop_new", "Create a new Photoshop document.", {"width": NUMBER, "height": NUMBER},
          ["width", "height"]),
    _tool("photoshop_text", "Add a text layer to the open Photoshop document.",
          {"text": TEXT, "x": NUMBER, "y": NUMBER, "size": NUMBER}, ["text"]),
]
TOOLS.append(_tool(
    "word_delete", "Delete Word paragraphs: those containing 'contains', or everything before the "
    "first paragraph containing 'before'. Undo in Word brings them back.",
    {"contains": TEXT, "before": TEXT}, []))
TOOLS.append(_tool(
    "create_file", "Create a new empty or text file on the desktop or in Documents. Use this for "
    "'make a file'; no program needs to be opened. An existing file is never overwritten.",
    {"name": TEXT, "content": TEXT,
     "folder": {"type": "string", "enum": ["desktop", "documents"]}}, ["name", "folder"]))
TOOLS.append(_tool(
    "create_folder", "Create a new folder on the desktop or in Documents. Use this for 'make a "
    "folder'; never use the mouse or keyboard for that. An existing folder is left as it is.",
    {"name": TEXT, "folder": {"type": "string", "enum": ["desktop", "documents"]}},
    ["name", "folder"]))
TOOLS += file_tools.TOOLS
NAMES = {t["name"] for t in TOOLS}


def installed():
    """Which of the two programs this PC has."""
    if sys.platform != "win32":
        return []
    import winreg
    found = []
    for program, progids in PROGRAMS.items():
        for progid in progids:
            try:
                winreg.CloseKey(winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, progid))
                found.append(program)
                break
            except OSError:
                pass
    return found + ["paint"]


def tools():
    have = installed()
    return [t for t in TOOLS
            if t["name"] in {"create_file", "create_folder", *file_tools.NAMES} or (t["name"] == "office_save" and set(have) & {"word", "excel", "powerpoint"}) or t["name"].split("_")[0] in have]


def consent_file():
    return Path(os.environ.get("APPDATA") or Path.home()) / "AeroPilot" / "integrations.json"


def ask(message):
    """A topmost Yes/No box; No is the default button."""
    import ctypes
    return ctypes.windll.user32.MessageBoxW(0, message, "AeroPilot", 0x4 | 0x20 | 0x100 | 0x10000 | 0x40000) == 6


def allowed(program, message=None):
    path = consent_file()
    try:
        saved = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        saved = {}
    if program in saved:
        return bool(saved[program])
    if program in _REFUSED:
        return False
    name = program.title()
    if not ask(message or f"هل تسمح لـ AeroPilot بالتحكم المباشر في {name}؟\n"
               f"سيتمكن من قراءة الملف المفتوح والكتابة فيه وحفظه.\n\n"
               f"Allow AeroPilot to control {name} directly?\n"
               f"It can read, write and save the open file."):
        _REFUSED.add(program)
        return False
    saved[program] = True
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(saved), encoding="utf-8")
    return True


def application(program):
    import pythoncom
    import win32com.client
    pythoncom.CoInitialize()  # tasks run on worker threads
    app = None
    for start in (win32com.client.GetActiveObject, win32com.client.Dispatch):  # running one first
        for progid in PROGRAMS[program]:
            try:
                app = start(progid)
                break
            except pythoncom.com_error:
                pass
        if app is not None:
            break
    if app is None:
        raise OSError(f"{program} could not be started.")
    if program != "outlook":  # Outlook has no Visible property
        app.Visible = True
    return app


def word_write(args):
    app = application("word")
    new = args.get("new_document") or app.Documents.Count == 0
    doc = app.Documents.Add() if new else app.ActiveDocument
    text = str(args["text"]).replace("\r\n", "\n").replace("\n", "\r")
    end = doc.Content.End - 1
    if end > 0:
        text = "\r" + text
    doc.Range(end, end).InsertAfter(text)
    if re.search("[\u0600-\u06ff]", text):
        doc.Range(end, doc.Content.End).ParagraphFormat.ReadingOrder = 0  # right to left
    return f"Added {len(text)} characters to {doc.Name}."


def word_headings(args):
    app = application("word")
    if app.Documents.Count == 0:
        return "No document is open."
    wanted = {str(h).strip() for h in args["headings"] if str(h).strip()}
    level = 2 if str(args.get("level")) == "2" else 1
    size = min(max(int(args.get("size") or (18 if level == 1 else 16)), 8), 72)
    found = set()
    for paragraph in app.ActiveDocument.Paragraphs:
        area = paragraph.Range
        text = area.Text.strip()
        if text not in wanted:
            continue
        order = paragraph.Format.ReadingOrder
        area.Style = -1 - level  # wdStyleHeading1 is -2, wdStyleHeading2 is -3
        paragraph.Format.ReadingOrder = order  # the style must not undo right to left
        font = area.Font
        font.Size = font.SizeBi = size  # SizeBi is the size Arabic text uses
        font.Bold = font.BoldBi = True
        found.add(text)
    if not found:
        raise ValueError("No paragraph matches. Read the document and copy the lines exactly.")
    missing = wanted - found
    return f"Formatted {len(found)} headings." + (f" Not found: {sorted(missing)}" if missing else "")


def _color(value):
    """#RRGGBB to the BGR number Office uses."""
    if not re.fullmatch(r"#[0-9A-Fa-f]{6}", str(value)):
        raise ValueError("Give colors as #RRGGBB.")
    return int(value[5:7] + value[3:5] + value[1:3], 16)


def _document(app):
    if app.Documents.Count == 0:
        raise ValueError("No document is open.")
    return app.ActiveDocument


def word_format(args):
    doc = _document(application("word"))
    needle, count = str(args.get("contains") or ""), 0
    if not needle and not args.get("all_paragraphs"):
        raise ValueError("Give contains, or set all_paragraphs.")
    for paragraph in doc.Paragraphs:
        area = paragraph.Range
        if needle not in area.Text:
            continue
        font = area.Font
        if "bold" in args:
            font.Bold = font.BoldBi = bool(args["bold"])
        if "italic" in args:
            font.Italic = font.ItalicBi = bool(args["italic"])
        if args.get("size"):
            font.Size = font.SizeBi = min(max(int(args["size"]), 8), 72)
        if args.get("font"):
            font.Name = font.NameBi = str(args["font"])
        if args.get("color"):
            font.Color = _color(args["color"])
        if args.get("align"):
            paragraph.Format.Alignment = {"left": 0, "center": 1, "right": 2, "justify": 3}[args["align"]]
        count += 1
    return f"Formatted {count} paragraphs."


def word_delete(args):
    doc = _document(application("word"))
    before, needle = str(args.get("before") or ""), str(args.get("contains") or "")
    if bool(before) == bool(needle):
        raise ValueError("Give exactly one of contains or before.")
    if before:
        for paragraph in doc.Paragraphs:
            if before in paragraph.Range.Text:
                if paragraph.Range.Start:
                    doc.Range(0, paragraph.Range.Start).Delete()
                return "Deleted the text before it."
        return "Text not found."
    found = [p.Range for p in doc.Paragraphs if needle in p.Range.Text]
    for area in reversed(found):  # from the end, so earlier positions stay valid
        area.Delete()
    return f"Deleted {len(found)} paragraphs."


def word_replace(args):
    doc = _document(application("word"))
    find, new = str(args["find"]), str(args["replace"])
    if not find or len(find) > 255 or len(new) > 255:
        raise ValueError("find and replace must be 1-255 characters.")
    done = doc.Content.Find.Execute(find, False, False, False, False, False, True, 0, False, new, 2)
    return "Replaced." if done else "Text not found."


def word_table(args):
    rows = [list(map(str, row)) for row in args["rows"]]
    width = max((len(row) for row in rows), default=0)
    if not width or len(rows) * width > 500:
        raise ValueError("Give between 1 and 500 cells.")
    doc = _document(application("word"))
    doc.Content.InsertParagraphAfter()
    end = doc.Content.End - 1
    table = doc.Tables.Add(doc.Range(end, end), len(rows), width)
    table.Borders.Enable = True
    if any(re.search("[\u0600-\u06ff]", v) for row in rows for v in row):
        table.TableDirection = 0  # right to left
    for r, row in enumerate(rows, 1):
        for c, value in enumerate(row, 1):
            table.Cell(r, c).Range.Text = value
    table.Rows(1).Range.Font.Bold = table.Rows(1).Range.Font.BoldBi = True
    return f"Added a {len(rows)} by {width} table."


def excel_format(args):
    sheet = _sheet(application("excel"))
    area = sheet.Range(str(args["range"]))
    if "bold" in args:
        area.Font.Bold = bool(args["bold"])
    if args.get("size"):
        area.Font.Size = min(max(int(args["size"]), 8), 72)
    if args.get("color"):
        area.Font.Color = _color(args["color"])
    if args.get("fill"):
        area.Interior.Color = _color(args["fill"])
    if args.get("number_format"):
        area.NumberFormat = str(args["number_format"])
    if args.get("autofit"):
        area.Columns.AutoFit()
    return f"Formatted {args['range']}."


def excel_chart(args):
    sheet = _sheet(application("excel"))
    area = sheet.Range(str(args["range"]))
    kind = {"column": 51, "bar": 57, "line": 4, "pie": 5}[args.get("kind") or "column"]
    chart = sheet.ChartObjects().Add(area.Left + area.Width + 20, area.Top, 420, 260).Chart
    chart.SetSourceData(area)
    chart.ChartType = kind
    if args.get("title"):
        chart.HasTitle = True
        chart.ChartTitle.Text = str(args["title"])
    return "Chart added."


def word_read(args):
    app = application("word")
    if app.Documents.Count == 0:
        return "No document is open."
    return app.ActiveDocument.Content.Text.replace("\r", "\n")[:8000]


def _sheet(app, new=False):
    if new or app.Workbooks.Count == 0:
        app.Workbooks.Add()
    return app.ActiveSheet


def excel_write(args):
    rows = [list(map(str, row)) for row in args["rows"]]
    width = max((len(row) for row in rows), default=0)
    if not width or len(rows) * width > 5000:
        raise ValueError("Give between 1 and 5000 cells.")
    for value in (v for row in rows for v in row):
        # Screen text reaches the model, so formulas that leave the sheet are refused.
        if value[:1] in "=+-@" and re.search(r"\||WEBSERVICE|HYPERLINK|IMPORT|\bRTD\b|\bCALL\b", value, re.I):
            raise ValueError("That formula can reach outside the workbook and is not allowed.")
    app = application("excel")
    sheet = _sheet(app, args.get("new_workbook"))
    start = sheet.Range(str(args["cell"])).Cells(1, 1)
    target = sheet.Range(start, sheet.Cells(start.Row + len(rows) - 1, start.Column + width - 1))
    if app.WorksheetFunction.CountA(target) and not ask(
            f"سيتم استبدال محتوى خلايا في {target.Address}. متابعة؟\n"
            f"Replace what is already in {target.Address}?"):
        raise PermissionError("The user did not allow replacing those cells.")
    target.Formula = tuple(tuple(row + [""] * (width - len(row))) for row in rows)
    return f"Wrote {len(rows)} rows to {target.Address} of {sheet.Name}."


def excel_read(args):
    app = application("excel")
    if app.Workbooks.Count == 0:
        return "No workbook is open."
    sheet = app.ActiveSheet
    area = sheet.Range(str(args["range"])) if args.get("range") else sheet.UsedRange
    return f"{area.Address}: {json.dumps(area.Value, ensure_ascii=False, default=str)[:8000]}"


def powerpoint_add_slide(args):
    app = application("powerpoint")
    new = args.get("new_presentation") or app.Presentations.Count == 0
    deck = app.Presentations.Add() if new else app.ActivePresentation
    slide = deck.Slides.Add(deck.Slides.Count + 1, 2)  # title and text
    slide.Shapes(1).TextFrame.TextRange.Text = str(args["title"])
    slide.Shapes(2).TextFrame.TextRange.Text = "\r".join(map(str, args.get("bullets") or []))
    return f"Added slide {slide.SlideIndex}."


def powerpoint_read(args):
    app = application("powerpoint")
    if app.Presentations.Count == 0:
        return "No presentation is open."
    lines = [f"{slide.SlideIndex}: {shape.TextFrame.TextRange.Text}"
             for slide in app.ActivePresentation.Slides for shape in slide.Shapes if shape.HasTextFrame]
    return "\n".join(lines)[:8000]


def outlook_draft(args):
    mail = application("outlook").CreateItem(0)
    mail.To, mail.Subject, mail.Body = (str(args.get(k) or "") for k in ("to", "subject", "body"))
    mail.Display()
    return "The draft is open. The user sends it."


def render(args, path):
    from PySide6.QtCore import Qt
    from PySide6.QtGui import QColor, QImage, QPainter, QPen
    width, height = (min(max(int(args.get(k) or d), 50), 4000) for k, d in (("width", 800), ("height", 600)))
    image = QImage(width, height, QImage.Format.Format_RGB32)
    image.fill(QColor("white"))
    painter = QPainter(image)
    try:
        for shape in args["shapes"][:500]:
            x, y, w, h = (int(shape.get(k) or 0) for k in "xywh")
            color = QColor(str(shape.get("color") or "#000000"))
            painter.setPen(QPen(color, 3))
            painter.setBrush(Qt.BrushStyle.NoBrush)
            if shape["kind"] in ("rect", "ellipse"):
                painter.setBrush(color)
                (painter.drawRect if shape["kind"] == "rect" else painter.drawEllipse)(x, y, w, h)
            elif shape["kind"] == "line":
                painter.drawLine(x, y, x + w, y + h)
            else:
                font = painter.font()
                font.setPixelSize(min(max(h or 24, 8), 300))
                painter.setFont(font)
                painter.drawText(x, y, str(shape.get("text", "")))
    finally:
        painter.end()
    if not image.save(str(path)):
        raise OSError("The picture was not written.")


def paint_draw(args):
    import subprocess
    import time
    folder = Path.home() / "Pictures" / "AeroPilot"
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / f"drawing {time.strftime('%Y%m%d-%H%M%S')}.png"
    render(args, path)
    subprocess.Popen(["mspaint.exe", str(path)])
    return f"Saved and opened: {path}"


def photoshop_new(args):
    app = application("photoshop")
    app.Preferences.RulerUnits = 1  # pixels
    app.Documents.Add(int(args["width"]), int(args["height"]), 72)
    return "New document created."


def photoshop_text(args):
    app = application("photoshop")
    if app.Documents.Count == 0:
        return "No document is open."
    layer = app.ActiveDocument.ArtLayers.Add()
    layer.Kind = 2  # text
    item = layer.TextItem
    item.Contents = str(args["text"])
    item.Position = (int(args.get("x") or 50), int(args.get("y") or 100))
    item.Size = int(args.get("size") or 48)
    return "Text layer added."


def desktop_folder():
    """The real desktop: OneDrive often moves it away from the home folder."""
    try:
        import winreg
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion"
                            r"\Explorer\User Shell Folders") as key:
            return Path(os.path.expandvars(winreg.QueryValueEx(key, "Desktop")[0]))
    except (ImportError, OSError):
        return Path.home() / "Desktop"


def create_file(args):
    name = re.sub(r'[<>:"/\\|?*\x00-\x1f]', " ", str(args["name"])).strip(" .")[:80]
    if not name:
        raise ValueError("Give a file name.")
    stem, extension = os.path.splitext(name)
    if extension.lower() not in (".txt", ".md", ".csv"):  # never a file that can run
        stem, extension = name, ".txt"
    folder = (desktop_folder() if args.get("folder") == "desktop"
              else Path.home() / "Documents" / "AeroPilot")
    folder.mkdir(parents=True, exist_ok=True)
    path, number = folder / (stem + extension), 1
    while path.exists():
        number += 1
        path = folder / f"{stem} {number}{extension}"
    with open(path, "x", encoding="utf-8") as file:
        file.write(str(args.get("content") or ""))
    return f"Created: {path}"


def create_folder(args):
    name = re.sub(r'[<>:"/\\|?*\x00-\x1f]', " ", str(args["name"])).strip(" .")[:80]
    if not name:
        raise ValueError("Give a folder name.")
    base = (desktop_folder() if args.get("folder") == "desktop"
            else Path.home() / "Documents" / "AeroPilot")
    path = base / name
    if path.is_dir():
        return f"The folder already exists: {path}"
    path.mkdir(parents=True)
    return f"Created: {path}"


def office_save(args):
    program = str(args["program"])
    name = re.sub(r'[<>:"/\\|?*\x00-\x1f]', " ", str(args["name"])).strip(" .")[:80]
    if not name:
        raise ValueError("Give a file name.")
    extension, file_format, many, one = {
        "word": (".docx", 16, "Documents", "ActiveDocument"),
        "excel": (".xlsx", 51, "Workbooks", "ActiveWorkbook"),
        "powerpoint": (".pptx", 24, "Presentations", "ActivePresentation")}[program]
    if name.lower().endswith(extension):
        name = name[:-len(extension)]
    app = application(program)
    files = getattr(app, many)
    if files.Count == 0:
        return "Nothing is open to save."
    folder = (desktop_folder() if args.get("folder") == "desktop"
              else Path.home() / "Documents" / "AeroPilot")
    path = folder / (name + extension)
    number = 1
    while path.exists():
        number += 1
        path = path.with_name(f"{name} {number}{extension}")
    path.parent.mkdir(parents=True, exist_ok=True)
    current = getattr(app, one)
    current.SaveAs(str(path), file_format)
    if not path.exists():
        raise OSError("The file was not written.")
    return f"Saved: {path}"


HANDLERS = {"word_write": word_write, "word_read": word_read, "word_format": word_format, "word_replace": word_replace, "word_delete": word_delete,
            "word_table": word_table, "excel_format": excel_format, "excel_chart": excel_chart, "word_headings": word_headings, "excel_write": excel_write,
            "excel_read": excel_read, "powerpoint_add_slide": powerpoint_add_slide,
            "powerpoint_read": powerpoint_read, "outlook_draft": outlook_draft, "paint_draw": paint_draw,
            "photoshop_new": photoshop_new, "photoshop_text": photoshop_text, "office_save": office_save,
            "create_file": create_file, "create_folder": create_folder, **file_tools.HANDLERS}


def call(name, args):
    """An MCP-shaped result, so the task loop treats these like any other tool."""
    try:
        if name in {"create_file", "create_folder", *file_tools.NAMES}:
            return {"isError": False, "content": [{"type": "text", "text": HANDLERS[name](args)}]}
        program = str(args.get("program")) if name == "office_save" else name.split("_")[0]
        if program not in PROGRAMS:
            raise ValueError("Unknown program.")
        if not allowed(program):
            raise PermissionError("The user refused direct control; use the screen tools instead.")
        text, failed = HANDLERS[name](args), False
    except Exception as exc:
        text, failed = f"{type(exc).__name__}: {exc}", True
    return {"isError": failed, "content": [{"type": "text", "text": text}]}
