"""Small bounded retry and action-loop policy for task execution."""
from collections import Counter


class RecoveryPolicy:
    def __init__(self, retry_limit=2, repeat_limit=3):
        self.retry_limit = max(0, min(5, int(retry_limit)))
        self.repeat_limit = max(2, int(repeat_limit))
        self.retries = 0
        self.actions = Counter()

    def retry(self):
        if self.retries >= self.retry_limit:
            return False
        self.retries += 1
        return True

    def recovered(self):
        self.retries = 0

    def repeated(self, signature):
        self.actions[signature] += 1
        return self.actions[signature] >= self.repeat_limit

    def progress(self):
        self.actions.clear()
