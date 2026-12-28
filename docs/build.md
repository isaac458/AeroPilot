# Build and release

Build on 64-bit Windows with Python 3.11, PyInstaller 6 and Inno Setup 6. These are development requirements. End users receive the application and its runtimes together.

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe -m pip install "pyinstaller>=6.10,<7" pytest
& .\packaging\prepare-runtimes.ps1
& .\packaging\build.ps1 -RequireInstaller
```

Runtime preparation downloads the pinned Node.js and uv distributions, installs the pinned Python runtime, and installs the locked Windows-MCP and Playwright MCP dependencies. The Playwright browser is included. License notices accompany the runtimes. Network access is needed during preparation.

`build.ps1` accepts `-Python`, `-BuildRoot` and `-ReleaseRoot`. It creates an installer, portable ZIP, source ZIP, startup report and SHA-256 checksums. The source ZIP excludes generated runtimes. Run preparation again to recreate them.

Run `python -m unittest discover -s tests` and `python -m pytest` before release. `python -m tools.test_bundled_runtime --web` checks MCP initialization and opens a public test page on the build machine.

Before publishing, test the installer and portable ZIP on a clean Windows machine or Windows Sandbox. Choose a provider and model, open Notepad, type text, and open a web page. Record the result. A startup check on the build machine cannot establish clean-machine behavior.

Set `RELEASE_REPOSITORY` in `app/version.py` to the intended GitHub `owner/repository` before building a release. The update checker uses the anonymous GitHub Releases API. It cannot read a private repository. Startup checks can be disabled in Settings.
