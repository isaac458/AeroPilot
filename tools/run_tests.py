"""Run the tests, printing each failure at once; a test stuck for 60s prints where and stops."""
import faulthandler
import os
import sys
import unittest

sys.path.insert(0, os.getcwd())
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
log = open(sys.argv[1], "w", encoding="utf-8")


def say(text):
    log.write(text + "\n")
    log.flush()


class Result(unittest.TestResult):
    count = 0

    def startTest(self, test):
        super().startTest(test)
        self.count += 1
        say(f"RUN {test.id()}")
        faulthandler.dump_traceback_later(60, exit=True, file=log)

    def stopTest(self, test):
        faulthandler.cancel_dump_traceback_later()
        super().stopTest(test)

    def addFailure(self, test, err):
        super().addFailure(test, err)
        say(f"FAIL {test.id()}\n{self.failures[-1][1]}")

    def addError(self, test, err):
        super().addError(test, err)
        say(f"ERROR {test.id()}\n{self.errors[-1][1]}")

    def addSubTest(self, test, subtest, err):
        super().addSubTest(test, subtest, err)
        if err:
            say(f"FAIL {subtest.id()}\n{self._exc_info_to_string(err, test)}")


def block_popups():
    """A message box would wait for a click forever: answer No and record it."""
    def no(*args, **kwargs):
        say("POPUP " + " | ".join(a for a in args if isinstance(a, str))[:300])
        return False

    try:
        from PySide6.QtWidgets import QMessageBox
        for name in ("warning", "question", "information", "critical"):
            setattr(QMessageBox, name, lambda *a, **k: (no(*a), QMessageBox.StandardButton.No)[1])
        QMessageBox.exec = lambda self: (no(self.text()), QMessageBox.StandardButton.No)[1]
    except ImportError:
        pass
    for module, name in (("agent.office_com", "ask"), ("agent.integrations", "info")):
        try:
            setattr(__import__(module, fromlist=[name]), name, no)
        except ImportError:
            pass


block_popups()
result = Result()
unittest.defaultTestLoader.discover("tests").run(result)
say(f"DONE ran={result.count} failures={len(result.failures)} errors={len(result.errors)}")
log.close()
print("DONE", result.count, len(result.failures), len(result.errors))
os._exit(0)
