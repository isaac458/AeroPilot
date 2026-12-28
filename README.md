<p align="center"><img src="ui/assets/aeropilot-logo.svg" width="72" alt="AeroPilot logo"></p>

# AeroPilot

A Windows desktop assistant for voice and text tasks with a choice of AI provider and model.

![Beta](https://img.shields.io/badge/status-beta-orange) ![Windows](https://img.shields.io/badge/platform-Windows%2010%2F11-blue) ![License](https://img.shields.io/badge/license-MIT-green)

This is a beta release. The screenshots show the current compact interface.

![AeroPilot compact bar](docs/images/live-bar.png)

## Features

- Compact controls for starting and stopping tasks and opening Settings.
- Provider and model selection, with optional screen and microphone sharing.
- Windows-MCP desktop tools and Playwright MCP browser tools.
- Live voice uses Gemini. Blender is experimental and has not been tested on a real installation.
- Optional daily release checks and a manual **Check for updates** button. Checks open no downloads and install nothing.

## Requirements

Windows 10 or 11, 64-bit. Cloud tasks require a provider account, API key and compatible model. The installer and portable package include Python, Node.js, uv and the MCP runtimes. Development builds require Python 3.11, PyInstaller 6 and Inno Setup 6. See [build instructions](docs/build.md).

## Install

Run `AeroPilot-Setup.exe`, or extract the complete portable ZIP and run `AeroPilot.exe` from its folder. Keep the bundled runtime folder alongside the executable.

## First start

1. Open **Settings**, select a provider, and enter its API key.
2. Choose a model from the list and save settings.
3. In **Observation**, enable screen sharing only if you want the model to see the screen. Voice sharing is configured separately.
4. Use **Start** to begin and **Stop** to cancel a task. The stop shortcut is Escape twice or Ctrl+Alt+Shift+F12.

![AeroPilot Settings](docs/images/settings.png)

## Supported apps

Desktop actions can operate visible Windows apps. Direct integrations include Office, Paint and Blockbench. Blender support is experimental and untested on a real installation. Availability depends on the app and task.

## Privacy and safety

The default approval mode is **Autonomous**. Tasks can run immediately. The current build fixes this mode to Autonomous and does not offer a mode selector. Stop a task with the controls above. Screen and microphone sharing are separate opt-in settings. Cloud providers receive the content you choose to share and may charge for requests. See [privacy](docs/privacy.md).

The optional startup update check requests public GitHub release metadata at most once per day. It sends no application settings or credentials. Turn it off under **Settings → Controls**. Manual checks remain available. The check requires a configured repository and works only after it is public.

## Known limitations

- Live voice requires Gemini. Local Whisper needs a separately supplied model and is not included in the packaged build.
- Provider availability and charges vary. Clean Windows interactive validation is required before release.
- Blender has not been tested on a real installation.
- A native Windows capture-exclusion test failed on the build machine. See [test results](docs/testing.md).

## Architecture

```mermaid
flowchart LR
  UI[Compact UI and Settings] --> Agent[Agent session]
  Agent --> Model[Selected provider and model]
  Agent --> Desktop[Windows-MCP]
  Agent --> Browser[Playwright MCP]
```

```mermaid
flowchart LR
  Input[Voice or text] --> Model[Model decision]
  Model --> Tools[Tool execution]
  Tools --> Result[Observed result]
  Result --> Model
  Result --> Reply[Task response]
```

## Contributing

Run `python -m unittest discover -s tests` and `python -m pytest` on Windows. See [CONTRIBUTING.md](CONTRIBUTING.md) and [architecture](ARCHITECTURE.md).

## License

AeroPilot is MIT licensed. Open Skydive and Freefall are credited upstream projects. See [LICENSE](LICENSE) and [Open Skydive attribution](vendor/openskydive/UPSTREAM.md). Bundled components retain their respective licenses.
