import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from app.lifecycle import Lifecycle


@unittest.skipUnless(os.name == "nt", "Windows application journal")
class LifecycleTests(unittest.TestCase):
    def test_recovers_only_opted_in_conversation(self):
        with tempfile.TemporaryDirectory() as directory:
            script = ("from app.lifecycle import Lifecycle; import os,sys; "
                      "l=Lifecycle(True,sys.argv[1]); l.start(); "
                      "l.record(['User: hello']); os._exit(0)")
            subprocess.run([sys.executable, "-c", script, directory], check=True)
            lifecycle = Lifecycle(True, directory)
            lifecycle.start()
            try:
                self.assertTrue(lifecycle.crashed)
                self.assertEqual(lifecycle.previous_history, ["User: hello"])
                lifecycle.set_recovery(False)
                self.assertFalse((Path(directory) / "recovery.json").exists())
            finally:
                lifecycle.finish()
            self.assertFalse((Path(directory) / "running.flag").exists())

    def test_second_instance_does_not_write_journal(self):
        with tempfile.TemporaryDirectory() as directory:
            first, second = Lifecycle(True, directory), Lifecycle(True, directory)
            first.start()
            try:
                second.start()
                self.assertIsNone(second.lock)
            finally:
                second.finish()
                first.finish()
