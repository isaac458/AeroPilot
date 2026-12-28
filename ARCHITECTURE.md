# Architecture

## Runtime

The PySide6 workspace owns presentation and session conversation history. The agent in `agent/orchestrator.py` coordinates observation, planning, validation, execution and verification outside the GUI thread. The Windows driver and observation stream live in `computer/`.

The observation worker retains the latest frame and adapts capture frequency. Model requests are initiated by the planning loop. Cancellation closes active streams where supported and discards stale responses.

## Gemini routing

`providers/gemini_router.py` chooses action, vision or reasoning models using the goal and task state. A shared `GeminiProvider` streams structured decisions through Google's OpenAI-compatible endpoint. The router retains the plan and optionally verifies completion after desktop actions. Failed verification triggers a reasoning pass. Role durations are sent to the activity timeline.

`providers/registry.py` defines the available adapters. The optional fallback uses the configured model on the same provider after a transient error. Local desktop controls perform actions on Windows.

## Voice and presentation

`audio/gemini_live.py` maintains a separate opt-in Gemini Live connection for streamed audio and optional screen frames. The voice service can transcribe speech and receive task results. Desktop actions remain in the agent worker. Other voice transports remain available through `audio/manager.py`.

`ui/` contains the workspace, settings, compact controls, screen annotations and activity indicators. UI changes use Qt signals.

## Boundaries

Provider availability and response time depend on the service. Conversation recovery is opt-in and local. A stopped task does not automatically resume after a crash.

