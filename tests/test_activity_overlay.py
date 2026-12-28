import os
import sys
import unittest
from unittest.mock import Mock

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from PySide6.QtCore import QRect, QAbstractAnimation, Qt
from PySide6.QtGui import QPixmap
from PySide6.QtWidgets import QApplication
from ui.activity_capsule import ActivityCapsule
from ui.edge_glow import EdgeGlow
from ui.overlay import match_screens, map_physical_points, ScreenMark, AnswerCard, OverlayManager
from ui.edge_glow import EdgeGlowManager
from ui.capture import exclude_from_capture, prepare_translucent_window


class OverlayExperienceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def test_translucency_is_set_before_native_window_creation(self):
        calls = []

        class NativeWindowProbe:
            def setAttribute(self, attribute, enabled):
                calls.append(("attribute", attribute, enabled))

            def winId(self):
                calls.append(("native",))
                return 123

        with unittest.mock.patch("ui.capture.exclude_from_capture", return_value=True):
            self.assertTrue(prepare_translucent_window(NativeWindowProbe()))
        self.assertEqual([call[0] for call in calls], ["attribute", "native"])
        self.assertIs(calls[0][1], Qt.WidgetAttribute.WA_TranslucentBackground)
        self.assertTrue(calls[0][2])

    def test_capsule_state_and_compact_expanded_controls(self):
        screen = Mock()
        screen.availableGeometry.return_value = QRect(-1920, 0, 1920, 1080)
        capsule = ActivityCapsule(screen, QPixmap(24, 24))
        capsule.show()
        self.assertFalse(capsule.workspace.isVisible())
        self.assertTrue(capsule.pause.isVisible())
        self.assertTrue(capsule.stop.isVisible())
        capsule.set_state("approval")
        self.assertEqual(capsule.state_label.text(), "Waiting for approval")
        capsule.toggle_expanded()
        self.assertTrue(capsule.expanded)
        self.assertTrue(capsule.pause.isVisible())
        capsule.set_state("Acting", paused=True)
        self.assertEqual(capsule.state_label.text(), "Paused")
        self.assertEqual(capsule.pause.text(), "Resume")
        capsule.set_state("Recovering")
        self.assertEqual(capsule.state_label.text(), "Recovering")
        capsule.close()

    def test_screen_matching_handles_negative_origins(self):
        screen = Mock()
        screen.name.return_value = "DISPLAY2"
        screen.geometry.return_value = QRect(-1280, 0, 1280, 1024)
        screen.devicePixelRatio.return_value = 1.0
        pairs = match_screens([screen], {"display2": (-1280, 0, 0, 1024)})
        self.assertEqual(pairs, [(screen, (-1280, 0, 0, 1024))])

    def test_screen_matching_handles_mixed_dpi_and_negative_origin(self):
        screen = Mock()
        screen.name.return_value = "DISPLAY3"
        screen.geometry.return_value = QRect(-1707, 0, 1707, 960)
        screen.devicePixelRatio.return_value = 1.5
        pairs = match_screens([screen], {"DISPLAY3": (-2560, 0, 0, 1440)})
        self.assertEqual(pairs, [(screen, (-2560, 0, 0, 1440))])
        start, end = map_physical_points((-1840, 150, -1120, 450), pairs[0][1], screen.geometry())
        self.assertAlmostEqual(start.x(), 480, delta=0.25)
        self.assertAlmostEqual(start.y(), 100, delta=0.25)
        self.assertAlmostEqual(end.x(), 960, delta=0.25)
        self.assertAlmostEqual(end.y(), 300, delta=0.25)

    def test_annotation_window_is_topmost_click_through_and_capture_excluded(self):
        screen = self.app.primaryScreen()
        geometry = screen.geometry()
        physical = (geometry.x(), geometry.y(), geometry.x() + geometry.width(),
                    geometry.y() + geometry.height())
        mark = ScreenMark(screen, physical,
                          (geometry.x() + 20, geometry.y() + 20,
                           geometry.x() + 80, geometry.y() + 60),
                          "Click", "box", motion=False)
        try:
            flags = mark.windowFlags()
            self.assertTrue(flags & Qt.WindowType.WindowStaysOnTopHint)
            self.assertTrue(flags & Qt.WindowType.WindowTransparentForInput)
            self.assertTrue(flags & Qt.WindowType.WindowDoesNotAcceptFocus)
            with unittest.mock.patch("ui.overlay.exclude_from_capture") as exclude:
                mark.show()
                self.app.processEvents()
                exclude.assert_called_once_with(mark)
        finally:
            mark.close()
            mark.deleteLater()

    @unittest.skipUnless(sys.platform == "win32", "Windows capture-affinity API only")
    def test_native_capture_affinity_is_set_on_transparent_annotation(self):
        if self.app.platformName() == "offscreen":
            self.skipTest("Qt's offscreen platform does not create a native Windows HWND")
        screen = self.app.primaryScreen()
        geometry = screen.geometry()
        physical = (geometry.x(), geometry.y(), geometry.x() + geometry.width(),
                    geometry.y() + geometry.height())
        mark = ScreenMark(screen, physical,
                          (geometry.x() + 12, geometry.y() + 12,
                           geometry.x() + 70, geometry.y() + 50),
                          "Capture test", "box", motion=False)
        try:
            mark.show()
            self.app.processEvents()
            self.assertTrue(exclude_from_capture(mark))
        finally:
            mark.close()
            mark.deleteLater()

    def test_overlay_reflows_annotations_after_screen_geometry_change(self):
        manager = OverlayManager(self.app)
        manager._annotations = ((10, 20, 80, 60, "Click", "box", "accent", 1),)
        manager._answer_text = "Target"
        manager._keep = True
        try:
            with unittest.mock.patch.object(manager, "show_guide") as show_guide:
                manager._refresh_for_screen_change()
                show_guide.assert_called_once_with(manager._annotations, "Target", keep=True)
        finally:
            manager.clear()

    def test_answer_card_is_excluded_from_capture(self):
        card = AnswerCard(self.app.primaryScreen(), "A short status")
        try:
            with unittest.mock.patch("ui.overlay.exclude_from_capture") as exclude:
                card.show()
                self.app.processEvents()
                exclude.assert_called_once_with(card)
        finally:
            card.close()
            card.deleteLater()

    def test_guide_does_not_leave_an_answer_card_when_no_mark_is_visible(self):
        manager = OverlayManager(self.app)
        try:
            with unittest.mock.patch.object(manager, "show_many", return_value=0):
                count = manager.show_guide(
                    [(20, 20, 80, 80, "Missing target", "circle", "accent", 1)],
                    answer_text="This should not look like a successful mark.",
                    keep=True,
                )
            self.assertEqual(count, 0)
            self.assertIsNone(manager.answer_card)
        finally:
            manager.clear()

    def test_edge_glow_rebuilds_for_current_screen_topology(self):
        manager = EdgeGlowManager(self.app)
        try:
            manager.update(True, paused=False, motion=False, state="Thinking")
            state = manager.state
            self.assertEqual(len(manager.windows), len(self.app.screens()))
            manager._refresh_screens()
            self.assertEqual(manager.state, state)
            self.assertEqual(len(manager.windows), len(self.app.screens()))
        finally:
            manager.clear()

    def test_reduced_motion_is_applied_to_capsule_by_state_only(self):
        screen = Mock()
        screen.availableGeometry.return_value = QRect(0, 0, 800, 600)
        capsule = ActivityCapsule(screen, QPixmap(24, 24))
        capsule.set_state("Stopped")
        self.assertEqual(capsule.state_label.text(), "Stopped")
        self.assertIn("#8A8A8A", capsule.indicator.styleSheet())
        capsule.close()

    def test_edge_glow_stops_pulsing_when_motion_is_reduced_or_paused(self):
        glow = EdgeGlow(self.app.primaryScreen())
        glow.set_state(paused=False, motion=False)
        self.assertNotEqual(glow.pulse.state(), QAbstractAnimation.State.Running)
        self.assertEqual(glow.strength, 1.0)
        glow.set_state(paused=True, motion=True)
        self.assertNotEqual(glow.pulse.state(), QAbstractAnimation.State.Running)
        self.assertEqual(glow.color.name(), "#e8a33d")
        glow.close()


if __name__ == "__main__":
    unittest.main()
