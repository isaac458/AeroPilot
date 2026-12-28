"""A small desktop activity indicator shown while a task is running."""
from PySide6.QtCore import Qt, Signal
from PySide6.QtWidgets import QWidget, QHBoxLayout, QLabel, QToolButton
from ui.icons import icon
from ui.design import D
from ui.widgets import Waveform
from ui.capture import exclude_from_capture, prepare_translucent_window


class ActivityCapsule(QWidget):
    workspace_requested = Signal()
    pause_requested = Signal()
    stop_requested = Signal()

    def __init__(self, screen, emblem):
        flags = (Qt.WindowType.Tool | Qt.WindowType.FramelessWindowHint |
                 Qt.WindowType.WindowStaysOnTopHint | Qt.WindowType.WindowDoesNotAcceptFocus)
        super().__init__(None, flags)
        self.setAttribute(Qt.WidgetAttribute.WA_ShowWithoutActivating)
        self.setObjectName("activityCapsule")
        prepare_translucent_window(self)
        self.setAttribute(Qt.WidgetAttribute.WA_StyledBackground)
        self.display = screen
        self.expanded = False
        self.setStyleSheet("""
            QWidget#activityCapsule { background: #050505; border: 1px solid #2A2A2A; border-radius: 20px; }
            QLabel { color: #EDEDED; background: transparent; }
            QToolButton { background: transparent; border: none; color: #8A8A8A; padding: 3px; }
            QToolButton:hover { background: #161616; border-radius: 6px; }
        """)
        row = QHBoxLayout(self)
        row.setContentsMargins(9, 4, 9, 4)
        row.setSpacing(7)
        self.emblem = QLabel()
        self.emblem.setPixmap(emblem.scaled(22, 22, Qt.AspectRatioMode.KeepAspectRatio,
                                            Qt.TransformationMode.SmoothTransformation))
        row.addWidget(self.emblem)
        self.wave = Waveform()
        self.wave.hide()
        row.addWidget(self.wave)
        self.indicator = QLabel("●")
        row.addWidget(self.indicator)
        self.state_label = QLabel("Observing")
        row.addWidget(self.state_label)
        self.toggle = QToolButton()
        self.toggle.setIcon(icon("chevron-down"))
        self.toggle.setAccessibleName("Expand activity controls")
        self.toggle.setToolTip("Expand activity controls")
        self.toggle.clicked.connect(self.toggle_expanded)
        row.addWidget(self.toggle)
        self.workspace = QToolButton()
        self.workspace.setText("Workspace")
        self.workspace.clicked.connect(self.workspace_requested.emit)
        row.addWidget(self.workspace)
        self.pause = QToolButton()
        self.pause.setText("Pause")
        self.pause.clicked.connect(self.pause_requested.emit)
        row.addWidget(self.pause)
        self.stop = QToolButton()
        self.stop.setIcon(icon("stop", D.status_red))
        self.stop.setToolTip("Stop task")
        self.stop.setAccessibleName("Stop task")
        self.stop.clicked.connect(self.stop_requested.emit)
        row.addWidget(self.stop)
        self.workspace.hide()
        self.set_state("Observing")

    def position(self):
        self.adjustSize()
        area = self.display.availableGeometry()
        x = max(area.left() + 8, min(area.right() - self.width() - 8,
                                     area.center().x() - self.width() // 2))
        self.move(x, area.top() + 6)

    def toggle_expanded(self):
        self.expanded = not self.expanded
        self.workspace.setVisible(self.expanded)
        self.toggle.setAccessibleName("Collapse activity controls" if self.expanded else "Expand activity controls")
        self.toggle.setToolTip(self.toggle.accessibleName())
        self.position()

    def set_state(self, state, paused=False):
        label = "Waiting for approval" if state in ("approval", "Review needed") else state
        label = "Stopped" if state in ("Stopped", "Ready") else label
        label = "Paused" if paused else label
        colors = {"Observing": D.status_amber, "Thinking": D.secondary, "Planning": D.secondary,
                  "Acting": D.status_amber, "Verifying": D.secondary, "Listening": D.status_green,
                  "Speaking": D.status_green, "Paused": D.status_amber,
                  "Waiting for approval": D.status_amber, "Recovering": D.status_amber,
                  "Stopped": D.secondary, "Stopping": D.status_amber, "Error": D.status_red}
        color = colors.get(label, D.status_amber)
        self.indicator.setStyleSheet("color: " + color + "; background: transparent;")
        self.state_label.setText(label)
        self.wave.setVisible(label in ("Listening", "Speaking"))
        self.setAccessibleName("AeroPilot status · " + label)
        self.pause.setText("Resume" if paused else "Pause")
        self.position()

    def showEvent(self, event):
        super().showEvent(event)
        exclude_from_capture(self)

    def mouseDoubleClickEvent(self, event):
        self.workspace_requested.emit()
        super().mouseDoubleClickEvent(event)
