"""AeroPilot's OpenSkydive Live shell with Windows-MCP for delegated workflows."""

import logging
import time

from PySide6.QtCore import QObject, QTimer, Signal
from PySide6.QtWidgets import QMessageBox

from agent import tutor
from agent.live_agent import ApprovalRequest, LiveAgent
from agent.session_facade import AgentSessionFacade
from agent.task_journal import TaskJournal
from audio.voice import VoiceEvents
from app import scheduler
from app.provider_profiles import voice_settings
from ui.live_window import LiveWindow
from ui.ask_bar import AskBar


class _SessionSignals(QObject):
    phase = Signal(str)
    draft = Signal(str)
    event = Signal(str)
    finished = Signal(str, str)
    guide = Signal(object)


class DesktopWindow(LiveWindow):
    """Keep AeroPilot's capsule and Settings around OpenSkydive's Live agent.

    OpenSkydive handles live microphone/screen interaction and simple desktop
    actions. When whole-desktop sharing is explicitly enabled, delegated
    multi-step tasks can use the Windows-MCP helper through AgentSessionFacade.
    """

    ask_bar = None
    ask_facade = None
    ask_busy = False

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self._schedule_timer = QTimer(self)
        self._schedule_timer.timeout.connect(self._run_scheduled)
        self._schedule_timer.start(20_000)

    def _run_scheduled(self):
        # Wait, within the grace period, while the user or another task is busy.
        if self.ask_busy or (self.live and self.live.active):
            return
        try:
            item = scheduler.claim_due()
        except OSError:
            return
        if item:
            self._open_ask_bar(voice_settings(self.settings))
            self.ask_bar.text.setText(item["task"])
            self._run_typed(item["task"])

    def _open_ask_bar(self, voice):
        if self.ask_bar is None:
            self.ask_bar = AskBar(self)
            self.ask_bar.submitted.connect(self._run_typed)
            self.ask_bar.stopped.connect(self.stop_agent)
            self.ask_bar.approval.connect(lambda summary: self._ask_approval(ApprovalRequest(
                summary, lambda ok: self.ask_facade and self.ask_facade.answer_approval(ok))))
        self.ask_bar.context = (voice, self.credentials.get(voice))
        self.ask_bar.move(self.x() + self.width() // 2 - 210, self.y() + self.height() + 8)
        self.ask_bar.show()
        self.ask_bar.text.setFocus()

    def _run_typed(self, request):
        bar, s = self.ask_bar, self.settings
        if self.ask_busy and tutor.say(request):
            bar.text.clear()
            return
        if self.ask_busy:
            bar.status.setText("A task is already running.")
            return
        if not (s.observation_scope == "desktop" and s.capture_enabled and s.send_screen):
            bar.status.setText("In Settings → Observation, allow observation and sharing, and choose Desktop.")
            return
        try:
            self._close_ask_facade()  # pick up changed Settings
            signals = _SessionSignals(self)
            signals.finished.connect(self._typed_finished)
            signals.guide.connect(self._draw_annotation)

            def on_event(event):  # worker thread: hand over through a signal
                if str(event.get("type", "")) == "guide":
                    signals.guide.emit(event)
                elif str(event.get("type", "")) == "approval_requested":
                    bar.approval.emit(str(event.get("summary", "Approval needed"))[:1200])

            facade = AgentSessionFacade(s, self.credentials, observation_scope="desktop",
                                        events=signals, on_event=on_event,
                                        journal=getattr(self, "task_journal", None) or TaskJournal())
            if not self._review_unknown_tasks(facade.journal):
                return
            facade.open_session()
            self.ask_facade, self.ask_busy = facade, True
            facade.submit_task(request)
        except Exception as exc:
            self.ask_busy = False
            bar.status.setText(f"Could not start: {str(exc)[:200]}")
            return
        bar.text.clear()
        bar.status.setText("Working…")
        self._set_state("Thinking", "Working")

    def _typed_finished(self, outcome, message):
        self.ask_busy = False
        if self._approval_box:
            self._approval_box.reject()
        self.ask_bar.status.setText(str(message or outcome)[:600])
        self._set_state("Idle", "Ready")

    def _close_ask_facade(self):
        facade, self.ask_facade, self.ask_busy = self.ask_facade, None, False
        if facade:
            facade.close_session(timeout=1.0)

    def closeEvent(self, event):
        self._close_ask_facade()
        super().closeEvent(event)

    def start_or_resume(self):
        if self.live:
            if self.live.active:
                if self.live.control.cancelled.is_set():
                    self._finish_live()
                elif not self.live.control.running.is_set():
                    self.live.resume()
                else:
                    self.stop_agent()
                return
            self._finish_live()

        routed = voice_settings(self.settings)
        if routed.provider != "Gemini" or routed.voice_engine != "Gemini Live":
            self._open_ask_bar(routed)
            return
        if not routed.send_audio:
            self._set_state("Error", "Microphone sharing is off in Settings")
            self._open_settings_page("Voice")
            return
        credentials = self.credentials.get(routed)
        if not credentials:
            self._set_state("Error", "No Gemini key is saved for the active provider")
            self._open_settings_page("Model")
            return

        runtime = LiveAgent(
            routed, self.credentials, VoiceEvents(), self,
            execution_mode="openskydive",
        )
        target_hwnd = int(runtime.target_hwnd or 0)
        observation_scope = getattr(self.settings, "observation_scope", "window")
        facade = None
        session_signals = None
        if (observation_scope == "desktop" and routed.capture_enabled and routed.send_screen):
            session_signals = _SessionSignals(self)
            session_signals.guide.connect(self._draw_annotation)

            def on_worker_event(event):
                if str(event.get("type", "")) == "guide":
                    session_signals.guide.emit(event)
                elif str(event.get("type", "")) == "approval_requested":
                    summary = str(event.get("summary", "Windows-MCP is waiting for approval."))[:1200]
                    runtime.approval_requested.emit(
                        ApprovalRequest(summary, lambda approved: facade.answer_approval(approved))
                    )

            facade = AgentSessionFacade(
                self.settings,
                self.credentials,
                target_hwnd=target_hwnd,
                observation_scope=observation_scope,
                events=session_signals,
                on_event=on_worker_event,
                journal=getattr(self, "task_journal", None) or TaskJournal(),
                release_inputs=runtime.driver.release_held if runtime.driver else None,
            )
        try:
            if facade is not None:
                # The helper is available only when the user already approved
                # whole-desktop sharing. A window-scoped Live session remains
                # private and keeps OpenSkydive's own planner for delegated jobs.
                if self._review_unknown_tasks(facade.journal):
                    try:
                        facade.open_session()
                    except Exception as exc:
                        facade.close_session(timeout=1.0)
                        logging.getLogger(__name__).warning(
                            "engine_start_failed error=%s", type(exc).__name__)
                        self._engine_error = f"{type(exc).__name__}: {str(exc)[:200]}"
                        facade = None
                    if facade is not None:
                        self.attach_task_facade(facade)
                        runtime.task_facade = facade
                        runtime.task_events = session_signals
                        # Every command goes to the task engine. Otherwise the voice model
                        # clicks by itself with its own direct tools and skips the engine.
                        runtime.execution_mode = "delegate"
                        runtime.driver = None
                        session_signals.phase.connect(self._delegated_phase)
                        session_signals.draft.connect(self._show_notice)
                        session_signals.event.connect(self._show_notice)
                        session_signals.finished.connect(self._delegated_finished)
                else:
                    facade.close_session(timeout=1.0)
                    facade = None
            elif observation_scope != "desktop":
                self._show_notice(
                    "Windows-MCP multi-step helper is off in window scope; OpenSkydive remains active."
                )
            logging.getLogger(__name__).info(
                "engine_route=%s file=%s", runtime.execution_mode, __file__)
            if (observation_scope == "desktop" and routed.capture_enabled and routed.send_screen
                    and runtime.execution_mode != "delegate"):
                # Never fall back quietly to the voice model clicking by itself.
                self._set_state("Error", "The task engine did not start")
                QMessageBox.warning(self, "AeroPilot", "The task engine did not start.\n"
                                + getattr(self, "_engine_error", "Check the desktop observation settings and try again."))
                return
            self.live = runtime
            runtime.state_changed.connect(self._set_state)
            runtime.approval_requested.connect(self._ask_approval)
            runtime.notice.connect(self._show_notice)
            runtime.draw_requested.connect(self._draw_annotation)
            runtime.voice_events.ended.connect(lambda current=runtime: self._live_ended(current))
            runtime.start()
            self.stop_button.setEnabled(True)
            self.poll_timer.start()
            detail = ("OpenSkydive Live connected; Windows-MCP is ready for delegated tasks"
                      if facade is not None else "Connecting to OpenSkydive Live")
            self._set_state("Thinking", detail)
        except Exception as exc:
            if self.live is runtime:
                self.live = None
            if self.task_facade is facade:
                self.task_facade = None
            runtime.close()
            if facade is not None:
                facade.close_session(timeout=1.0)
            self._set_state("Error", f"OpenSkydive Live could not start ({type(exc).__name__})")
            guidance = ("Select an available target window in Settings → Observation, then try again. "
                        if observation_scope == "window" else "")
            QMessageBox.warning(self, "AeroPilot could not start",
                                f"OpenSkydive Live could not start ({type(exc).__name__}). "
                                + guidance + "Check Gemini credentials and microphone consent.")

    def _review_unknown_tasks(self, journal) -> bool:
        """Let the person close tasks whose outcome is unknown; nothing is replayed."""
        pending = journal.unresolved()
        if not pending:
            return True
        # No prompt: nothing is replayed, and answering No used to drop the engine silently.
        for task in pending:
            journal.resolve_after_review(task["task_id"], "failed", f"user-review:{int(time.time())}")
        return True

    def _delegated_phase(self, state):
        if self.live and getattr(self.live, "task_facade", None) is not None:
            detail = "Windows-MCP task" if state not in {"Listening", "Idle"} else "Ready for a voice request"
            self._set_state(state, detail)

    def _delegated_finished(self, outcome, message):
        if not self.live or getattr(self.live, "task_facade", None) is None:
            return
        self._show_notice(str(message or "Windows-MCP task ended."))
        if outcome == "complete":
            # Only the local fast-open path reports this, after seeing the window.
            voice = getattr(self.live, "voice", None)
            if voice and hasattr(voice, "context"):
                voice.context(f"[Background task complete: {message} Briefly tell the user.]", respond=True)
            self._set_state("Listening", str(message))
        elif outcome in {"failed", "outcome_unknown"}:
            self._set_state("Error", "Windows-MCP task needs review; inspect the target app")
        else:
            # A clean worker exit is not itself proof that the user's goal was
            # achieved. Leave the voice session alive and state that plainly.
            self._set_state("Listening", "Windows-MCP task ended; verify the visible result")

    def stop_agent(self):
        if self.ask_facade and self.ask_busy:  # a typed task, not the voice session
            self.ask_facade.cancel_task()
            if self._approval_box:
                self._approval_box.reject()
        if self.live:
            facade = getattr(self.live, "task_facade", None)
            if facade is not None:
                facade.cancel_task()
        super().stop_agent()


