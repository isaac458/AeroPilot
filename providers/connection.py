"""Check a configured chat endpoint with a minimal completion."""
import socket
import ssl
from urllib.parse import urlparse
import httpx


def warm_endpoint(endpoint, timeout=3.0):
    """Best-effort DNS + TCP/TLS preconnect without issuing an LLM request."""
    try:
        parsed = urlparse(str(endpoint or ""))
        host = parsed.hostname
        if not host:
            return False
        port = parsed.port or (443 if parsed.scheme == "https" else 80)
        with socket.create_connection((host, port), timeout=timeout) as sock:
            if parsed.scheme == "https":
                ctx = ssl.create_default_context()
                with ctx.wrap_socket(sock, server_hostname=host):
                    pass
        return True
    except OSError:
        return False


def check_provider_connection(endpoint, model, key="", client=None, responses=False):
    own = client is None
    client = client or httpx.Client(timeout=20)
    try:
        headers = {"Authorization": "Bearer " + key} if key else {}
        if responses:
            url = endpoint.rstrip("/") + "/responses"
            payload = {"model": model, "input": "Reply OK"}
        else:
            url = endpoint.rstrip("/") + "/chat/completions"
            payload = {"model": model, "messages": [{"role": "user", "content": "Reply OK"}], "stream": False}
        response = client.post(url, headers=headers, json=payload)
        response.raise_for_status()
        if responses:
            if not response.json().get("output"):
                raise ValueError("The endpoint did not return a response.")
            return True
        choices = response.json().get("choices")
        if not isinstance(choices, list) or not choices or not choices[0].get("message", {}).get("content"):
            raise ValueError("The endpoint did not return a chat completion.")
        return True
    finally:
        if own:
            client.close()
