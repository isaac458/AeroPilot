import os
import unittest
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from PySide6.QtGui import QPixmap
from PySide6.QtWidgets import QApplication
from app.settings import Settings
from ui.activity_capsule import ActivityCapsule
from ui.first_run import SetupWizard


class NewWorkspaceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def test_setup_requires_explicit_observation_choices(self):
        wizard = SetupWizard(Settings())
        self.assertFalse(wizard.capture.isChecked())
        self.assertFalse(wizard.share.isEnabled())
        wizard.capture.setChecked(True)
        wizard.share.setChecked(True)
        wizard.accept()
        self.assertTrue(wizard.result_settings.capture_enabled)
        self.assertTrue(wizard.result_settings.send_screen)
        wizard.close()

    def test_capsule_state_and_controls(self):
        emblem = QPixmap(22, 22)
        emblem.fill()
        capsule = ActivityCapsule(self.app.primaryScreen(), emblem)
        capsule.set_state("Thinking")
        self.assertEqual(capsule.state_label.text(), "Thinking")
        capsule.toggle_expanded()
        self.assertTrue(capsule.expanded)
        capsule.set_state("Acting", paused=True)
        self.assertEqual(capsule.state_label.text(), "Paused")
        self.assertEqual(capsule.pause.text(), "Resume")
        capsule.close()
