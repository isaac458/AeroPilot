"""Add and remove daily scheduled tasks."""
from PySide6.QtCore import Qt, QTime
from PySide6.QtWidgets import (QDialog, QHBoxLayout, QLabel, QLineEdit, QListWidget,
                               QListWidgetItem, QMessageBox, QPushButton, QTimeEdit,
                               QVBoxLayout)

from app import scheduler


class ScheduleDialog(QDialog):
    def __init__(self, parent=None):
        super().__init__(parent)
        self.setWindowTitle("Scheduled tasks")
        self.resize(460, 360)
        layout = QVBoxLayout(self)
        note = QLabel("Tasks run every day while AeroPilot is open and the computer is awake.")
        note.setWordWrap(True)
        layout.addWidget(note)
        self.items = QListWidget()
        layout.addWidget(self.items)
        row = QHBoxLayout()
        self.time = QTimeEdit(QTime.currentTime())
        self.time.setDisplayFormat("HH:mm")
        self.task = QLineEdit()
        self.task.setPlaceholderText("What should AeroPilot do?")
        row.addWidget(self.time)
        row.addWidget(self.task, 1)
        layout.addLayout(row)
        buttons = QHBoxLayout()
        for text, action in (("Add", self.add), ("Delete selected", self.delete), ("Close", self.accept)):
            button = QPushButton(text)
            button.setAutoDefault(False)
            button.clicked.connect(action)
            buttons.addWidget(button)
        self.task.returnPressed.connect(self.add)
        layout.addLayout(buttons)
        self.refresh()

    def refresh(self):
        self.items.clear()
        for item in sorted(scheduler.load(), key=lambda i: i["time"]):
            row = QListWidgetItem(f'{item["time"]}  ·  {item["task"]}')
            row.setData(Qt.UserRole, item["id"])
            self.items.addItem(row)

    def add(self):
        if not self.task.text().strip():
            return
        try:
            scheduler.add(self.time.time().toString("HH:mm"), self.task.text())
        except OSError:
            QMessageBox.warning(self, "Scheduled tasks", "Could not save the task.")
            return
        self.task.clear()
        self.refresh()

    def delete(self):
        current = self.items.currentItem()
        if current:
            try:
                scheduler.remove(current.data(Qt.UserRole))
            except OSError:
                QMessageBox.warning(self, "Scheduled tasks", "Could not save the task.")
            self.refresh()
