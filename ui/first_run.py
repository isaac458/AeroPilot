"""First-launch setup using the same provider definitions as Settings."""
from dataclasses import replace
from PySide6.QtWidgets import QWizard, QWizardPage, QVBoxLayout, QLabel, QCheckBox
from providers.registry import PROVIDERS
from app.readiness import readiness_lines
from ui.icons import brand_icon
from ui.widgets import WheelSafeComboBox


class SetupWizard(QWizard):
    def __init__(self, settings, parent=None):
        super().__init__(parent)
        self.original = settings
        self.result_settings = None
        self.setWindowTitle("Set up AeroPilot")
        self.setWindowIcon(brand_icon())
        self.setMinimumSize(480, 340)
        intro = QWizardPage()
        intro.setTitle("Welcome to AeroPilot")
        layout = QVBoxLayout(intro)
        text = QLabel("Choose where AeroPilot will plan tasks. Gemini requires an API key. "
                      "You can change this choice later in Settings.")
        text.setWordWrap(True)
        layout.addWidget(text)
        self.provider = WheelSafeComboBox()
        self.provider.addItems([p.name for p in PROVIDERS.all()])
        self.provider.setCurrentText(settings.provider)
        layout.addWidget(self.provider)
        layout.addStretch()
        self.addPage(intro)
        readiness = QWizardPage()
        readiness.setTitle("System readiness")
        layout = QVBoxLayout(readiness)
        details = QLabel("\n".join(readiness_lines(settings)))
        details.setWordWrap(True)
        layout.addWidget(details)
        layout.addStretch()
        self.addPage(readiness)
        observation = QWizardPage()
        observation.setTitle("Screen observation")
        layout = QVBoxLayout(observation)
        self.capture = QCheckBox("Allow local screen observation")
        self.share = QCheckBox("Allow screenshots and window titles to be sent to the selected provider")
        self.share.setEnabled(False)
        self.capture.toggled.connect(self.share.setEnabled)
        self.capture.toggled.connect(lambda checked: self.share.setChecked(False) if not checked else None)
        layout.addWidget(self.capture)
        layout.addWidget(self.share)
        detail = QLabel("To carry out tasks, AeroPilot takes screenshots of your whole desktop and sends "
                        "them to the provider you choose, which may be a cloud service. Anything visible "
                        "on screen is included. Both boxes are off until you tick them, and most tasks "
                        "will not run without them.")
        detail.setWordWrap(True)
        layout.addWidget(detail)
        layout.addStretch()
        self.addPage(observation)

    def accept(self):
        definition = PROVIDERS.get(self.provider.currentText())
        self.result_settings = replace(self.original, provider=definition.name, endpoint=definition.endpoint,
            model=definition.default_model if definition.name == "Local commands" else "", capture_enabled=self.capture.isChecked(),
            send_screen=self.share.isChecked(), vision_transport="Per step")
        super().accept()
