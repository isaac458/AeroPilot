import sys
import threading
import types
from unittest.mock import MagicMock

import pytest

from agent import blender_tools, office_com


@pytest.fixture
def link(monkeypatch, tmp_path):
    bpy = MagicMock()
    bpy.app.background = False
    monkeypatch.setitem(sys.modules, "bpy", bpy)
    monkeypatch.setenv("APPDATA", str(tmp_path))
    monkeypatch.setattr(office_com, "allowed", lambda *_: True)
    addon = types.ModuleType("addon")
    exec(compile(blender_tools.ADDON.read_text(encoding="utf-8"), "addon", "exec"), addon.__dict__)
    addon.PORT = 0
    addon.register()
    monkeypatch.setattr(blender_tools, "PORT", addon._SERVER.server_port)
    stop = threading.Event()

    def main_thread():
        while not stop.wait(0.01):
            addon.pump()

    threading.Thread(target=main_thread, daemon=True).start()
    yield bpy
    stop.set()
    addon.unregister()


def test_add_reaches_blender(link):
    result = blender_tools.call("blender_add", {"shape": "cube", "name": "Box", "location": [1, 2, 3],
                                                "color": "#ff0000"})
    assert "isError" not in result
    link.ops.mesh.primitive_cube_add.assert_called_once_with(location=[1.0, 2.0, 3.0])


def test_errors_are_reported(link):
    link.data.objects.get.return_value = None
    assert blender_tools.call("blender_delete", {"name": "x"})["isError"]
    assert blender_tools.call("run_code", {})["isError"]


def test_wrong_token_refused(link, tmp_path):
    (tmp_path / "AeroPilot" / "blender_token").write_text("real")
    with pytest.raises(OSError):
        import urllib.request
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        opener.open(urllib.request.Request(f"http://127.0.0.1:{blender_tools.PORT}/", data=b"{}"))


def test_install_writes_startup_file(monkeypatch, tmp_path):
    monkeypatch.setenv("APPDATA", str(tmp_path))
    (tmp_path / "Blender Foundation" / "Blender" / "4.5").mkdir(parents=True)
    assert blender_tools.install()
    assert (tmp_path / "Blender Foundation/Blender/4.5/scripts/startup/aeropilot_blender.py").is_file()
