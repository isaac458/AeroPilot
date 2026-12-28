from pathlib import Path

root = Path(SPECPATH).parent
analysis = Analysis(
    [str(root / "main.py")],
    pathex=[str(root)],
    datas=[(str(root / "ui" / "assets"), "ui/assets"), (str(root / "agent" / "blender_addon.py"), "agent"),
           (str(root / "vendor" / "openskydive" / "LICENSE"), "vendor/openskydive"),
           (str(root / "vendor" / "openskydive" / "README.md"), "vendor/openskydive"),
           (str(root / "vendor" / "openskydive" / "UPSTREAM.md"), "vendor/openskydive")],
    hiddenimports=["PySide6.QtSvg", "ui.activity_capsule", "audio.gemini_live", "pynput.keyboard._win32", "pynput.mouse._win32",
                   "keyring.backends.Windows",
                   "vendor.openskydive.openskydive.live.agent",
                   "vendor.openskydive.openskydive.live.gemini",
                   "vendor.openskydive.openskydive.providers.gemini_live",
                   "vendor.openskydive.openskydive.commands",
                   "vendor.openskydive.openskydive.clock",
                   "vendor.openskydive.openskydive.live.resolve",
                   "vendor.openskydive.openskydive.providers.gemini",
                   "vendor.openskydive.openskydive.providers.openai_responses",
                   "vendor.openskydive.openskydive.providers.openrouter",
                   "vendor.openskydive.openskydive.providers.anthropic",
                   "vendor.openskydive.openskydive.providers.openai_compatible",
                   "websockets.asyncio.client", "websockets.exceptions"],
    excludes=["torch", "tensorflow", "matplotlib", "IPython", "pytest",
              "faster_whisper", "ctranslate2", "onnxruntime", "av"],
)
archive = PYZ(analysis.pure)
executable = EXE(
    archive, analysis.scripts, [],
    exclude_binaries=True, name="AeroPilot", console=False,
    icon=str(root / "packaging" / "AeroPilot.ico"),
    version=str(root / "packaging" / "version_info.txt"),
)
bundle = COLLECT(executable, analysis.binaries, analysis.datas, name="AeroPilot")
