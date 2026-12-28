"""Small, consistent line icons rendered from local SVG assets."""
from pathlib import Path
from PySide6.QtCore import Qt, QByteArray
from PySide6.QtGui import QIcon, QPixmap, QPainter, QColor, QPen
from PySide6.QtSvg import QSvgRenderer
from ui.design import D

ASSETS = Path(__file__).parent / "assets"
_cache = {}
_brand_renderer = None
_brand_icon = None
_brand_menu_icon = None


def icon(name, color=None):
    color = color or D.secondary
    key = (name, color)
    if key not in _cache:
        source = (ASSETS / (name + ".svg")).read_text(encoding="utf-8")
        source = source.replace("currentColor", color)
        result = QIcon()
        for size in (16, 20, 24, 32, 48):
            pix = QPixmap(size, size)
            pix.fill(Qt.GlobalColor.transparent)
            painter = QPainter(pix)
            painter.setRenderHint(QPainter.RenderHint.Antialiasing)
            QSvgRenderer(QByteArray(source.encode("utf-8"))).render(painter)
            painter.end()
            result.addPixmap(pix)
        _cache[key] = result
    return _cache[key]


def brand_pixmap(size=32):
    """Render the supplied AeroPilot mark at a crisp square size."""
    global _brand_renderer
    if _brand_renderer is None:
        _brand_renderer = QSvgRenderer(str(ASSETS / "aeropilot-logo.svg"))
    pixmap = QPixmap(size, size)
    pixmap.fill(Qt.GlobalColor.transparent)
    painter = QPainter(pixmap)
    painter.setRenderHint(QPainter.RenderHint.Antialiasing)
    if _brand_renderer.isValid():
        _brand_renderer.render(painter)
    else:
        # The PNG ships alongside the SVG as a dependable fallback.
        painter.drawPixmap(0, 0, size, size, QPixmap(str(ASSETS / "aeropilot-logo.png")))
    painter.end()
    return pixmap


def brand_icon():
    """Multi-resolution application identity for Qt, the taskbar and tray."""
    global _brand_icon
    if _brand_icon is None:
        result = QIcon()
        for size in (16, 32, 48, 256):
            result.addPixmap(brand_pixmap(size))
        _brand_icon = result
    return _brand_icon


def brand_menu_icon():
    """A compact brand mark with a visible menu chevron."""
    global _brand_menu_icon
    if _brand_menu_icon is None:
        pixmap = QPixmap(44, 34)
        pixmap.fill(Qt.GlobalColor.transparent)
        painter = QPainter(pixmap)
        painter.setRenderHint(QPainter.RenderHint.Antialiasing)
        painter.drawPixmap(1, 4, 26, 26, brand_pixmap(26))
        painter.setPen(QPen(QColor(D.secondary), 1.7,
                            Qt.PenStyle.SolidLine, Qt.PenCapStyle.RoundCap,
                            Qt.PenJoinStyle.RoundJoin))
        painter.drawLine(33, 14, 37, 18)
        painter.drawLine(37, 18, 41, 14)
        painter.end()
        _brand_menu_icon = QIcon(pixmap)
    return _brand_menu_icon

