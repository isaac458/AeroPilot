"""Run cancellable provider work outside the single desktop action lane."""
import queue
import threading


class Cancellation:
    def __init__(self):
        self.event = threading.Event()
        self.lock = threading.Lock()
        self.callbacks = []

    @staticmethod
    def _close(callback):
        def close():
            try:
                callback()
            except Exception:
                pass
        threading.Thread(target=close, daemon=True).start()

    def register(self, callback):
        with self.lock:
            if self.event.is_set():
                self._close(callback)
            else:
                self.callbacks.append(callback)

    def cancel(self):
        with self.lock:
            self.event.set()
            callbacks, self.callbacks = self.callbacks, []
        for callback in callbacks:
            self._close(callback)


class ProviderRequest:
    def __init__(self, provider, goal, observation, history, attachments, on_message):
        self.cancel = Cancellation()
        self.results = queue.Queue(maxsize=1)

        def message(value):
            if not self.cancel.event.is_set():
                on_message(value)

        def run():
            try:
                result = provider.decide(goal, observation, list(history), attachments,
                                         message, cancel=self.cancel)
                self.results.put((result, None))
            except Exception as exc:
                self.results.put((None, exc))

        self.thread = threading.Thread(target=run, daemon=True)
        self.thread.start()

    def wait(self, control):
        try:
            while True:
                control.check_active()
                try:
                    value, error = self.results.get(timeout=0.04)
                except queue.Empty:
                    continue
                control.check_active()
                if error:
                    raise error
                return value
        except BaseException:
            self.cancel.cancel()
            raise


class StreamingProviderRequest:
    """Stream parsed command lines out of the provider as each newline arrives."""

    def __init__(self, provider, goal, observation, history, attachments, on_message):
        self.cancel = Cancellation()
        self.lines = queue.Queue()
        self._done = object()
        self._error = None

        def message(value):
            if not self.cancel.event.is_set():
                on_message(value)

        def on_line(parsed):
            if not self.cancel.event.is_set():
                self.lines.put(parsed)

        def run():
            try:
                provider.decide_stream(
                    goal, observation, list(history), attachments,
                    on_line=on_line, on_message=message, cancel=self.cancel,
                )
            except Exception as exc:
                self._error = exc
            finally:
                self.lines.put(self._done)

        self.thread = threading.Thread(target=run, daemon=True)
        self.thread.start()

    def iter_items(self, control):
        """Yield parsed command tuples until stream completes or cancels."""
        try:
            while True:
                control.check_active()
                try:
                    item = self.lines.get(timeout=0.03)
                except queue.Empty:
                    continue
                control.check_active()
                if item is self._done:
                    if self._error is not None:
                        raise self._error
                    return
                yield item
        except BaseException:
            self.cancel.cancel()
            raise

    def stop(self):
        self.cancel.cancel()
