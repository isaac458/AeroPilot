"""Render the real workspace widget with neutral, local-only sample state."""
import os
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from pathlib import Path
from PySide6.QtWidgets import QApplication
from PySide6.QtGui import QFontDatabase
from app.settings import Settings, SessionCredentials
from ui.main_window import MainWindow
from ui.theme import stylesheet


class SampleWorkspace(MainWindow):
    def refresh_windows(self):
        self.target.clear()
        self.target.addItem("Select a window or Desktop", None)
        self.target.addItem("Desktop · all displays", 0)
        self.target.setCurrentIndex(1)

    def register_stop_hotkey(self):
        pass

    def discover_local_models(self):
        pass


if __name__ == "__main__":
    app = QApplication([])
    for font in ("segoeui.ttf", "segoeuib.ttf", "segoeuisl.ttf"):
        path = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts" / font
        if path.exists():
            QFontDatabase.addApplicationFont(str(path))
    app.setStyle("Fusion")
    settings = Settings(compact_on_start=False, reduced_motion=True)
    app.setStyleSheet(stylesheet(settings))
    window = SampleWorkspace(settings, SessionCredentials(), app)
    window.resize(1040, 680)
    window.show()
    app.processEvents()
    destination = Path(__file__).resolve().parent.parent / "docs" / "images" / "workspace.png"
    destination.parent.mkdir(parents=True, exist_ok=True)
    if not window.grab().save(str(destination)):
        raise RuntimeError("Could not save workspace image")
    window.quitting = True
    window.close()
