# Local resources

AeroPilot runs desktop observation and input locally. The default Gemini setup uses cloud inference and requires an API key and network connection. It does not download language or vision models.

Source builds can optionally use local Whisper transcription with the separate `requirements-local-voice.txt` dependencies. Packaged builds omit local Whisper and use cloud voice transports.

A previous standalone Ollama installation and its downloaded models are managed separately from AeroPilot. The Gemini migration changes AeroPilot settings and does not uninstall those files.

