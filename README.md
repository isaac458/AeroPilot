<p align="center">
  <img src="docs/images/aeropilot-logo.svg" width="96" alt="AeroPilot Logo">
</p>

<h1 align="center">AeroPilot</h1>

<p align="center">
  <strong>A fast, voice-first Windows desktop AI assistant built in C# with hybrid local execution, live bidirectional speech, and verified visual automation.</strong>
</p>

<p align="center">
  <a href="https://github.com/isaac458/AeroPilot/releases/latest"><img src="https://img.shields.io/badge/release-v1.0.0-3B9EFF?style=flat-square" alt="Release v1.0.0"></a>
  <a href="https://github.com/isaac458/AeroPilot/releases"><img src="https://img.shields.io/github/downloads/isaac458/AeroPilot/total?style=flat-square&color=22C55E&label=downloads" alt="Total Downloads"></a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-1f6feb?style=flat-square" alt="Windows 10/11 x64">
  <img src="https://img.shields.io/badge/language-C%23-239120?style=flat-square" alt="Built with C#">
  <img src="https://img.shields.io/badge/.NET-6.0-512BD4?style=flat-square" alt=".NET 6.0">
  <img src="https://img.shields.io/badge/UI-WebView2%20Glass-0EA5E9?style=flat-square" alt="WebView2">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-3BE3A5?style=flat-square" alt="MIT License"></a>
</p>

<p align="center">
  <img src="docs/images/settings-appearance.png" alt="AeroPilot Appearance and Themes Gallery" width="920">
</p>

---

## Overview

**AeroPilot** is an open-source Windows desktop assistant **built in C# (.NET 6)** and engineered around a **multi-lane execution architecture**. Instead of routing every simple command through a slow screenshot loop, AeroPilot separates intent by complexity:

- **Instant system commands** execute locally through Win32 and UI Automation in milliseconds.
- **Natural voice commands** stream bidirectionally over Gemini Live and invoke typed direct tools without freezing the interface.
- **Complex visual workflows** run asynchronously in a background agent with UI Automation grounding, Windows OCR, and explicit post-action verification.

AeroPilot ships with a frameless, GPU-transparent floating capsule, a customizable dark frosted-glass Settings experience with eight bundled offline wallpapers, a dynamic animated pointer overlay, scheduled automation tasks, and strict local privacy controls.

---

## Demo Preview

<p align="center">
  <img src="docs/images/AeroPilot-demo.gif" alt="AeroPilot Animated Demo" width="720">
</p>

---

## Architecture

AeroPilot routes every typed, scheduled, or spoken request through the fastest safe execution path while keeping voice and UI completely responsive.

```mermaid
flowchart LR
    U[User Input<br/>Voice / Capsule / Schedule] --> R{Router &<br/>Compound Splitter}

    R -->|Exact System Command| F[Fast Local Lane<br/>Win32 / Shell / TypeFocus<br/>~1-5 ms]
    R -->|Live Conversation<br/>or Direct Tool Call| L[Gemini Live Client<br/>20 ms PCM16 WebSocket<br/>Direct Tool Executor]
    R -->|Multi-Step or<br/>Visual Workflow| D[Background Deep Agent<br/>UIA Tree + JPEG + OCR<br/>Safety Gates & Verify]

    F --> V[State Verification<br/>Window / Field / File]
    L --> V
    D --> V

    V --> C[Floating Capsule &<br/>Animated Pointer Overlay]
    D -. Approval Needed .-> G[User Approval Gate<br/>Approve / Reject]
```

### Execution Lanes

| Lane | Handles | Pipeline | Latency Target |
| --- | --- | --- | --- |
| **Fast Local** | Exact app launches, window controls, volume, tabs, known folders, direct typing & saves | Deterministic Win32 / Shell execution with zero model calls | ~1–5 ms |
| **Live Direct Tools** | Natural phrasings (`open_app`, `search`, `type_text`, `save_file`, `press_keys`, `switch_window`, `click_label`, `create_file`, `move_file`, …) | Gemini Live WebSocket tool calls executed immediately in code | < 1 s |
| **Live Conversation** | Screen-aware questions and natural dialogue | Full-duplex audio stream with echo suppression & optional Silent Mode | ~0.5–1.5 s |
| **Background Deep Agent** | Multi-step visual tasks inside desktop apps, documents, editors, and creative tools | UIA-first tree + native JPEG capture + OCR grounding + safety gates | < 15 s goal |

