"""Check the bundled MCP servers. Pass --web to open a public test page."""
import argparse
from agent.mcp_runtime import BROWSER_TOOLS, Server, TOOLS, browser_command

parser = argparse.ArgumentParser()
parser.add_argument("--web", action="store_true")
args = parser.parse_args()
windows = Server()
try:
    names = {tool["name"] for tool in windows.tools}
    missing = set(TOOLS) - names
    if missing:
        raise RuntimeError("Missing Windows tools: " + ", ".join(sorted(missing)))
    print("Windows-MCP initialized with all requested tools.", flush=True)
finally:
    windows.close()
browser = Server(browser_command(), BROWSER_TOOLS)
try:
    if "browser_navigate" not in {tool["name"] for tool in browser.tools}:
        raise RuntimeError("Browser navigation tool is missing.")
    print("Playwright MCP initialized.", flush=True)
    if args.web:
        result = browser.request("tools/call", {"name": "browser_navigate", "arguments": {"url": "https://example.com"}})
        if result.get("isError"):
            raise RuntimeError("Browser navigation failed: " + str(result.get("content"))[:500])
        print("Browser navigated to example.com.", flush=True)
finally:
    browser.close()
