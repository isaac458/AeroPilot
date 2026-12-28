"""Offscreen checks for the workspace components."""
import os
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from PySide6.QtCore import Qt
from PySide6.QtSvg import QSvgRenderer
from PySide6.QtWidgets import QApplication, QComboBox
from app.settings import Settings
from ui.design import accent, set_accent, accent_colors
from ui.icons import ASSETS, icon
from ui.theme import stylesheet
from ui.task_progress import TaskProgress
from ui.widgets import ChatView, PlanList, TimelineView, Waveform, rich_text, text_direction


class WorkspaceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def test_theme_preferences(self):
        css = stylesheet(Settings(accent="Ocean"))
        self.assertEqual(accent(), accent_colors("Ocean")[0])
        self.assertIn(accent_colors("Ocean")[0], css)
        self.assertNotIn("$accent", css)
        set_accent("Indigo")

    def test_new_workspace_selects_desktop_but_explicit_refresh_can_clear_it(self):
        from ui.main_window import MainWindow
        target = QComboBox()
        settings = Settings()
        window = SimpleNamespace(target=target, settings=settings,
                                 selection_changed=Mock())
        with patch("ui.main_window.windows", return_value=[]):
            MainWindow.refresh_windows(window)
            self.assertEqual(target.currentData(), 0)
            self.assertEqual(target.currentText(), "Desktop · all displays")
            MainWindow.refresh_windows(window, clear_selection=True)
        self.assertIsNone(target.currentData())
        self.assertEqual(target.currentText(), "Select a window or Desktop")
        target.close()

    def test_all_svg_icons_render(self):
        assets = sorted(ASSETS.glob("*.svg"))
        self.assertTrue(assets)
        for asset in assets:
            with self.subTest(icon=asset.stem):
                self.assertTrue(QSvgRenderer(str(asset)).isValid())
                image = icon(asset.stem).pixmap(24, 24).toImage()
                self.assertFalse(image.isNull())
                self.assertTrue(any(image.pixelColor(x, y).alpha()
                                    for x in range(image.width())
                                    for y in range(image.height())))

    def test_text_and_direction(self):
        self.assertEqual(text_direction("مرحبا English"), Qt.LayoutDirection.RightToLeft)
        self.assertEqual(text_direction("English مرحبا"), Qt.LayoutDirection.LeftToRight)
        self.assertIn("&lt;example&gt;", rich_text("<example>"))

    def test_conversation_and_resize(self):
        view = ChatView()
        view.resize(520, 360)
        view.welcome(True)
        self.assertIsNotNone(view.welcome_widget)
        view.append_message("AeroPilot", "A useful response with enough text to wrap.")
        self.assertIsNone(view.welcome_widget)
        self.assertEqual(len(view.bubbles), 1)
        view.clear()
        self.assertFalse(view.bubbles)
        view.close()

    def test_plan_and_timeline(self):
        plan = PlanList()
        plan.motion = False
        plan.set_plan(["Observe", "Review"])
        plan.set_plan(["Observe", "Review"])
        self.assertEqual(plan.count(), 2)
        plan.clear()
        self.assertEqual(plan.count(), 0)
        timeline = TimelineView()
        timeline.motion = False
        timeline.update_step(1, "Open window", "running", "")
        timeline.update_step(1, "Open window", "completed", "Verified")
        self.assertEqual(len(timeline.rows), 1)
        self.assertEqual(timeline.rows[1].state.text(), "Completed")
        timeline.reset()
        self.assertFalse(timeline.rows)
        plan.close()
        timeline.close()

    def test_waveform_uses_received_levels(self):
        wave = Waveform()
        wave.set_level(1800)
        self.assertTrue(wave.active)
        self.assertGreater(wave.levels[-1], 0)
        wave.reset()
        self.assertFalse(wave.active)
        self.assertFalse(any(wave.levels))
        wave.close()

    def test_task_progress_reports_wait_and_pause(self):
        now = [10.0]
        progress = TaskProgress(clock=lambda: now[0])
        progress.begin("Gemini")
        progress.set_phase("Thinking")
        now[0] = 257.0
        progress.refresh()
        self.assertEqual(progress.title.text(), "Waiting for Gemini")
        self.assertEqual(progress.elapsed.text(), "Elapsed 04:07")
        progress.set_paused(True)
        self.assertEqual(progress.title.text(), "Task paused")
        progress.set_phase("Acting")
        self.assertEqual(progress.title.text(), "Task paused")
        progress.set_paused(False)
        self.assertEqual(progress.title.text(), "Performing a step")
        progress.end()
        self.assertFalse(progress.timer.isActive())
        progress.close()

    def test_timeline_distinguishes_waiting_from_idle(self):
        timeline = TimelineView()
        timeline.set_activity(True)
        self.assertEqual(timeline.empty_title.text(), "Task in progress")
        timeline.set_activity(True, paused=True)
        self.assertEqual(timeline.empty_title.text(), "Task paused")
        timeline.reset()
        self.assertEqual(timeline.empty_title.text(), "No active task")
        timeline.close()

