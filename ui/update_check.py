"""Background update checks and an explicit link to the release page."""
import os
import sys
import threading
from urllib.error import URLError

from PySide6.QtCore import QObject, QUrl, Signal, Slot
from PySide6.QtGui import QDesktopServices
from PySide6.QtWidgets import QApplication, QMessageBox

from app.settings import SETTINGS_PATH
from app.updater import download
from app.updates import claim_daily_check, find_update
from ui.i18n import tr
from app.version import RELEASE_REPOSITORY


class UpdateChecker(QObject):
    finished = Signal(object, bool)
    downloaded = Signal(object, str)

    def __init__(self, parent=None):
        super().__init__(parent)
        self.busy = False
        self.finished.connect(self._show_release)
        self.downloaded.connect(self._install)
        self.progress = None

    def check(self, manual=False):
        if self.busy or not RELEASE_REPOSITORY:
            return False
        if not manual and not claim_daily_check(SETTINGS_PATH.parent / "update-check.json"):
            return False
        self.busy = True

        def work():
            try:
                result = ("ok", find_update())
            except (OSError, ValueError, URLError):
                result = ("offline", None)
            self.finished.emit(result, manual)

        threading.Thread(target=work, daemon=True).start()
        return True

    @Slot(object, bool)
    def _show_release(self, result, manual):
        self.busy = False
        status, release = result
        if status != "ok" or release is None:
            return
        box = QMessageBox(QApplication.activeWindow())
        box.setWindowTitle("AeroPilot update available")
        box.setText(tr("AeroPilot {} is available.").format(release.version))
        open_button = box.addButton("Open release page", QMessageBox.ButtonRole.AcceptRole)
        install_button = None
        if getattr(sys, "frozen", False) and release.installer and release.digest:
            install_button = box.addButton("Download and install", QMessageBox.ButtonRole.ActionRole)
        box.addButton(QMessageBox.StandardButton.Close)
        box.exec()
        if box.clickedButton() is open_button:
            QDesktopServices.openUrl(QUrl(release.url))
        elif install_button and box.clickedButton() is install_button:
            self._download(release)

    def _download(self, release):
        self.busy = True
        self.progress = QMessageBox(QMessageBox.Icon.Information, "AeroPilot",
                                    tr("Downloading the update…"))
        self.progress.setStandardButtons(QMessageBox.StandardButton.NoButton)
        self.progress.show()

        def work():
            try:
                self.downloaded.emit(download(release), release.url)
            except Exception:
                self.downloaded.emit(None, release.url)

        threading.Thread(target=work, daemon=True).start()

    @Slot(object, str)
    def _install(self, path, page):
        self.busy = False
        self.progress.hide()
        if path is not None:
            try:
                os.startfile(str(path))
            except OSError:
                path = None
        if path is None:
            QMessageBox.warning(None, "AeroPilot", tr(
                "The update could not be downloaded or verified. Open the release page instead."))
            QDesktopServices.openUrl(QUrl(page))
            return
        QApplication.quit()


_checker = None


def update_checker():
    global _checker
    if _checker is None:
        _checker = UpdateChecker(QApplication.instance())
    return _checker
