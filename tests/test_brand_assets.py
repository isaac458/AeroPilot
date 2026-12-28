"""Regression tests for the shared AeroPilot brand identity."""
import os
import unittest
from pathlib import Path

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from PySide6.QtCore import QSize
from PySide6.QtWidgets import QApplication

from ui.icons import ASSETS, brand_icon, brand_pixmap
from ui.floating_bar import FloatingBar
from ui.widgets import PreviewDialog


class BrandAssetTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def test_source_logo_and_multisize_windows_icon_are_present(self):
        self.assertTrue((ASSETS / "aeropilot-logo.svg").is_file())
        self.assertTrue((ASSETS / "aeropilot-logo.png").is_file())
        icon_path = Path(__file__).resolve().parents[1] / "packaging" / "AeroPilot.ico"
        self.assertTrue(icon_path.is_file())
        self.assertEqual(set(brand_icon().availableSizes()),
                         {QSize(16, 16), QSize(32, 32), QSize(48, 48), QSize(256, 256)})

    def test_logo_renders_at_sidebar_size(self):
        self.assertEqual(brand_pixmap(28).size(), QSize(28, 28))
        self.assertFalse(brand_pixmap(28).isNull())

    def test_preview_dialog_and_compact_menu_use_branding(self):
        dialog = PreviewDialog()
        bar = FloatingBar()
        try:
            self.assertFalse(dialog.windowIcon().isNull())
            self.assertEqual(bar.menu_button.iconSize(), QSize(44, 34))
            self.assertIsNotNone(bar.menu_button.menu())
            self.assertFalse(bar.menu_button.icon().isNull())
        finally:
            dialog.close()
            bar.close()


if __name__ == "__main__":
    unittest.main()
