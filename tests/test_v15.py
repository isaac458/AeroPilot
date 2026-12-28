import unittest
from types import SimpleNamespace
from agent import mcp_runtime


class V15(unittest.TestCase):
    def test_tools_that_appear_later_are_offered(self):
        client = SimpleNamespace(tools=[{"name": "create_project"}])
        client.refresh = lambda: setattr(client, "tools", client.tools + [{"name": "place_cube"}])
        hub = mcp_runtime.Hub(SimpleNamespace(tools=[]), None, "m", "k", client)
        hub.refresh_blockbench()
        names = [t["name"] for t in hub.tools]
        self.assertIn("place_cube", names)
        self.assertEqual(names.count("create_project"), 1)
