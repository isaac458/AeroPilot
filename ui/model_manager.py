"""Asynchronous provider model catalog."""
from threading import Event
from urllib.parse import urlparse
from PySide6.QtCore import QObject, QRunnable, QThreadPool, Signal
from PySide6.QtWidgets import (QWidget, QVBoxLayout, QHBoxLayout, QListWidget, QListWidgetItem,
    QPushButton, QLabel, QProgressBar)

from providers.catalog import discover_models, MODELS


class JobSignals(QObject):
    finished = Signal(object)
    failed = Signal(str)
    cancelled = Signal()
    progress = Signal(str, object, object)


class CatalogJob(QRunnable):
    def __init__(self, operation):
        super().__init__()
        self.operation = operation
        self.signals = JobSignals()
        self.cancelled = Event()

    def run(self):
        try:
            result = self.operation(self.signals.progress.emit, self.cancelled)
            if self.cancelled.is_set():
                self.signals.cancelled.emit()
            else:
                self.signals.finished.emit(result)
        except Exception as exc:
            if self.cancelled.is_set():
                self.signals.cancelled.emit()
            else:
                # Provider responses can contain request details. Show the error type
                # and numeric HTTP status code only (never bodies or credentials).
                code = getattr(getattr(exc, "response", None), "status_code", None) or getattr(exc, "status_code", None)
                label = f"{type(exc).__name__} (HTTP {code})" if isinstance(code, int) else type(exc).__name__
                self.signals.failed.emit(label)


class ModelManager(QWidget):
    def __init__(self, settings_dialog):
        super().__init__()
        self.dialog = settings_dialog
        self.job = None
        self.entries = ()
        self.origin = None
        layout = QVBoxLayout(self)
        self.status = QLabel("Refresh to list models for the selected provider.")
        self.status.setWordWrap(True)
        layout.addWidget(self.status)
        self.list = QListWidget()
        self.list.currentRowChanged.connect(self.selection_changed)
        layout.addWidget(self.list, 1)
        self.details = QLabel()
        self.details.setWordWrap(True)
        layout.addWidget(self.details)
        self.progress = QProgressBar()
        self.progress.hide()
        layout.addWidget(self.progress)
        row = QHBoxLayout()
        row.setSpacing(10)
        self.refresh = QPushButton("Refresh models")
        self.refresh.setMinimumHeight(40)
        self.refresh.clicked.connect(self.refresh_models)
        self.use = QPushButton("Use model")
        self.use.setMinimumHeight(40)
        self.use.clicked.connect(self.use_model)
        row.addWidget(self.refresh)
        row.addWidget(self.use)
        layout.addLayout(row)
        row = QHBoxLayout()
        self.cancel_button = QPushButton("Cancel operation")
        self.cancel_button.setMinimumHeight(38)
        self.cancel_button.clicked.connect(self.cancel)
        row.addWidget(self.cancel_button)
        layout.addLayout(row)
        self.set_busy(self.job is not None)
        self.dialog.provider.currentTextChanged.connect(self.invalidate)
        self.dialog.endpoint.textChanged.connect(self.invalidate)

    def selected(self):
        return self.dialog.provider.currentText(), self.dialog.endpoint.text().strip().rstrip("/")

    def invalidate(self, *_):
        self.origin = None
        self.entries = ()
        self.list.clear()
        self.details.clear()
        self.status.setText("Refresh to list models for the selected provider.")
        if self.job:
            self.cancel()
        self.set_busy(self.job is not None)

    def set_busy(self, busy):
        self.refresh.setEnabled(not busy)
        self.use.setEnabled(not busy and self.list.currentRow() >= 0 and self.origin == self.selected())
        self.cancel_button.setVisible(busy)
        self.progress.setVisible(busy)

    def start_job(self, operation, kind):
        if self.job:
            return
        self.job = CatalogJob(operation)
        self.kind = kind
        self.job.signals.finished.connect(self.finished)
        self.job.signals.failed.connect(self.failed)
        self.job.signals.cancelled.connect(self.job_cancelled)
        self.job.signals.progress.connect(self.on_progress)
        self.progress.setRange(0, 0)
        self.set_busy(True)
        QThreadPool.globalInstance().start(self.job)

    def refresh_models(self):
        provider, endpoint = self.selected()
        if urlparse(endpoint).scheme not in ("http", "https") or not urlparse(endpoint).netloc:
            self.status.setText("Enter a provider endpoint first.")
            return
        settings = self.dialog.original
        from dataclasses import replace
        settings = replace(settings, provider=provider, endpoint=endpoint)
        key = self.dialog.key.text().strip() or self.dialog.credentials.get(settings)
        self.status.setText("Loading model catalog…")
        self.start_job(lambda progress, cancel: (provider, endpoint, discover_models(provider, endpoint, key)), "list")

    def finished(self, result):
        kind = self.kind
        self.job = None
        self.set_busy(False)
        if kind == "list":
            provider, endpoint, catalog = result
            MODELS.update(provider, endpoint, catalog)
            if (provider, endpoint) != self.selected():
                return
            self.origin = (provider, endpoint)
            self.entries = catalog.models
            self.list.clear()
            for model in self.entries:
                size = f" · {model.size_bytes / 1_000_000_000:.1f} GB" if model.size_bytes else ""
                vision = " · Vision" if model.capabilities.image_input is True else ""
                self.list.addItem(QListWidgetItem(model.name + size + vision))
            self.status.setText(f"Connected · {len(self.entries)} models")
            if self.entries:
                self.list.setCurrentRow(0)
        else:
            self.refresh_models()

    def failed(self, error):
        self.job = None
        self.set_busy(False)
        self.status.setText("Operation failed (" + error + "). Check the provider and try again.")

    def on_progress(self, status, completed, total):
        self.status.setText(status)
        if isinstance(total, int) and total > 0 and isinstance(completed, int):
            self.progress.setRange(0, 100)
            self.progress.setValue(min(100, round(100 * completed / total)))

    def selection_changed(self, row):
        if 0 <= row < len(self.entries):
            model = self.entries[row]
            self.details.setText(model.id + "\n" + model.capabilities.describe())
        else:
            self.details.clear()
        self.set_busy(self.job is not None)

    def use_model(self):
        row = self.list.currentRow()
        if self.origin == self.selected() and 0 <= row < len(self.entries):
            routed = self.origin[0] == "Gemini" and self.dialog.gemini_routing.isChecked()
            field = self.dialog.gemini_reasoning if routed else self.dialog.model
            field.setText(self.entries[row].id)
            self.dialog.nav.setCurrentRow(0)
            self.status.setText("Model selected. Save settings to apply.")

    def cancel(self):
        if self.job:
            self.job.cancelled.set()
            self.cancel_button.setEnabled(False)
            self.status.setText("Stopping…")

    def job_cancelled(self):
        self.job = None
        self.cancel_button.setEnabled(True)
        self.set_busy(False)
        self.status.setText("Stopped waiting for the operation.")
