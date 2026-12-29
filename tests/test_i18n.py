import os

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from PySide6.QtCore import Qt
from PySide6.QtWidgets import (QAbstractButton, QApplication, QLabel, QLineEdit,
                               QPushButton, QWidget)

from ui import i18n


def test_arabic_translates_and_mirrors(monkeypatch):
    # install() patches Qt setters; put them back so other tests stay in English.
    for cls, name in ((QLabel, "setText"), (QAbstractButton, "setText"),
                      (QLineEdit, "setPlaceholderText"), (QWidget, "setToolTip"),
                      (QWidget, "setWindowTitle")):
        monkeypatch.setattr(cls, name, getattr(cls, name))
    monkeypatch.setattr(i18n, "_filter", None)
    app = QApplication.instance() or QApplication([])
    early = QLabel("Settings")
    i18n.install(app, "ar")
    button = QPushButton("Save settings")
    button.show()
    early.show()
    assert app.layoutDirection() == Qt.LayoutDirection.RightToLeft
    assert button.text() == i18n.AR["Save settings"]
    assert early.text() == i18n.AR["Settings"]
    button.setText("Unlisted text")
    assert button.text() == "Unlisted text"
    app.removeEventFilter(i18n._filter)
    app.setLayoutDirection(Qt.LayoutDirection.LeftToRight)
