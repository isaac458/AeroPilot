# Real-time architecture

## Observation

DesktopStream keeps the latest local capture in memory and adapts its capture frequency to activity. Frames include target bounds and a capture time. The agent checks observations before input and checks the result afterward. Overlapping windows can affect visible pixels.

## Planning

Gemini routing selects an action, vision or reasoning model for each decision. Completion checks can request another Gemini response after desktop actions. The activity timeline reports request durations. Other providers retain their own transports.

OpenAI Realtime images can send changed frames in a WebSocket session when the official OpenAI endpoint is selected. The API receives discrete images for responses.

## Voice

Gemini Live streams microphone audio over a separate connection and can return speech and transcripts. When screen sharing is enabled, changed captures can also be sent to that session at most once per second. Desktop actions are executed by the agent worker.

OpenAI Realtime and optional source-only local Whisper transcription are also available. Voice requires explicit activation and cloud audio consent where applicable. Auto-send sends final transcripts into the normal task steering path.

## Steering

A single worker executes desktop actions. Corrections and target changes invalidate the current plan. Pending provider requests are cancelled where supported. An action already in progress may have partially completed.

## Guidance

A highlight can contain up to eight numbered annotations. Coordinates are mapped to desktop screens and marks are temporary and click-through.

## Configuration

Enable observation and sharing under Settings → Observation for screen tasks. Enable audio sharing under Settings → Voice for Gemini Live. Cloud sessions can incur charges and model availability depends on the account.

See [Gemini Live](https://ai.google.dev/gemini-api/docs/live) and [OpenAI Realtime](https://developers.openai.com/api/docs/guides/realtime-conversations).

