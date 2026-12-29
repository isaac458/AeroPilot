import sys
from PySide6.QtCore import QTimer
from PySide6.QtWidgets import QApplication
from PySide6.QtGui import QColor, QPalette
from app.settings import Settings, SessionCredentials, SETTINGS_PATH
from ui.theme import stylesheet
from ui.desktop_window import DesktopWindow
from ui.icons import brand_icon
from ui.splash import Splash


def default_window_type():
    """Return the supported primary shell with the Windows-MCP task route."""
    return DesktopWindow


def run():
    from agent.mcp_runtime import VERSION
    print(f"AeroPilot {VERSION}", flush=True)
    app = QApplication(sys.argv)
    app.setApplicationName("AeroPilot")
    app.setWindowIcon(brand_icon())
    app.setStyle("Fusion")
    palette = app.palette()
    for role, color in ((QPalette.ColorRole.Window, "#000000"),
                        (QPalette.ColorRole.Base, "#0D0D0D"),
                        (QPalette.ColorRole.AlternateBase, "#0A0A0A"),
                        (QPalette.ColorRole.Text, "#EDEDED"),
                        (QPalette.ColorRole.WindowText, "#EDEDED"),
                        (QPalette.ColorRole.Button, "#161616"),
                        (QPalette.ColorRole.ButtonText, "#EDEDED"),
                        (QPalette.ColorRole.Highlight, "#2A2A2A"),
                        (QPalette.ColorRole.HighlightedText, "#EDEDED")):
        palette.setColor(role, QColor(color))
    app.setPalette(palette)
    settings = Settings.load()
    from ui.i18n import install as install_language
    install_language(app, settings.language)
    app.setProperty("reducedMotion", settings.reduced_motion)
    app.setStyleSheet(stylesheet(settings))
    first_run = not SETTINGS_PATH.exists()
    if first_run:
        settings = Settings.fresh()
        from ui.first_run import SetupWizard
        wizard = SetupWizard(settings)
        if wizard.exec() and wizard.result_settings:
            settings = wizard.result_settings
            settings.save()
            app.setStyleSheet(stylesheet(settings))
    from app.lifecycle import Lifecycle
    lifecycle = Lifecycle(settings.recover_conversation)
    lifecycle.start()
    app.aboutToQuit.connect(lifecycle.finish)
    window = default_window_type()(settings, SessionCredentials(), app)
    window.lifecycle = lifecycle
    def reveal():
        window.show()
        if settings.check_updates_on_startup:
            from ui.update_check import update_checker
            QTimer.singleShot(1500, lambda: update_checker().check())
        if first_run:
            QTimer.singleShot(300, window.open_settings)

    splash = Splash(reduce_motion=settings.reduced_motion)
    splash.finished.connect(reveal)
    splash.start()
    return app.exec()

