"""The application stylesheet, built from saved appearance preferences."""
from pathlib import Path
from ui.design import D, accent_colors, set_accent


def stylesheet(settings):
    set_accent(settings.accent)
    accent, soft = accent_colors(settings.accent)
    return (STYLE.replace("$accent", accent).replace("$soft", soft)
            .replace("$ink", D.ink).replace("$secondary", D.secondary)
            .replace("$muted", D.muted).replace("$line", D.line)
            .replace("$surface0", D.surface0).replace("$surface1", D.surface1)
            .replace("$surface2", D.surface2).replace("$surface3", D.surface3)
            .replace("$selected", D.selected).replace("$divider", D.divider)
            .replace("$border", D.border)
            .replace("$check", (Path(__file__).parent / "assets" / "checkbox-check.svg").as_posix())
            .replace("$arrow", (Path(__file__).parent / "assets" / "chevron-down.svg").as_posix()))


STYLE = """
QWidget { color: $ink; font-family: 'Segoe UI'; font-size: 14px; font-weight: 500; }
QMainWindow, QWidget#root, QWidget#chatCanvas { background: transparent; }
QDialog { background: $surface2; }
QWidget#navigationRail { background: $surface1; border-right: 2px solid $line; }
QWidget#workspacePanel { background: $surface2; border: none; border-radius: 6px; }
QDialog#settingsDialog { background: transparent; }
QFrame#settingsShell { background: #000000; border: 3px solid #FFFFFF; border-radius: 18px; }
QFrame#settingsShell QFrame#titlebar {
    background: #000000;
    border-bottom: 1px solid #3A3A3A;
    border-top-left-radius: 15px;
    border-top-right-radius: 15px;
}
QFrame#settingsFooter {
    background: #000000;
    border-top: 1px solid #3A3A3A;
    border-bottom-left-radius: 15px;
    border-bottom-right-radius: 15px;
}
QDialog#settingsDialog QScrollArea, QDialog#settingsDialog QScrollArea > QWidget,
QDialog#settingsDialog QScrollArea > QWidget > QWidget, QDialog#settingsDialog QStackedWidget {
    background: $surface2; border: none;
}
QListWidget#settingsNav { background: $surface1; border: 1px solid rgba(255, 255, 255, 0.14);
                         border-radius: 12px; padding: 6px;
                         outline: 0; show-decoration-selected: 1; }
QListWidget#settingsNav::item { padding: 10px 8px; border-radius: 8px; color: $secondary; }
QListWidget#settingsNav::item:hover { background: $selected; }
QListWidget#settingsNav::item:selected,
QListWidget#settingsNav::item:selected:active,
QListWidget#settingsNav::item:selected:!active,
QListWidget#settingsNav::item:selected:hover {
    background: $selected; color: $accent; border: 1px solid transparent; outline: 0;
}
QListWidget#settingsNav::item:focus { outline: 0; }
QFrame#titlebar { background: $surface0; border-bottom: 2px solid $line; }
QLabel { background: transparent; }
QLabel#brand { font-size: 20px; font-weight: 700; color: $ink; }
QLabel#navBrand { font-size: 16px; font-weight: 700; color: $ink; }
QLabel#subtitle, QLabel#muted { color: $muted; font-size: 13px; }
QLabel#eyebrow { color: $secondary; font-size: 12px; font-weight: 700; }
QLabel#heading, QLabel#dialogTitle { color: $ink; font-size: 21px; font-weight: 650; }
QLabel#cardTitle { color: $ink; font-size: 15px; font-weight: 650; }
QLabel#status { color: $accent; background: $soft; border: 2px solid $border;
                border-radius: 4px; padding: 5px 11px; font-weight: 600; }
QFrame#statusPill { background: $soft; border: 2px solid $line; border-radius: 4px; }
QLabel#statusText { color: $accent; font-weight: 600; }
QFrame#sideCard { background: transparent; border: none; border-bottom: 2px solid $divider; border-radius: 0; }
QWidget#previewOverlay, QWidget#previewContainer { background: transparent; border: none; }
QPushButton#previewTurnOn { background: $surface1; border: 2px solid $border; }
QFrame#composer { background: $surface3; border: 2px solid $border; border-radius: 10px; }
QFrame#controlPanel { background: transparent; }
QFrame#taskProgress { background: $surface1; border: 2px solid $border; border-radius: 6px; }
QFrame#assistantBubble { background: transparent; border: none; border-radius: 4px; }
QFrame#userBubble { background: $selected; border: 2px solid $border; border-radius: 6px; }
QLabel#avatar { background: $selected; border: 2px solid $border; border-radius: 6px; }
QLabel#messageName { color: $accent; font-size: 12px; font-weight: 700; }
QLabel#messageBody { color: $ink; font-size: 14px; }
QLabel#liveMessage { color: $secondary; background: $soft; border: 2px solid $line; border-radius: 4px; padding: 8px 12px; }
QLabel#welcomeTitle { font-size: 27px; font-weight: 650; color: $ink; }
QLabel#welcomeBody { font-size: 15px; color: $secondary; }
QLabel#welcomeNote { font-size: 13px; color: $muted; }
QPushButton { background: #000000; color: #FFFFFF; border: 2px solid #FFFFFF;
              border-radius: 9px; min-height: 22px; min-width: 80px; padding: 8px 18px;
              font-size: 14px; font-weight: 600; }
QDialogButtonBox QPushButton { background: #000000; color: #FFFFFF; border: 2px solid #FFFFFF;
                               border-radius: 9px; min-height: 24px; min-width: 96px; padding: 8px 20px; }
QPushButton:hover, QToolButton:hover { background: #1A1A1A; border: 2px solid #FFFFFF; color: #FFFFFF; }
QPushButton:pressed, QToolButton:pressed { background: #262626; border: 2px solid #FFFFFF; color: #FFFFFF; }
QPushButton:disabled, QToolButton:disabled {
    color: #666666; background: #000000; border: 2px solid #4A4A4A;
}
QPushButton:focus, QToolButton:focus, QComboBox:focus, QCheckBox:focus, QPlainTextEdit:focus { border-color: #FFFFFF; }
QToolButton#navButton { color: $secondary; text-align: left; padding: 8px; border-radius: 4px; }
QToolButton#navButton:hover { background: $surface3; }
QToolButton#navButton:checked { background: $soft; color: $accent; }
QPushButton#navButton { text-align: left; background: transparent; border: 1px solid transparent; min-height: 0; min-width: 0; padding: 8px 10px; }
QPushButton#navButton:hover { background: $surface3; border-color: $line; }
QPushButton#iconButton, QPushButton#windowButton, QPushButton#windowClose { min-height: 0; min-width: 0; padding: 0; background: transparent; border: 1px solid transparent; }
QPushButton#iconButton:hover, QPushButton#windowButton:hover { background: $soft; border: 2px solid $line; }
QToolButton#voiceOptionsButton { padding: 0; background: transparent; border: 1px solid transparent; }
QToolButton#voiceOptionsButton:hover { background: $soft; border-color: $line; }
QPushButton#windowClose:hover { background: #592e38; border-color: #a45b65; }
QPushButton#primary { background: #000000; color: #FFFFFF; border: 2px solid #FFFFFF; border-radius: 9px;
                      min-height: 24px; min-width: 112px; padding: 9px 22px; font-weight: 700; }
QPushButton#primary:hover { background: #1A1A1A; border: 2px solid #FFFFFF; color: #FFFFFF; }
QPushButton#primary:pressed { background: #262626; border: 2px solid #FFFFFF; color: #FFFFFF; }
QPushButton#danger { color: #ffb6bf; background: #482b34; border-color: #78434e; }
QPushButton#danger:hover { background: #60323d; }
QPushButton#danger:disabled { color: #aa858c; background: #352a30; border-color: #4d3941; }
QPushButton#suggestion { color: $secondary; background: $surface1; min-height: 0; min-width: 0;
                         border-radius: 6px; padding: 6px 11px; font-size: 13px; }
QPlainTextEdit#composerInput { background: transparent; border: none; color: $ink; padding: 6px 5px; font-size: 15px; }
QLineEdit#floatingInput { background: transparent; border: none; font-size: 15px; padding: 6px 10px; }
QLabel#floatingMessage { color: $secondary; font-size: 13px; padding: 0 4px; }
QLineEdit, QComboBox, QSpinBox { background: $surface3; border: 2px solid $border; border-radius: 8px;
                                  min-height: 22px; padding: 7px 11px; }
QLineEdit:focus, QComboBox:focus, QSpinBox:focus { border-color: $accent; }
QComboBox::drop-down { border: none; width: 23px; }
QComboBox::down-arrow { image: url("$arrow"); width: 14px; height: 14px; }
QComboBox QAbstractItemView { background: $surface1; color: $ink; selection-background-color: $soft; }
QCheckBox { background: transparent; spacing: 7px; color: $secondary; }
QCheckBox::indicator { width: 16px; height: 16px; border-radius: 5px; border: 2px solid $border; background: $surface3; }
QCheckBox::indicator:checked { background: $accent; border-color: $accent; image: url("$check"); }
QScrollArea#chatView, QScrollArea#timelineView { background: transparent; border: none; }
QScrollArea#sideScroll, QScrollArea#sideScroll > QWidget, QScrollArea#sideScroll > QWidget > QWidget {
    background: $surface2; border: none;
}
QScrollArea#chatView > QWidget > QWidget, QScrollArea#timelineView > QWidget > QWidget { background: transparent; }
QFrame#timelineRow { background: $surface1; border: 2px solid $border; border-radius: 6px; }
QFrame#timelineEmpty { background: $surface1; border: 2px solid $border; border-radius: 6px; }
QLabel#timelineTitle { font-weight: 600; font-size: 13px; }
QToolButton { background: transparent; border: 1px solid transparent; border-radius: 6px; }
QToolButton#menuButton { background: $surface1; border: 2px solid $border; border-radius: 6px; padding: 7px 10px; }
QTabWidget::pane { border: none; background: transparent; }
QTabBar::tab { background: transparent; color: $secondary; padding: 7px 9px; border-bottom: 2px solid transparent; }
QTabBar::tab:selected { color: $accent; border-bottom-color: $accent; font-weight: 700; }
QListWidget { background: $surface1; border: 2px solid $border; border-radius: 6px; padding: 5px; }
QListWidget::item { padding: 5px; }
QMenu, QMessageBox { background: $surface1; color: $ink; border: 2px solid $line; }
QMenu::item { padding: 8px 22px; }
QMenu::item:selected { background: $soft; }
QToolButton#navButton, QToolButton#navButton:hover, QToolButton#navButton:focus { border: 1px solid transparent; }
QToolButton#navButton, QPushButton#navButton { font-weight: 600; }
QToolButton#navButton::menu-indicator { image: none; width: 0; }
QWidget#floatingBar { background: $surface2; border: 2px solid $border; border-radius: 12px; }
QToolButton#floatingSend { background: $accent; border-radius: 8px; }
QTextBrowser { background: $surface3; border: 2px solid $divider; border-radius: 6px; padding: 8px; }
QToolButton#voiceOptionsButton::menu-indicator { image: none; width: 0; }
QWidget#settingsPage { background: $surface2; }
QScrollBar:vertical { background: transparent; width: 8px; margin: 2px; }
QScrollBar::handle:vertical { background: $border; border-radius: 4px; min-height: 22px; }
QScrollBar::add-line:vertical, QScrollBar::sub-line:vertical { height: 0; }
QSlider::groove:horizontal { height: 4px; background: #3A3A3A; border-radius: 2px; }
QSlider::handle:horizontal { width: 14px; margin: -5px 0; border-radius: 7px; background: $accent; }
/* Settings: flat black, hairline borders, one solid primary button */
QFrame#settingsShell { border: 1px solid #2A2A2A; }
QDialog#settingsDialog QScrollArea, QDialog#settingsDialog QScrollArea > QWidget,
QDialog#settingsDialog QScrollArea > QWidget > QWidget, QDialog#settingsDialog QStackedWidget,
QDialog#settingsDialog QWidget#settingsPage { background: #000000; }
QDialog#settingsDialog QFrame#titlebar, QDialog#settingsDialog QFrame#settingsFooter { border-color: #1F1F1F; }
QDialog#settingsDialog QListWidget#settingsNav { background: #0A0A0A; border: 1px solid #1F1F1F; }
QDialog#settingsDialog QListWidget#settingsNav::item:hover { background: #141414; }
QDialog#settingsDialog QListWidget#settingsNav::item:selected { background: #1C1C1C; color: #FFFFFF; }
QDialog#settingsDialog QLineEdit, QDialog#settingsDialog QComboBox, QDialog#settingsDialog QSpinBox,
QDialog#settingsDialog QPlainTextEdit { background: #0D0D0D; border: 1px solid #262626; border-radius: 8px; padding: 6px 10px; }
QDialog#settingsDialog QLineEdit:focus, QDialog#settingsDialog QComboBox:focus { border: 1px solid #8A8A8A; }
QDialog#settingsDialog QPushButton { background: #111111; border: 1px solid #2E2E2E; border-radius: 8px; font-weight: 500; }
QDialog#settingsDialog QPushButton:hover { background: #1C1C1C; border: 1px solid #555555; }
QDialog#settingsDialog QPushButton#primary, QDialog#settingsDialog QPushButton:default { background: #FFFFFF; color: #000000; border: 1px solid #FFFFFF; }
QDialog#settingsDialog QPushButton#primary:hover { background: #E4E4E4; color: #000000; }
QDialog#settingsDialog QListWidget#settingsNav { background: #000000; border: none; border-bottom: 1px solid #262626; border-radius: 0; padding: 0 0 6px 0; }
QDialog#settingsDialog QListWidget#settingsNav::item { border: 2px solid transparent; border-radius: 8px; padding: 6px 14px; margin-right: 4px; }
QDialog#settingsDialog QListWidget#settingsNav::item:hover { background: rgba(255, 255, 255, 0.10); }
QDialog#settingsDialog QListWidget#settingsNav::item:selected { background: rgba(255, 255, 255, 0.08); border: 2px solid #FFFFFF; color: #FFFFFF; }
QDialog#settingsDialog QLineEdit:hover, QDialog#settingsDialog QComboBox:hover, QDialog#settingsDialog QSpinBox:hover,
QDialog#settingsDialog QPushButton:hover { background: rgba(255, 255, 255, 0.10); }
QDialog#settingsDialog QLineEdit:focus, QDialog#settingsDialog QComboBox:focus, QDialog#settingsDialog QSpinBox:focus,
QDialog#settingsDialog QPlainTextEdit:focus, QDialog#settingsDialog QPushButton:focus { border: 2px solid #FFFFFF; }
QDialog#settingsDialog QPushButton#primary:hover { background: #E4E4E4; }
"""