### Live Voice & Task Continuity

```mermaid
sequenceDiagram
    participant User
    participant Capsule as Floating Capsule
    participant Live as Gemini Live
    participant Exec as Direct / Deep Queue

    User->>Capsule: Start microphone (Ctrl+Space)
    Capsule->>Live: Stream 16 kHz PCM16 audio
    User->>Live: "Open Notepad, write Hello World, and save to Desktop"
    Live->>Exec: open_app("Notepad")
    Exec-->>Live: verified (foreground window)
    Live->>Exec: type_text("Hello World")
    Exec-->>Live: verified (UIA readback)
    Live->>Exec: save_file("Hello World", "desktop")
    Note over Exec: Temporarily suppresses AeroPilot global hotkeys<br/>so synthetic Ctrl+Shift+S reaches Notepad cleanly
    Exec-->>Live: done (file created & verified)
    Live-->>Capsule: Voice session remains active for the next request
```

### AI Explanation & Interactive Step-by-Step Coaching

AeroPilot includes a dual desktop overlay system that explains any UI element on demand and interactively coaches you step by step without taking over your mouse:

```mermaid
flowchart TD
    Q[User Asks<br/>Voice or Capsule] --> D{Intent Mode}
    D -->|"What does this button do?"| E[Explain Mode<br/>1 Dynamic Glass Card]
    D -->|"Teach me how to..."| C[Interactive Coach Mode<br/>Numbered Step Plan 1..N]

    E --> M[Vision + UIA Analysis<br/>Model picks element, shape,<br/>card style & accent color]
    C --> M

    M --> O[Click-Through Overlay<br/>Bold shaded typography<br/>circle / rect / arrow / spotlight / bracket]
    O -->|User clicks Step 1 target| N[Re-ground UIA &<br/>Advance to Step 2..N]
    N -->|Final step clicked| Z[Completion Banner &<br/>Auto-Dismiss]
```

- **Explain Mode (`explain_element`):** Ask what any button or control does and AeroPilot locates it live on screen, chooses a fitting understated style (`glass`, `paper`, `callout`, `badge`, or `pill` paired with `circle`, `rect`, `arrow`, `spotlight`, `bracket`, or `underline`), and renders a compact, high-contrast explanation card right beside it.
- **Interactive Coach Mode (`start_coach`):** Ask *how* to do something (for example, how to increase font size) and AeroPilot walks you through **numbered steps directly on the real app**. Clicking inside Step 1's highlighted area passes straight through to the app and automatically advances to Step 2 until all steps are complete.

---

## Key Features

