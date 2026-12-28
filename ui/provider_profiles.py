"""Manage named, nonsecret provider configurations."""
from PySide6.QtCore import QThreadPool
from PySide6.QtWidgets import (QWidget, QVBoxLayout, QHBoxLayout, QListWidget, QPushButton,
                              QMessageBox, QFormLayout, QLabel, QDialog,
                              QLineEdit, QDialogButtonBox, QScrollArea)
from app.provider_profiles import make_profile, profile_settings, ROLES, supports_audio
from providers.registry import PROVIDERS
from providers.catalog import discover_models
from ui.model_manager import CatalogJob
from providers.connection import check_provider_connection
from ui.icons import brand_icon
from ui.widgets import WheelSafeComboBox


class ProviderProfileDialog(QDialog):
    def __init__(self, settings, credentials, current=None, parent=None):
        super().__init__(parent)
        self.settings, self.credentials = settings, credentials
        self.current = current or {}
        self.evidence = dict(self.current.get("capability_evidence", {}))
        self.job = None
        self.setWindowTitle("Provider profile")
        self.setWindowIcon(brand_icon())
        self.resize(540, 460)
        self.setMinimumSize(460, 400)
        layout = QVBoxLayout(self)
        layout.setContentsMargins(18, 16, 18, 16)
        layout.setSpacing(12)
        form = QFormLayout()
        form.setVerticalSpacing(10)
        self.name = QLineEdit(self.current.get("name", ""))
        self.protocol = WheelSafeComboBox()
        self.protocol.addItems([p.name for p in PROVIDERS.all() if p.kind != "Local"])
        self.protocol.setCurrentText(self.current.get("protocol", "Chat Completions"))
        self.endpoint = QLineEdit(self.current.get("endpoint", ""))
        self.model = QLineEdit(self.current.get("model", ""))
        self.key = QLineEdit()
        self.key.setEchoMode(QLineEdit.EchoMode.Password)
        self.key.setPlaceholderText("Optional session key")
        for label, widget in (("Display name", self.name), ("Protocol", self.protocol),
                              ("API base URL", self.endpoint), ("Model ID", self.model),
                              ("API key", self.key)):
            form.addRow(label, widget)
        layout.addLayout(form)
        self.capabilities = {}
        from providers.registry import Capabilities
        for field in Capabilities.__dataclass_fields__:
            combo = WheelSafeComboBox()
            combo.addItem("Unknown", None)
            combo.addItem("Supported", True)
            combo.addItem("Unsupported", False)
            value = self.current.get("capabilities", {}).get(field)
            combo.setCurrentIndex(1 if value is True else 2 if value is False else 0)
            self.capabilities[field] = combo
        self.cap_button = QPushButton("Model capabilities")
        self.cap_button.setMinimumHeight(40)
        self.cap_button.clicked.connect(self.open_capabilities)
        layout.addWidget(self.cap_button)
        self.cap_dialog = QDialog(self)
        self.cap_dialog.setWindowTitle("Model capabilities")
        self.cap_dialog.setWindowIcon(brand_icon())
        self.cap_dialog.resize(440, 480)
        self.cap_dialog.setMinimumSize(380, 380)
        cap_outer = QVBoxLayout(self.cap_dialog)
        cap_outer.setContentsMargins(16, 14, 16, 14)
        cap_outer.setSpacing(12)
        self.cap_panel = QScrollArea(self.cap_dialog)
        self.cap_panel.setWidgetResizable(True)
        self.cap_panel.setFrameShape(QScrollArea.Shape.NoFrame)
        cap_content = QWidget()
        cap_form = QFormLayout(cap_content)
        cap_form.setVerticalSpacing(10)
        for field, combo in self.capabilities.items():
            cap_form.addRow(field.replace("_", " ").title(), combo)
        self.cap_panel.setWidget(cap_content)
        cap_outer.addWidget(self.cap_panel, 1)
        cap_done = QPushButton("Done")
        cap_done.setMinimumSize(112, 40)
        cap_done.setObjectName("primary")
        cap_done.clicked.connect(self.cap_dialog.accept)
        cap_footer = QHBoxLayout()
        cap_footer.addStretch()
        cap_footer.addWidget(cap_done)
        cap_outer.addLayout(cap_footer)
        self.evidence_label = QLabel()
        self.evidence_label.setWordWrap(True)
        layout.addWidget(self.evidence_label)
        self.show_evidence()
        self.endpoint.textChanged.connect(self.clear_evidence)
        self.model.textChanged.connect(self.clear_evidence)
        self.protocol.currentTextChanged.connect(self.clear_evidence)
        row = QHBoxLayout()
        row.setSpacing(10)
        self.test = QPushButton("Test connection")
        self.test.setMinimumHeight(40)
        self.discover = QPushButton("Discover models")
        self.discover.setMinimumHeight(40)
        self.test.clicked.connect(lambda: self.start_operation(False))
        self.discover.clicked.connect(lambda: self.start_operation(True))
        row.addWidget(self.test)
        row.addWidget(self.discover)
        layout.addLayout(row)
        self.status = QLabel("Model ID can be entered manually.")
        self.status.setWordWrap(True)
        layout.addWidget(self.status)
        self.buttons = QDialogButtonBox(QDialogButtonBox.StandardButton.Save |
                                        QDialogButtonBox.StandardButton.Cancel)
        for btn, primary in ((self.buttons.button(QDialogButtonBox.StandardButton.Save), True),
                             (self.buttons.button(QDialogButtonBox.StandardButton.Cancel), False)):
            if btn is not None:
                btn.setMinimumSize(116, 40)
                if primary:
                    btn.setObjectName("primary")
        self.buttons.accepted.connect(self.accept)
        self.buttons.rejected.connect(self.reject)
        layout.addWidget(self.buttons)
        self.result_profile = None

    def open_capabilities(self):
        self.cap_dialog.exec()

    def profile(self):
        caps = {name: combo.currentData() for name, combo in self.capabilities.items()
                if combo.currentData() is not None}
        return make_profile(self.name.text(), self.protocol.currentText(), self.endpoint.text(),
                            self.model.text(), self.current.get("id"), caps, self.evidence)

    def clear_evidence(self, *_):
        self.evidence = {}
        self.show_evidence()

    def show_evidence(self):
        parts = []
        for source, values in self.evidence.items():
            if values:
                parts.append(source.title() + " · " + ", ".join(
                    name.replace("_", " ") + (" yes" if value else " no")
                    for name, value in values.items()))
        self.evidence_label.setText("\n".join(parts))
        self.evidence_label.setVisible(bool(parts))

    def start_operation(self, discovery):
        try:
            if discovery:
                profile = make_profile(self.name.text().strip() or "Discovery", self.protocol.currentText(),
                                       self.endpoint.text(), self.model.text().strip() or "discovery")
            else:
                profile = self.profile()
        except ValueError as exc:
            self.status.setText(str(exc))
            return
        config = profile_settings(self.settings, profile)
        key = self.key.text().strip() or self.credentials.get(config)
        if not discovery and config.provider not in ("Chat Completions", "Compatible", "OpenAI", "OpenRouter"):
            self.status.setText("For this protocol, use Discover models to test the endpoint.")
            return
        self.operation_origin = (config.provider, config.endpoint, self.model.text().strip())
        self.is_discovery = discovery
        operation = (lambda: discover_models(config.provider, config.endpoint, key)) if discovery else (
            lambda: check_provider_connection(config.endpoint, config.model, key,
                                         responses=config.provider != "Chat Completions"))
        self.job = CatalogJob(lambda progress, cancel: operation())
        self.job.signals.finished.connect(self.operation_finished)
        self.job.signals.failed.connect(self.operation_failed)
        self.test.setEnabled(False)
        self.discover.setEnabled(False)
        self.status.setText("Connecting…")
        QThreadPool.globalInstance().start(self.job)

    def operation_finished(self, result):
        self.job = None
        self.test.setEnabled(True)
        self.discover.setEnabled(True)
        origin = (self.protocol.currentText(), self.endpoint.text().strip().rstrip("/"), self.model.text().strip())
        if origin != self.operation_origin:
            self.status.setText("Configuration changed. Run the operation again.")
            return
        if self.is_discovery:
            ids = [model.id for model in result.models]
            if ids:
                from PySide6.QtWidgets import QInputDialog
                selected, ok = QInputDialog.getItem(self, "Discovered models", "Model ID", ids, 0, False)
                if ok:
                    self.model.setText(selected)
                    from dataclasses import asdict
                    model = next(m for m in result.models if m.id == selected)
                    self.evidence["discovered"] = {k: v for k, v in asdict(model.capabilities).items()
                                                   if v is not None}
                    self.show_evidence()
            self.status.setText(f"Connected · {len(ids)} models discovered.")
        else:
            self.evidence["verified"] = {"text_input": True, "text_output": True}
            self.show_evidence()
            self.status.setText("Chat completion succeeded. Other capabilities remain unverified.")

    def operation_failed(self, error):
        self.job = None
        self.test.setEnabled(True)
        self.discover.setEnabled(True)
        self.status.setText("Connection failed (" + error + "). Check the endpoint and model.")

    def accept(self):
        try:
            self.result_profile = self.profile()
        except ValueError as exc:
            self.status.setText(str(exc))
            return
        key = self.key.text().strip()
        if key:
            self.credentials.set(profile_settings(self.settings, self.result_profile), key)
        super().accept()

    def done(self, result):
        if self.job:
            self.job.cancelled.set()
            self.job.signals.finished.disconnect(self.operation_finished)
            self.job.signals.failed.disconnect(self.operation_failed)
        super().done(result)


