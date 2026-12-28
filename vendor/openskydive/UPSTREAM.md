# Vendored OpenSkydive source

- Upstream: https://github.com/Anil-matcha/open-skydive
- Snapshot: `open-skydive-0.1.4.zip` (Python package under `src/openskydive`)
- License: MIT; see `LICENSE` and the upstream copyright notices.
- The vendored Python source is kept unmodified. AeroPilot integration lives in `agent/openskydive_bridge.py`.

AeroPilot runs the upstream Gemini Live backend and the upstream LiveAgent
tool methods, tool contract, line-command parser, target-reference handling,
and repeated-click protection. `audio/openskydive_live.py` adapts microphone,
screen-frame, UI-event, and playback lifecycles. Desktop input still passes
through AeroPilot's Windows driver, consent checks, approval rules, Control
cancellation and screen verification. The experimental upstream Windows
client is not used as a second desktop driver.

The upstream raw WebSocket session currently sends the key as an HTTP header.
Google's current raw Gemini Live WebSocket guide requires `?key=...`, so the
AeroPilot session subclass changes only handshake authentication while reusing
the upstream setup, message, session-resumption, and event implementations.
