"""Offline unit tests for zero-dependency Word (.docx) and Excel (.xlsx) generators and callout overlays."""
from pathlib import Path
from tempfile import TemporaryDirectory
import math
import unittest
from unittest.mock import Mock, patch
import zipfile

from PySide6.QtWidgets import QApplication
from PySide6.QtCore import QRectF, Qt

from agent.live_agent import LiveAgent
from app.settings import Settings
from computer.office_tools import create_excel_workbook, create_word_document

_APP = QApplication.instance() or QApplication([])


class OfficeAndOverlayTests(unittest.TestCase):
    def test_create_word_document_generates_valid_rtl_docx(self):
        with TemporaryDirectory() as tmp:
            out = create_word_document(
                "الحرب العالمية الثانية",
                sections=[
                    {"heading": "المقدمة", "body": "اندلعت الحرب عام 1939.\n- سبب رئيسي: التوسع العسكري"},
                    {"heading": "النتائج", "body": "انتهت الحرب عام 1945 بتأسيس الأمم المتحدة."},
                ],
                output_dir=Path(tmp),
            )
            self.assertTrue(out.is_file())
            self.assertEqual(out.suffix, ".docx")
            with zipfile.ZipFile(out) as zf:
                names = set(zf.namelist())
                self.assertIn("word/document.xml", names)
                self.assertIn("word/styles.xml", names)
                doc_xml = zf.read("word/document.xml").decode("utf-8")
                self.assertIn("الحرب العالمية الثانية", doc_xml)
                self.assertIn("w:bidi", doc_xml)
                self.assertIn("Heading1", doc_xml)
                self.assertIn("Heading2", doc_xml)
                self.assertIn("• سبب رئيسي", doc_xml)

    def test_create_excel_workbook_generates_valid_xlsx_with_formulas(self):
        with TemporaryDirectory() as tmp:
            out = create_excel_workbook(
                "ميزانية شهرية",
                headers=["البند", "المبلغ"],
                rows=[["إيجار", 500], ["طعام", 300], ["المجموع", "=SUM(B2:B3)"]],
                sheet_name="الميزانية",
                output_dir=Path(tmp),
            )
            self.assertTrue(out.is_file())
            self.assertEqual(out.suffix, ".xlsx")
            with zipfile.ZipFile(out) as zf:
                names = set(zf.namelist())
                self.assertIn("xl/workbook.xml", names)
                self.assertIn("xl/worksheets/sheet1.xml", names)
                sheet_xml = zf.read("xl/worksheets/sheet1.xml").decode("utf-8")
                self.assertIn('rightToLeft="1"', sheet_xml)
                self.assertIn("<v>500</v>", sheet_xml)
                self.assertIn("<f>SUM(B2:B3)</f>", sheet_xml)

    def test_live_agent_routes_office_tools_and_expands_point_draw_circle(self):
        with TemporaryDirectory() as tmp:
            with patch("agent.live_agent.DesktopDriver"):
                agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True),
                                  Mock(), parent=_APP)
            fake_doc = Path(tmp) / "doc.docx"
            fake_xlsx = Path(tmp) / "sheet.xlsx"
            with patch("agent.live_agent.create_word_document", return_value=fake_doc) as doc_mock, \
                 patch("agent.live_agent.open_office_file") as open_mock:
                res = agent.handle_tool("create_document", {
                    "title": "Research",
                    "sections": [{"heading": "Intro", "body": "Details"}],
                })
            self.assertTrue(res["ok"])
            self.assertTrue(res["opened"])
            doc_mock.assert_called_once()
            open_mock.assert_called_once_with(fake_doc)

            with patch("agent.live_agent.create_excel_workbook", return_value=fake_xlsx) as xl_mock, \
                 patch("agent.live_agent.open_office_file"):
                res_xl = agent.handle_tool("create_spreadsheet", {
                    "title": "Budget",
                    "headers": ["Item", "Cost"],
                    "rows": [["Food", "100"], ["Total", "=SUM(B2:B2)"]],
                })
            self.assertTrue(res_xl["ok"])
            self.assertEqual(xl_mock.call_args.args[2][0][1], 100)
            self.assertEqual(xl_mock.call_args.args[2][1][1], "=SUM(B2:B2)")

            # Point-only draw expands automatically into a circle around (x, y)
            emitted = []
            def fake_draw(req):
                emitted.append(req)
                req["respond"](True)
            agent.draw_requested.connect(fake_draw)
            from agent.contracts import Bounds, Observation
            obs = Observation(0, "Desktop", Bounds(0, 0, 1000, 1000), b"", bytes([1] * (128 * 96)), [])
            with patch.object(agent, "_fresh", return_value=obs):
                draw_res = agent.handle_tool("draw", {"x": 500, "y": 500, "label": "هذا زر التصدير في Blockbench"})
            self.assertTrue(draw_res["ok"])
            self.assertEqual(emitted[0]["style"], "circle")
            self.assertLess(emitted[0]["x"], emitted[0]["x2"])
            self.assertLess(emitted[0]["y"], emitted[0]["y2"])

    def test_overlay_circle_geometry_and_smart_callout_placement(self):
        from ui.overlay import ScreenMark

        screen = _APP.primaryScreen()
        physical = (0, 0, screen.geometry().width(), screen.geometry().height())
        sw, sh = screen.geometry().width(), screen.geometry().height()

        # Circumscribing circle is always a true square (width == height) centered on target.
        mark_left = ScreenMark(screen, physical, (120, 200, 240, 240), "شرح زر التصدير", "circle", motion=False)
        try:
            shape = mark_left._shape_rect()
            self.assertAlmostEqual(shape.width(), shape.height(), places=2)
            self.assertGreaterEqual(shape.width(), 120.0)
            badge = mark_left._badge_rect()
            self.assertGreaterEqual(badge.left(), shape.right())
            self.assertFalse(badge.intersects(shape))
            c1, c2 = mark_left._connector_points(shape, badge)
            self.assertAlmostEqual(c1.x(), shape.right(), places=2)
            self.assertAlmostEqual(c2.x(), badge.left(), places=2)
        finally:
            mark_left.close()
            mark_left.deleteLater()

        # Target near right edge flips callout card to the left side without clipping.
        mark_right = ScreenMark(screen, physical, (sw - 90, 200, sw - 20, 240), "زر الحافة اليمنى", "circle", motion=False)
        try:
            shape_r = mark_right._shape_rect()
            badge_r = mark_right._badge_rect()
            self.assertLessEqual(badge_r.right(), shape_r.left())
            self.assertGreaterEqual(badge_r.left(), 8.0)
            self.assertLessEqual(badge_r.right(), sw - 8.0)
            self.assertLessEqual(badge_r.bottom(), sh - 8.0)
        finally:
            mark_right.close()
            mark_right.deleteLater()

    def test_target_arrow_starts_outside_and_tips_at_control_edge(self):
        from agent.contracts import Bounds
        from agent.live_agent import arrow_to_element

        rect = (400, 300, 500, 350)
        start_x, start_y, tip_x, tip_y = arrow_to_element(rect, Bounds(0, 0, 1000, 800))
        self.assertFalse(400 <= start_x <= 500 and 300 <= start_y <= 350)
        self.assertTrue(394 <= tip_x <= 506)
        self.assertTrue(294 <= tip_y <= 356)
        self.assertLess(math.hypot(tip_x - 450, tip_y - 325), 70)

    def test_ambiguous_named_target_does_not_draw_a_guess(self):
        from agent.contracts import Bounds, Observation

        with patch("agent.live_agent.DesktopDriver"):
            agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True),
                              Mock(), parent=_APP)
        agent.stream = None
        obs = Observation(0, "Editor", Bounds(0, 0, 1000, 800), b"", b"", [
            {"id": 1, "name": "Delete", "type": "Button", "x": 100, "y": 200,
             "rect": (80, 180, 120, 220)},
            {"id": 2, "name": "Delete", "type": "Button", "x": 300, "y": 200,
             "rect": (280, 180, 320, 220)},
        ])
        requests = []
        agent.draw_requested.connect(requests.append)
        with patch.object(agent, "_fresh", return_value=obs):
            result = agent._draw({"target": "Delete", "style": "circle", "answer": "Delete"})
        self.assertFalse(result["ok"])
        self.assertEqual(result["status"], "ambiguous")
        self.assertEqual(requests, [])

    def test_answer_card_scrolls_long_explanations_and_can_be_copied_or_closed(self):
        from PySide6.QtCore import QPoint
        from PySide6.QtGui import QGuiApplication
        from ui.overlay import AnswerCard

        screen = _APP.primaryScreen()
        text = "# خطوات الحذف\n" + "\n".join(
            f"{i}. افتح القائمة ثم اختر الأمر المناسب واحذف العنصر رقم {i}." for i in range(1, 35)
        )
        g = screen.geometry()
        target = QRectF(g.center().x() - 25, g.center().y() - 18, 50, 36)
        card = AnswerCard(screen, text, near_rect=target)
        try:
            self.assertGreater(card.max_scroll, 0)
            self.assertEqual(card.text, text)
            self.assertFalse(card.windowFlags() & Qt.WindowType.WindowTransparentForInput)
            self.assertFalse(QRectF(card.geometry()).intersects(target))

            class Wheel:
                def angleDelta(self):
                    return QPoint(0, -120)

                def accept(self):
                    self.accepted = True

            card.wheelEvent(Wheel())
            self.assertGreater(card.scroll_offset, 0)
            card.copy_button.click()
            self.assertEqual(QGuiApplication.clipboard().text(), text)
            dismissed = []
            card.dismissed.connect(lambda: dismissed.append(True))
            card.close_button.click()
            self.assertEqual(dismissed, [True])
        finally:
            card.close()
            card.deleteLater()

    def test_callout_avoids_another_target_when_room_is_available(self):
        from ui.overlay import ScreenMark
        screen = _APP.primaryScreen()
        geometry = screen.geometry()
        physical = (geometry.x(), geometry.y(), geometry.x() + geometry.width(),
                    geometry.y() + geometry.height())
        target = (geometry.x() + 220, geometry.y() + 220,
                  geometry.x() + 270, geometry.y() + 260)
        mark = ScreenMark(screen, physical, target, "تحديد العنصر", "box", motion=False)
        try:
            obstacle = QRectF(geometry.width() / 2 - 100, geometry.height() / 2 - 100, 230, 180)
            mark.avoid_rects = [obstacle]
            badge = mark._badge_rect()
            self.assertFalse(badge.intersects(obstacle))
        finally:
            mark.close()
            mark.deleteLater()

    def test_draw_target_rect_multi_items_answer_card_keep_and_clear(self):
        from agent.contracts import Bounds, Observation
        from ui.overlay import OverlayManager

        with patch("agent.live_agent.DesktopDriver"):
            agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True),
                              Mock(), parent=_APP)
        obs = Observation(
            0, "Blockbench", Bounds(0, 0, 1000, 1000), b"", bytes([1] * (128 * 96)),
            [
                {"id": 0, "name": "Export", "type": "Button", "x": 120, "y": 80, "rect": (90, 60, 150, 100)},
                {"id": 1, "name": "Save", "type": "Button", "x": 220, "y": 80, "rect": (190, 60, 250, 100)},
            ],
        )
        emitted = []
        def capture(req):
            emitted.append(req)
            req["respond"](len(req.get("items", ())) or 1)
        agent.draw_requested.connect(capture)

        with patch.object(agent, "_fresh", return_value=obs):
            res = agent.handle_tool("draw", {
                "items": [
                    {"target": "Export", "label": "زر التصدير", "style": "circle", "number": 1},
                    {"target": "Save", "label": "حفظ", "style": "box", "number": 2},
                    {"target": "Export", "label": "اتجاه العنصر", "style": "arrow", "number": 3},
                ],
                "answer": "1. اضغط التصدير\n2. ثم احفظ المشروع",
                "keep": True,
            })
        self.assertTrue(res["ok"])
        self.assertEqual(res["count"], 3)
        self.assertEqual((emitted[0]["items"][0]["x"], emitted[0]["items"][0]["x2"]), (90, 150))
        self.assertEqual((emitted[0]["items"][1]["x"], emitted[0]["items"][1]["x2"]), (190, 250))
        self.assertEqual(
            (emitted[0]["items"][2]["x"], emitted[0]["items"][2]["y"],
             emitted[0]["items"][2]["x2"], emitted[0]["items"][2]["y2"]),
            (240, 154, 156, 102),
        )
        self.assertTrue(emitted[0]["keep"])
        self.assertIn("التصدير", emitted[0]["answer"])

        clr = agent.handle_tool("draw", {"clear": True})
        self.assertTrue(clr["ok"])
        self.assertTrue(clr["cleared"])
        self.assertTrue(emitted[1]["clear"])

        mgr = OverlayManager(_APP)
        try:
            with patch.object(mgr, "show_many", return_value=1):
                count = mgr.show_guide(
                    [(90, 60, 150, 100, "تصدير", "circle", "accent", 1)],
                    answer_text="شرح خطوة بخطوة",
                    keep=True,
                )
            self.assertEqual(count, 1)
            self.assertIsNotNone(mgr.answer_card)
            self.assertFalse(mgr.timer.isActive())
            mgr.clear()
            self.assertIsNone(mgr.answer_card)
            self.assertEqual(len(mgr.marks), 0)
        finally:
            mgr.clear()

    def test_draw_does_not_report_success_when_requested_mark_is_not_visible(self):
        from agent.contracts import Bounds, Observation

        with patch("agent.live_agent.DesktopDriver"):
            agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True),
                              Mock(), parent=_APP)
        agent.stream = None
        obs = Observation(0, "Desktop", Bounds(0, 0, 1000, 800), b"", b"", [])

        def not_visible(request):
            request["respond"](0)

        agent.draw_requested.connect(not_visible)
        with patch.object(agent, "_fresh", return_value=obs):
            result = agent._draw({"x": 400, "y": 400, "style": "circle", "answer": "A guide"})
        self.assertFalse(result["ok"])
        self.assertFalse(result["annotated"])
        self.assertFalse(result["answer_shown"])
        self.assertEqual(result["count"], 0)


if __name__ == "__main__":
    unittest.main()