class ProviderProfilesPage(QWidget):
    def __init__(self, settings, use_profile, parent=None, credentials=None):
        super().__init__(parent)
        self.settings, self.credentials = settings, credentials
        self.profiles = [dict(p) for p in settings.provider_profiles]
        self.use_profile = use_profile
        layout = QVBoxLayout(self)
        description = QLabel("Save named provider configurations and assign models to task roles. "
                             "API keys are available for the current session.")
        description.setWordWrap(True)
        layout.addWidget(description)
        self.list = QListWidget()
        self.list.currentRowChanged.connect(self.update_profile_actions)
        layout.addWidget(self.list)
        buttons = QHBoxLayout()
        buttons.setSpacing(8)
        self.edit_button = None
        self.remove_button = None
        self.use_button = None
        for title, callback in (("Add", self.add), ("Edit", self.edit), ("Remove", self.remove),
                                ("Use as main", self.use)):
            button = QPushButton(title)
            button.setMinimumHeight(38)
            button.clicked.connect(callback)
            if title == "Edit":
                self.edit_button = button
                button.setToolTip("Edit the selected provider profile")
            elif title == "Remove":
                self.remove_button = button
                button.setToolTip("Remove the selected profile and its saved credential")
            elif title == "Use as main":
                self.use_button = button
                button.setToolTip("Use the selected provider profile as the main provider")
            buttons.addWidget(button)
        layout.addLayout(buttons)
        form = QFormLayout()
        self.roles = {}
        for role in ROLES:
            combo = WheelSafeComboBox()
            self.roles[role] = combo
            form.addRow(role.title(), combo)
        layout.addLayout(form)
        layout.addStretch()
        self.refresh(settings.role_profiles)

    def refresh(self, selected=None):
        selected = selected or {role: combo.currentData() for role, combo in self.roles.items()}
        selected_profile = self.selected()
        selected_id = selected_profile.get("id") if selected_profile else None
        self.list.clear()
        for profile in self.profiles:
            self.list.addItem(profile["name"] + " · " + profile["protocol"] + " · " + profile["model"])
        if selected_id:
            index = next((i for i, profile in enumerate(self.profiles)
                          if profile.get("id") == selected_id), -1)
            if index >= 0:
                self.list.setCurrentRow(index)
        for role, combo in self.roles.items():
            combo.clear()
            combo.addItem("Main provider", "")
            for profile in self.profiles:
                if role == "audio" and not supports_audio(profile):
                    continue
                combo.addItem(profile["name"], profile["id"])
            index = combo.findData(selected.get(role, ""))
            combo.setCurrentIndex(max(0, index))
        self.update_profile_actions()

    def update_profile_actions(self, *_):
        enabled = self.selected() is not None
        for button in (self.edit_button, self.remove_button, self.use_button):
            if button is not None:
                button.setEnabled(enabled)

    def selected(self):
        row = self.list.currentRow()
        return self.profiles[row] if 0 <= row < len(self.profiles) else None

    def edit_profile(self, current=None):
        dialog = ProviderProfileDialog(self.settings, self.credentials, current, self)
        if dialog.exec() != QDialog.DialogCode.Accepted:
            return
        result = dialog.result_profile
        if current:
            index = self.profiles.index(current)
            self.profiles[index] = result
        else:
            self.profiles.append(result)
            index = len(self.profiles) - 1
        self.refresh()
        self.list.setCurrentRow(index)

    def add(self):
        self.edit_profile()

    def edit(self):
        if self.selected():
            self.edit_profile(self.selected())

    def remove(self):
        profile = self.selected()
        if profile:
            answer = QMessageBox.question(
                self, "Remove provider profile",
                f"Remove '{profile['name']}' and its saved credential?",
                QMessageBox.StandardButton.Yes | QMessageBox.StandardButton.No,
                QMessageBox.StandardButton.No)
            if answer != QMessageBox.StandardButton.Yes:
                return
            row = self.list.currentRow()
            if self.credentials is not None and hasattr(self.credentials, "delete"):
                self.credentials.delete(profile["id"])
            self.profiles.remove(profile)
            self.refresh()
            if self.profiles:
                self.list.setCurrentRow(min(row, len(self.profiles) - 1))

    def use(self):
        if self.selected():
            self.use_profile(self.selected())

    def selections(self):
        return {role: combo.currentData() for role, combo in self.roles.items() if combo.currentData()}
