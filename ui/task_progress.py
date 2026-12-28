"""Show the current task phase and elapsed time without estimating progress."""
import time

from PySide6.QtCore import Qt, QTimer
from PySide6.QtWidgets import QFrame, QLabel, QHBoxLayout, QVBoxLayout


class TaskProgress(QFrame):
    def __init__(self, clock=time.monotonic, parent=None):
        super().__init__(parent)
        self.clock = clock
        self.active = False
        self.paused = False
        self.phase = "Starting"
        self.provider = "model"
        self.started = 0.0
        self.setObjectName("taskProgress")
        self.setAccessibleName("Task progress")
        layout = QVBoxLayout(self)
        layout.setContentsMargins(12, 9, 12, 9)
        layout.setSpacing(3)
        row = QHBoxLayout()
        self.title = QLabel()
        self.title.setObjectName("cardTitle")
        row.addWidget(self.title, 1)
        self.elapsed = QLabel()
        self.elapsed.setObjectName("muted")
        row.addWidget(self.elapsed, 0, Qt.AlignmentFlag.AlignRight)
        layout.addLayout(row)
        self.detail = QLabel()
        self.detail.setObjectName("muted")
        self.detail.setWordWrap(True)
        layout.addWidget(self.detail)
        self.timer = QTimer(self)
        self.timer.setInterval(1000)
        self.timer.timeout.connect(self.refresh)
        self.hide()

    def begin(self, provider):
        self.provider = provider
        self.phase = "Starting"
        self.paused = False
        self.started = self.clock()
        self.active = True
        self.refresh()
        self.show()
        self.timer.start()

    def set_phase(self, phase):
        self.phase = phase
        if self.active:
            self.refresh()

    def set_paused(self, paused):
        if self.paused != paused:
            self.paused = paused
            if self.active:
                self.refresh()

    def refresh(self):
        seconds = max(0, int(self.clock() - self.started))
        minutes, seconds = divmod(seconds, 60)
        self.elapsed.setText(f"Elapsed {minutes:02d}:{seconds:02d}")
        if self.paused:
            title, detail = "Task paused", "Press Resume to continue. The model request may need to restart."
        elif self.phase == "Thinking":
            title = "Waiting for " + self.provider
            detail = "Waiting for the model to return the next decision."
        else:
            title, detail = {
                "Starting": ("Starting task", "Preparing the selected window and task."),
                "Observing": ("Reading the screen", "Capturing the selected window for the next step."),
                "Planning": ("Planning", "Preparing the next step from the model response."),
                "Acting": ("Performing a step", "The assistant is carrying out the proposed action."),
                "Verifying": ("Checking the result", "Comparing the window after the action."),
                "Recovering": ("Recovering task", "Retrying after a temporary provider or screen issue."),
                "Review needed": ("Waiting for your review", "Review the action in the approval dialog."),
                "Stopping": ("Stopping task", "Waiting for the current operation to end."),
            }.get(self.phase, (self.phase, "The task is in progress."))
        self.title.setText(title)
        self.detail.setText(detail)

    def end(self):
        self.timer.stop()
        self.active = False
        self.hide()
