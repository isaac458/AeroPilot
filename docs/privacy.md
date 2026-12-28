# Data flow

Screen observation and provider sharing are separate opt-in settings. When sharing is enabled, the selected provider receives screen images, window information, relevant controls and recent context. Attachments are sent with the task after the application asks.

Gemini routing can send task context to the action, vision, reasoning and verification models on the configured endpoint. Gemini Live uses a separate connection for audio when audio sharing is enabled. Optional screen frames can also be shared with the voice session when screen sharing is enabled.

Frames are kept in memory during use. Packaged preferences are stored under the user's application-data directory. Keys entered in Settings are available for the current session.

Optional crash recovery stores up to 100 conversation entries locally while the app runs. A clean shutdown removes the recovery file. Tasks never resume automatically. Lifecycle logs are under `%LOCALAPPDATA%\AeroPilot\logs`.