- **Hybrid Fast / Live / Deep Execution:** Deterministic local commands run instantly while multi-step tasks execute sequentially in a background queue without locking the UI or dropping the microphone.
- **Compound Command Handling:** Automatically splits chained requests (for example, opening an app, typing exact literal text, and saving to Desktop) into ordered, verified steps while stripping surrounding quotes and conversational fillers.
- **UIA-First Visual Grounding:** Inspects native Windows UI Automation elements (`Invoke`, `Value`, `SelectionItem`, `Toggle`) first and falls back to Windows OCR and screenshot reasoning when controls are unlabeled.
- **Safe Synthetic Input:** Guarded typing prevents input from leaking into AeroPilot's own capsule, verifies text via readback, and suppresses global hotkeys while sending synthetic chords such as `Ctrl+Shift+S`.
- **Approval Gates & Safety:** Requests explicit user confirmation before destructive deletes, sends, terminal commands, or payment actions (configurable in Settings). Auto Mode and capture exclusion are both user-controlled.
- **Dynamic Dark Glass UI:** A frameless dark frosted-glass interface powered by WebView2 with live blur, opacity, and brightness controls plus accent palettes that dynamically tint the logo, active navigation, toggles, sliders, and capsule glow.
- **8 Bundled Offline Themes:** High-resolution `2560 × 1440` local wallpapers (*Anime Cinematic*, *Japanese Night*, *Cosmic Space*, *Nature*, *Cyberpunk*, *Minimal Photography*, *Dark Fantasy*, and *Sunset*) plus custom wallpaper import with zero runtime network dependencies.
- **Floating GPU-Transparent Capsule:** Collapses cleanly when idle and expands smoothly for command entry, live audio waveforms, background progress, approval prompts, and verified completion.
- **Animated Virtual Pointer:** Optional luminous cursor overlay with smooth gliding, comet trail, click ripples, and action tag pill — moves visually without hijacking your physical mouse unless requested.
- **Scheduled Automation Tasks:** Run recurring daily or one-time desktop tasks at configured times, with optional catch-up for missed runs on startup.
- **Multi-Provider API Support:** Automatic provider detection with secure storage in **Windows Credential Manager** (API keys are never written to `settings.json`), plus optional custom Gemini- or OpenAI-compatible server endpoints.
- **Desktop App Workflows & Plugin Support:** Built-in helpers for Office (Word/Excel), paint/canvas workflows, Adobe app discovery, file operations via visible GUI menus, and a companion **Blockbench** bridge plugin.
- **Multilingual Support:** Full **English** and **Arabic** UI with RTL/LTR layout adaptation, plus command parsing across Arabic dialects, English, French, and Spanish.
- **In-App Updates:** Check GitHub Releases directly from **Settings → About**, download updates with a live progress bar, verify `SHA-256` checksums, install silently, and restart automatically — without opening a browser.
- **Interactive Onboarding & Live Desktop Coaching:** Includes a built-in 5-step startup walkthrough, rotating command tips in the capsule, **Explain Mode** (dynamic glass explanation cards for any button on screen), and **Interactive Coach Mode** (numbered step-by-step on-screen highlights that advance automatically as you click each real target, with model-chosen shapes, card styles, and accent colors).
- **Taskbar & System Tray Integration:** Always visible with the AeroPilot icon in the Windows taskbar and system tray menu (Show Capsule, Settings, Quick Guide, Check for Updates, Exit).
- **Clean Installer Permissions Wizard:** Choose startup, logging, screenshot exclusion, mouse borrowing, and approval permissions during installation, with an option to launch AeroPilot immediately upon clicking Finish. All installs start clean with no API keys and diagnostics logging off by default.

---

## Screenshots

### Floating Capsule — All Interactive States

<p align="center">
  <img src="docs/images/capsule-states.png" alt="AeroPilot Floating Capsule States" width="880">
</p>

### Dynamic Accent & Theme Switching

| Cyberpunk Theme | AI & Models |
| :---: | :---: |
| ![Cyberpunk Theme](docs/images/settings-themes-cyberpunk.png) | ![AI and Models](docs/images/settings-ai.png) |

| General, Pointer & Scheduled Tasks | Appearance & Themes |
| :---: | :---: |
| ![General Settings](docs/images/settings-general.png) | ![Appearance and Themes](docs/images/settings-appearance.png) |

| In-App Updates & About | Interactive Quick Guide |
| :---: | :---: |
| ![In-App Updates](docs/images/settings-about-updates.png) | ![Quick Guide](docs/images/settings-guide.png) |

---

## Installation

