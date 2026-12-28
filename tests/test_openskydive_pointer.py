import asyncio
import unittest
from unittest.mock import AsyncMock

from agent.openskydive_bridge import AeroPilotPointer
from vendor.openskydive.openskydive.live.resolve import Found


class OpenSkydivePointerTests(unittest.TestCase):
    def test_named_target_uses_resolver_then_normal_dispatch(self):
        resolver = type("Resolver", (), {"find": AsyncMock(return_value=Found(
            x=318, y=207, label="Subscribe", via="aeropilot-uia-ocr", ms=7.0,
        ))})()
        dispatched = []

        async def dispatch(line):
            dispatched.append(line)
            return True

        pointer = AeroPilotPointer(resolver)
        result = asyncio.run(pointer.point(
            "Click the Subscribe button", frames=None, dispatch=dispatch,
        ))
        self.assertEqual(dispatched, ["click 318 207"])
        self.assertEqual(result.status, "done")
        self.assertEqual(result.steps, 1)
        resolver.find.assert_awaited_once_with("Click the Subscribe button")

    def test_ambiguous_or_missing_target_does_not_click(self):
        resolver = type("Resolver", (), {"find": AsyncMock(return_value=None)})()
        dispatched = []

        async def dispatch(line):
            dispatched.append(line)
            return True

        result = asyncio.run(AeroPilotPointer(resolver).point(
            "the small menu button", frames=None, dispatch=dispatch,
        ))
        self.assertEqual(result.status, "impossible")
        self.assertEqual(dispatched, [])

    def test_cancel_before_resolution_does_not_search_or_click(self):
        resolver = type("Resolver", (), {"find": AsyncMock(return_value=None)})()
        result = asyncio.run(AeroPilotPointer(resolver).point(
            "the button", frames=None, dispatch=AsyncMock(), should_stop=lambda: True,
        ))
        self.assertEqual(result.status, "stopped")
        resolver.find.assert_not_awaited()


if __name__ == "__main__":
    unittest.main()
