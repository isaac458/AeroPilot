"""Zero-dependency Office document generators (.docx and .xlsx) using stdlib zipfile + XML.

Allows AeroPilot to produce complete, formatted multi-section Word research documents
(including proper Arabic RTL layout) and multi-row Excel spreadsheets with formulas in
milliseconds—instead of fragile character-by-character typing that stops after a title.
"""
import os
from pathlib import Path
import re
from xml.sax.saxutils import escape as xml_escape
import zipfile

_ARABIC_RE = re.compile(r"[\u0600-\u06FF\u0750-\u077F\u08A0-\u08FF]")
_INVALID_FILENAME_CHARS = re.compile(r'[<>:"/\\|?*\x00-\x1f]')


def default_documents_dir():
    home = Path.home()
    docs = home / "Documents" / "AeroPilot"
    return docs


def _safe_filename(raw_title, ext):
    cleaned = _INVALID_FILENAME_CHARS.sub(" ", str(raw_title or "")).strip(" .")
    cleaned = re.sub(r"\s+", "_", cleaned)[:80]
    if not cleaned:
        cleaned = "AeroPilot_Document"
    if not cleaned.lower().endswith(ext.lower()):
        cleaned += ext
    return cleaned


def _is_rtl_text(text):
    return bool(_ARABIC_RE.search(str(text or "")))


def _col_letter(index_zero_based):
    """Convert 0-based column index to Excel column letters (0->A, 25->Z, 26->AA)."""
    n = int(index_zero_based) + 1
    out = []
    while n > 0:
        n, rem = divmod(n - 1, 26)
        out.append(chr(65 + rem))
    return "".join(reversed(out))


def _docx_paragraph(text, *, style="", bold=False, rtl=False):
    esc = xml_escape(str(text or ""))
    ppr = []
    if style:
        ppr.append(f'<w:pStyle w:val="{xml_escape(style)}"/>')
    if rtl:
        ppr.append('<w:bidi/><w:jc w:val="right"/>')
    ppr_xml = f"<w:pPr>{''.join(ppr)}</w:pPr>" if ppr else ""
    rpr = []
    if bold:
        rpr.append("<w:b/><w:bCs/>")
    if rtl:
        rpr.append("<w:rtl/>")
    rpr_xml = f"<w:rPr>{''.join(rpr)}</w:rPr>" if rpr else ""
    return f'<w:p>{ppr_xml}<w:r>{rpr_xml}<w:t xml:space="preserve">{esc}</w:t></w:r></w:p>'


