import asyncio
import unittest
from types import SimpleNamespace

from agent.openskydive_bridge import _Resolver, command_to_action, command_to_draw, parse_command


class OpenSkydiveIntegrationTests(unittest.TestCase):
    def test_upstream_command_parser_is_used_without_changing_its_grammar(self):
        parsed = parse_command('type "مرحبا\\nAeroPilot"', 1280, 720)
        self.assertEqual(parsed.verb, "type")
        self.assertEqual(parsed.args["text"], "مرحبا\nAeroPilot")
        self.assertEqual(command_to_action(parsed, 1280, 720),
                         {"action": "type", "text": "مرحبا\nAeroPilot"})

    def test_upstream_key_and_pointer_commands_map_to_existing_action_contract(self):
        key = parse_command("press ctrl+a", 1000, 500)
        click = parse_command("click 499 249 right", 1000, 500)
        self.assertEqual(command_to_action(key, 1000, 500), {"action": "key", "key": "CTRL+A"})
        self.assertEqual(command_to_action(click, 1000, 500),
                         {"action": "right_click", "x": 499, "y": 499})

    def test_openskydive_macos_modifier_names_are_normalized_for_windows_policy(self):
        cmd = parse_command("press cmd+e", 1000, 500)
        option = parse_command("press option+space", 1000, 500)
        self.assertEqual(command_to_action(cmd, 1000, 500)["key"], "WIN+E")
        self.assertEqual(command_to_action(option, 1000, 500)["key"], "ALT+SPACE")

    def test_upstream_drawing_command_maps_to_existing_annotation_system(self):
        parsed = parse_command('step 2 200 100 "Press here"', 1000, 500)
        result = command_to_draw(parsed, 1000, 500)
        self.assertEqual(result["items"][0]["number"], 2)
        self.assertEqual(result["items"][0]["label"], "Press here")
        self.assertEqual(result["items"][0]["style"], "circle")

    def test_upstream_cards_use_aeropilot_answer_card(self):
        parsed = parse_command('card 100 100 "## Heading\\n- Detail" keep', 1000, 500)
        result = command_to_draw(parsed, 1000, 500)
        self.assertEqual(result["answer"], "## Heading\n- Detail")
        self.assertTrue(result["keep"])

    def test_upstream_ink_paths_map_to_bounded_native_line_marks(self):
        parsed = parse_command("stroke 10 20 30 40 50 60 70 80 90 100 110 120 130 140", 1000, 500)
        result = command_to_draw(parsed, 1000, 500)
        self.assertEqual(len(result["items"]), 6)
        self.assertTrue(all(item["style"] == "line" for item in result["items"]))
        self.assertEqual((result["items"][0]["x"], result["items"][-1]["x2"]), (10, 130))

    def test_upstream_targeted_erase_fails_clearly_without_clearing_other_marks(self):
        parsed = parse_command("erase @named-mark", 1000, 500)
        with self.assertRaisesRegex(ValueError, "cannot erase a named or partial mark"):
            command_to_draw(parsed, 1000, 500)

    def test_existing_find_resolver_maps_fresh_host_observation_to_pixels(self):
        class Owner:
            def __init__(self):
                self.result = {"ok": True, "found": True, "controls": [{
                    "x": 500, "y": 250, "label": "Save", "role": "button",
                }]}

            def _find(self, target, scope):
                self.asserted = (target, scope)
                return self.result

        owner = Owner()
        owner.asserted = None
        ring = SimpleNamespace(newest=lambda: SimpleNamespace(width=1280, height=720))
        resolver = _Resolver(owner, ring)

        found = asyncio.run(resolver.find("Save button"))
        self.assertEqual(owner.asserted, ("Save button", "auto"))
        self.assertEqual((found.x, found.y), (640, 180))
        self.assertEqual(found.label, "Save")
        self.assertEqual(found.via, "aeropilot-uia-ocr")


if __name__ == "__main__":
    unittest.main()