Download the latest release from **[GitHub Releases](https://github.com/isaac458/AeroPilot/releases/latest)**:

| Package | Description |
| --- | --- |
| **`AeroPilot-Setup.exe`** | Recommended Windows installer with desktop shortcut option and clean in-place upgrade support. |
| **`AeroPilot-Portable.zip`** | Self-contained portable build — extract anywhere and run `AeroPilot.exe`. No .NET install required. |
| **`SHA256SUMS.txt`** | SHA-256 checksums for verifying downloaded release archives. |

### Requirements

- **OS:** Windows 10 (2004+) or Windows 11 (64-bit)
- **Runtime:** Microsoft Edge WebView2 Runtime (built into Windows 11 and modern Windows 10)
- **AI Access:** A Gemini API key (or compatible custom endpoint configured in **Settings → AI & Models**)

### Quick Start

1. Launch **AeroPilot** (`AeroPilot.exe`).
2. Hover or click the floating capsule and open **Settings**.
3. Under **AI & Models**, enter your API key (saved securely in Windows Credential Manager) and choose your active Live and Vision models.
4. Click the microphone button (or press `Ctrl+Space`) to speak, or type a command directly into the capsule and press `Enter`.

---

## Keyboard Shortcuts

| Shortcut | Action |
| --- | --- |
| `Ctrl+Space` | Toggle voice recording (stops recording only; running tasks continue) |
| `Ctrl+Shift+S` | Stop current voice session and cancel active task |
| `Enter` | Submit command from the capsule input |
| `Escape` | Collapse capsule input / close active dropdown or Settings |

Both global shortcuts can be customized under **Settings → Shortcuts**.

---

## Configuration & Privacy

- **Settings Location:** `%LocalAppData%\AeroPilot\settings.json`
- **Credentials:** Stored exclusively in **Windows Credential Manager** (`AeroPilot/*`), never inside configuration files.
- **Custom Wallpapers:** Copied locally into `%LocalAppData%\AeroPilot\themes\`.
- **Logs & Traces:** Written locally to `%LocalAppData%\AeroPilot\application.log` (detailed session traces can be toggled in **Settings → Privacy & Security**).
- **Capture Exclusion:** Hide the capsule and pointer overlay from screenshots and screen captures via `SetWindowDisplayAffinity`.

---

## Building from Source

Requires **.NET 6 SDK** (`6.0.428+`).

```powershell
git clone https://github.com/isaac458/AeroPilot.git
cd AeroPilot

# Run the automated test suite
dotnet run --project tests\AeroPilot.Tests\AeroPilot.Tests.csproj -c Release

# Build and launch the application
dotnet build AeroPilot.sln -c Release
dotnet run --project src\AeroPilot\AeroPilot.csproj -c Release
```

### Packaging a Release Build

To produce a self-contained `AeroPilot-Portable.zip`, `Release-Notes.txt`, `SHA256SUMS.txt` (and `AeroPilot-Setup.exe` when [Inno Setup 6](https://jrsoftware.org/isinfo.php) is installed):

```powershell
.\packaging\build.ps1 -Version 1.0.0
```

Releases are automated via `.github/workflows/windows.yml` on tag pushes (`v*`) or manual `workflow_dispatch`.

---

## Project Structure

```text
AeroPilot/
├── .github/workflows/          # Automated Windows CI build, test & release publishing
├── blockbench-plugin/          # Optional Blockbench voice/command bridge plugin
├── docs/images/                # Documentation logo and UI screenshots
├── packaging/                  # Inno Setup installer script, icon, and build script
├── src/
│   ├── AeroPilot.Core/         # Pure logic: routing, parsing, safety gates, verification, workflows
│   └── AeroPilot/              # Windows host: WinForms/WebView2 UI, Win32 input, Live client, Deep agent
│       └── ui/                 # Dark-glass HTML/CSS/JS UI and 8 bundled offline wallpapers
├── tests/
│   └── AeroPilot.Tests/        # Automated logic, parser, workflow, and safety test suite
├── AeroPilot.sln
├── BENCHMARKS.md
├── CREDITS.md
├── GROUNDING.md
└── LICENSE
```

---

## Documentation & Credits

- [BENCHMARKS.md](BENCHMARKS.md) — Target latency and reference benchmark tasks
- [GROUNDING.md](GROUNDING.md) — UI Automation and OCR grounding design
- [CREDITS.md](CREDITS.md) — Visual and asset attributions

## License

Licensed under the [MIT License](LICENSE).