def create_word_document(title, sections=None, *, body_text="", output_dir=None, filename=""):
    """Create a valid formatted .docx file with RTL Arabic support.

    ``sections`` is an optional list of dicts: ``{"heading": str, "body": str}`` or
    strings. ``body_text`` supports plain markdown headings (``#``, ``##``) and bullets.
    """
    title_str = str(title or "").strip() or "Document"
    rtl_doc = _is_rtl_text(title_str) or _is_rtl_text(body_text)
    paragraphs = [_docx_paragraph(title_str, style="Heading1", bold=True, rtl=rtl_doc)]

    for sec in (sections or ()):
        if isinstance(sec, dict):
            heading = str(sec.get("heading", "")).strip()
            content = str(sec.get("body", "")).strip()
            if heading:
                paragraphs.append(_docx_paragraph(heading, style="Heading2", bold=True,
                                                  rtl=_is_rtl_text(heading) or rtl_doc))
            for line in content.splitlines():
                txt = line.strip()
                if not txt:
                    continue
                if txt.startswith(("- ", "* ", "• ")):
                    txt = "• " + txt[2:].strip()
                paragraphs.append(_docx_paragraph(txt, rtl=_is_rtl_text(txt) or rtl_doc))
        elif isinstance(sec, str) and sec.strip():
            txt = sec.strip()
            paragraphs.append(_docx_paragraph(txt, rtl=_is_rtl_text(txt) or rtl_doc))

    if body_text and str(body_text).strip():
        for raw_line in str(body_text).splitlines():
            line = raw_line.strip()
            if not line:
                continue
            if line.startswith("## "):
                txt = line[3:].strip()
                paragraphs.append(_docx_paragraph(txt, style="Heading2", bold=True,
                                                  rtl=_is_rtl_text(txt) or rtl_doc))
            elif line.startswith("# "):
                txt = line[2:].strip()
                paragraphs.append(_docx_paragraph(txt, style="Heading1", bold=True,
                                                  rtl=_is_rtl_text(txt) or rtl_doc))
            elif line.startswith(("- ", "* ")):
                txt = "• " + line[2:].strip()
                paragraphs.append(_docx_paragraph(txt, rtl=_is_rtl_text(txt) or rtl_doc))
            else:
                paragraphs.append(_docx_paragraph(line, rtl=_is_rtl_text(line) or rtl_doc))

    target_dir = Path(output_dir) if output_dir else default_documents_dir()
    target_dir.mkdir(parents=True, exist_ok=True)
    out_path = target_dir / _safe_filename(filename or title_str, ".docx")

    content_types = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
        '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
        '<Default Extension="xml" ContentType="application/xml"/>'
        '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>'
        '<Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>'
        '</Types>'
    )
    rels = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>'
        '</Relationships>'
    )
    doc_rels = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>'
        '</Relationships>'
    )
    styles = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
        '<w:docDefaults><w:rPrDefault><w:rPr>'
        '<w:rFonts w:ascii="Calibri" w:hAnsi="Calibri" w:cs="Arial"/>'
        '<w:sz w:val="24"/><w:szCs w:val="24"/>'
        '</w:rPr></w:rPrDefault></w:docDefaults>'
        '<w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/></w:style>'
        '<w:style w:type="paragraph" w:styleId="Heading1"><w:name w:val="heading 1"/>'
        '<w:rPr><w:b/><w:bCs/><w:sz w:val="36"/><w:szCs w:val="36"/><w:color w:val="1F4E79"/></w:rPr></w:style>'
        '<w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="heading 2"/>'
        '<w:rPr><w:b/><w:bCs/><w:sz w:val="28"/><w:szCs w:val="28"/><w:color w:val="2E75B6"/></w:rPr></w:style>'
        '</w:styles>'
    )
    document_xml = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
        '<w:body>'
        + "".join(paragraphs)
        + '<w:sectPr><w:pgSz w:w="11906" w:h="16838"/>'
          '<w:pgMar w:top="1134" w:right="1134" w:bottom="1134" w:left="1134"/></w:sectPr>'
        '</w:body></w:document>'
    )

    with zipfile.ZipFile(out_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        zf.writestr("[Content_Types].xml", content_types)
        zf.writestr("_rels/.rels", rels)
        zf.writestr("word/_rels/document.xml.rels", doc_rels)
        zf.writestr("word/styles.xml", styles)
        zf.writestr("word/document.xml", document_xml)
    return out_path


def _xlsx_cell(ref, value, *, bold=False):
    style_attr = ' s="1"' if bold else ""
    if value is None:
        return f'<c r="{ref}"{style_attr}/>'
    if isinstance(value, bool):
        return f'<c r="{ref}" t="b"{style_attr}><v>{1 if value else 0}</v></c>'
    if isinstance(value, (int, float)):
        return f'<c r="{ref}"{style_attr}><v>{value}</v></c>'
    text = str(value)
    if text.startswith("=") and len(text) > 1:
        return f'<c r="{ref}"{style_attr}><f>{xml_escape(text[1:])}</f></c>'
    return f'<c r="{ref}" t="inlineStr"{style_attr}><is><t xml:space="preserve">{xml_escape(text)}</t></is></c>'


def create_excel_workbook(title, headers, rows, *, sheet_name="Sheet1", output_dir=None, filename=""):
    """Create a valid .xlsx workbook with styled bold headers, numbers, and formulas."""
    target_dir = Path(output_dir) if output_dir else default_documents_dir()
    target_dir.mkdir(parents=True, exist_ok=True)
    out_path = target_dir / _safe_filename(filename or title, ".xlsx")
    safe_sheet = re.sub(r"[:\\/?*\[\]]", " ", str(sheet_name or "Sheet1")).strip()[:31] or "Sheet1"

    sheet_rows = []
    row_num = 1
    if headers:
        cells = "".join(_xlsx_cell(f"{_col_letter(c)}{row_num}", h, bold=True) for c, h in enumerate(headers))
        sheet_rows.append(f'<row r="{row_num}">{cells}</row>')
        row_num += 1
    for row in (rows or ()):
        cells = "".join(_xlsx_cell(f"{_col_letter(c)}{row_num}", val) for c, val in enumerate(row))
        sheet_rows.append(f'<row r="{row_num}">{cells}</row>')
        row_num += 1

    rtl_sheet = any(_is_rtl_text(h) for h in (headers or ())) or _is_rtl_text(title)
    view_attr = ' rightToLeft="1"' if rtl_sheet else ""

    content_types = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
        '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
        '<Default Extension="xml" ContentType="application/xml"/>'
        '<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>'
        '<Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>'
        '<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>'
        '</Types>'
    )
    rels = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>'
        '</Relationships>'
    )
    wb_rels = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>'
        '<Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>'
        '</Relationships>'
    )
    workbook = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" '
        'xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">'
        f'<sheets><sheet name="{xml_escape(safe_sheet)}" sheetId="1" r:id="rId1"/></sheets>'
        '</workbook>'
    )
    styles = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">'
        '<fonts count="2">'
        '<font><sz val="11"/><name val="Calibri"/></font>'
        '<font><b/><sz val="11"/><color rgb="FFFFFFFF"/><name val="Calibri"/></font>'
        '</fonts>'
        '<fills count="3">'
        '<fill><patternFill patternType="none"/></fill>'
        '<fill><patternFill patternType="gray125"/></fill>'
        '<fill><patternFill patternType="solid"><fgColor rgb="FF1F4E79"/></patternFill></fill>'
        '</fills>'
        '<borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>'
        '<cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>'
        '<cellXfs count="2">'
        '<xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>'
        '<xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/>'
        '</cellXfs>'
        '</styleSheet>'
    )
    sheet_xml = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">'
        f'<sheetViews><sheetView workbookViewId="0"{view_attr}/></sheetViews>'
        f'<sheetData>{"".join(sheet_rows)}</sheetData>'
        '</worksheet>'
    )

    with zipfile.ZipFile(out_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        zf.writestr("[Content_Types].xml", content_types)
        zf.writestr("_rels/.rels", rels)
        zf.writestr("xl/_rels/workbook.xml.rels", wb_rels)
        zf.writestr("xl/workbook.xml", workbook)
        zf.writestr("xl/styles.xml", styles)
        zf.writestr("xl/worksheets/sheet1.xml", sheet_xml)
    return out_path


def open_office_file(path):
    """Open a generated Office file with the OS default handler (Word/Excel/WPS)."""
    startfile = getattr(os, "startfile", None)
    if startfile is None:
        raise RuntimeError("Opening files is only supported on Windows.")
    startfile(str(path))
