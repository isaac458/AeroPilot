# Test results

Windows build-machine tests ran with Qt offscreen. The full unittest run completed with 561 tests and one pre-existing skip. Pytest reported 568 passed and one skipped.

The skipped test requires a native Windows HWND. A separate run with Qt's Windows platform failed because capture exclusion returned false. The run also reported Windows exception `0x8001010d`. The cause remains unverified. Review this failure before release.

The bundled Windows-MCP and Playwright MCP servers initialized on the build machine. Playwright opened `https://example.com`. The staged runtimes also passed with Python and Node.js absent from PATH. This does not establish behavior on a clean Windows installation.

## Installer upgrade

The first full installer upgrade attempt stopped with Inno Setup exit code 5 because the disk was full. After freeing space, the full installer upgrade passed on the build machine. The older and newer installers both completed, the settings remained byte-for-byte unchanged, the new settings loader read them successfully, and the test installation was uninstalled.

A separate reduced installer fixture using the same Inno Setup script successfully installed the older and newer versions in sequence. The test settings remained byte-for-byte unchanged and loaded successfully. This fixture did not include the complete runtime payload. The full installer upgrade still needs verification with sufficient disk space.

## Initial failures

| Area | Finding and resolution |
| --- | --- |
| Legacy approval setting | The test expected Manual. The requested default is Autonomous. Updated the expectation. |
| GPT-6 reasoning option | The test expected `none`. The current implementation selects `low`. Updated the expectation. |
| Anthropic request | The test expected a temperature field. The current adapter requests low effort and structured output. Updated the assertions. |
| Local Whisper controls | The UI allowed the cloud-audio option for local transcription. Disabled and cleared that option for Local Whisper. |
| Provider retries | The test supplied two failures for a configuration with two retries. Added the third failure and checked all attempts. |
| Windows-MCP launch | The old test expected a flag unsupported by the bundled server. It now checks the bundled Python launcher and explicit tool list. |
| Simple app launch | The test expected the worker route even in Autonomous mode. It now checks the verified local route. |
| Voice delegation | The test expected synchronous completion. It now waits for and checks the recorded worker result. |
| Window-scoped voice | The UI incorrectly required the desktop-only delegate. Restricted that requirement to desktop scope and added target-window guidance. |
| Frozen startup | Two modules imported by name were absent from the PyInstaller bundle. Added them to the build. |

The first eight failures were reproduced against the original source except the Windows-MCP test, which changed with the bundled launcher. No tests were removed to obtain a pass.

## Clean-machine check

The release still requires an interactive test on a clean Windows machine or Windows Sandbox. Start the installed and portable app, select a provider and model, open Notepad, type a short sentence, and open a web page. Record the result before publishing.
