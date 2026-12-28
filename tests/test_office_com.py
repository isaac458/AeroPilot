import tempfile
import unittest
from pathlib import Path
from unittest import mock

from agent import office_com


class OfficeComTests(unittest.TestCase):
    def setUp(self):
        office_com._REFUSED.clear()
        path = Path(tempfile.mkdtemp()) / "integrations.json"
        patcher = mock.patch.object(office_com, "consent_file", lambda: path)
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_refusal_never_opens_the_program(self):
        with mock.patch.object(office_com, "ask", return_value=False) as ask, \
                mock.patch.object(office_com, "application") as app:
            for _ in range(2):
                self.assertTrue(office_com.call("word_write", {"text": "x"})["isError"])
            app.assert_not_called()
            ask.assert_called_once()

    def test_consent_is_asked_once(self):
        with mock.patch.object(office_com, "ask", return_value=True) as ask:
            self.assertTrue(office_com.allowed("excel"))
            self.assertTrue(office_com.allowed("excel"))
            ask.assert_called_once()

    def test_formula_that_leaves_the_workbook_is_refused(self):
        with mock.patch.object(office_com, "allowed", return_value=True), \
                mock.patch.object(office_com, "application") as app:
            for bad in ("=cmd|'/c calc'!A1", '=WEBSERVICE("http://x")'):
                out = office_com.call("excel_write", {"cell": "A1", "rows": [[bad]]})
                self.assertTrue(out["isError"], bad)
            app.assert_not_called()

    def test_replacing_cells_needs_a_yes(self):
        app = mock.MagicMock()
        app.WorksheetFunction.CountA.return_value = 3
        start = app.ActiveSheet.Range.return_value.Cells.return_value
        start.Row = start.Column = 1
        with mock.patch.object(office_com, "allowed", return_value=True), \
                mock.patch.object(office_com, "application", return_value=app), \
                mock.patch.object(office_com, "ask", return_value=False):
            out = office_com.call("excel_write", {"cell": "A1", "rows": [["1"]]})
        self.assertIn("PermissionError", out["content"][0]["text"])
