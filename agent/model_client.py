"""Ask a non-Gemini model, speaking the engine's own (Gemini) message shape.

The engine keeps one history format. These functions translate it per request and
translate the answer back, so the task loop does not know which model it talks to.
A model's own reply is kept under "raw" and sent back unchanged.
"""
import json

import httpx

ANTHROPIC = "https://api.anthropic.com/v1"
OPENAI = "https://api.openai.com/v1"


def _turns(contents):
    """(role, raw, texts, calls, responses, images) for each message, with matching call ids."""
    pending = []
    for index, message in enumerate(contents):
        texts, calls, responses, images = [], [], [], []
        for number, part in enumerate(message.get("parts", [])):
            if "functionCall" in part:
                call = part["functionCall"]
                calls.append((call.get("id") or f"call_{index}_{number}", call))
            elif "functionResponse" in part:
                responses.append(part["functionResponse"])
            elif "inlineData" in part:
                images.append(part["inlineData"])
            elif part.get("text"):
                texts.append(part["text"])
        ids = [call_id for call_id, _ in pending]  # results come back in the order asked
        paired = list(zip(ids, responses))
        if calls or responses:
            pending = calls
        yield message["role"], message.get("raw"), texts, calls, paired, images


def _result_text(response):
    return json.dumps(response["response"], ensure_ascii=False)


def anthropic_body(model, system, contents, tools):
    messages = []
    for role, raw, texts, calls, responses, images in _turns(contents):
        if role == "model":
            blocks = raw or ([{"type": "text", "text": t} for t in texts]
                             + [{"type": "tool_use", "id": i, "name": c["name"],
                                 "input": c.get("args", {})} for i, c in calls])
            messages.append({"role": "assistant", "content": blocks})
            continue
        blocks = [{"type": "tool_result", "tool_use_id": i, "content": _result_text(r),
                   "is_error": not r["response"].get("ok", True)} for i, r in responses]
        blocks += [{"type": "text", "text": t} for t in texts]
        blocks += [{"type": "image", "source": {"type": "base64", "media_type": p["mimeType"],
                                                "data": p["data"]}} for p in images]
        messages.append({"role": "user", "content": blocks})
    body = {"model": model, "max_tokens": 4096, "system": system, "messages": messages}
    if tools:  # some servers reject an empty list
        body["tools"] = [{"name": t["name"], "description": t["description"],
                          "input_schema": t["parametersJsonSchema"]} for t in tools]
    return body


def chat_body(model, system, contents, tools):
    messages = [{"role": "system", "content": system}]
    for role, raw, texts, calls, responses, images in _turns(contents):
        if role == "model":
            message = raw or {"role": "assistant", "content": "\n".join(texts) or None}
            if not raw and calls:
                message["tool_calls"] = [{"id": i, "type": "function", "function": {
                    "name": c["name"], "arguments": json.dumps(c.get("args", {}), ensure_ascii=False)}}
                    for i, c in calls]
            messages.append(message)
            continue
        messages += [{"role": "tool", "tool_call_id": i, "content": _result_text(r)}
                     for i, r in responses]
        content = [{"type": "text", "text": t} for t in texts]
        content += [{"type": "image_url", "image_url": {
            "url": f"data:{p['mimeType']};base64,{p['data']}"}} for p in images]
        if content:
            messages.append({"role": "user", "content": content})
    body = {"model": model, "messages": messages}
    if tools:  # OpenAI rejects an empty list
        body["tools"] = [{"type": "function", "function": {
            "name": t["name"], "description": t["description"],
            "parameters": t["parametersJsonSchema"]}} for t in tools]
    return body


def from_anthropic(data):
    blocks = data.get("content", [])
    parts = []
    for block in blocks:
        if block.get("type") == "text":
            parts.append({"text": block["text"]})
        elif block.get("type") == "tool_use":
            parts.append({"functionCall": {"name": block["name"], "args": block.get("input", {}),
                                           "id": block["id"]}})
    return {"role": "model", "parts": parts, "raw": blocks}


def from_chat(data):
    message = data["choices"][0]["message"]
    parts = [{"text": message["content"]}] if message.get("content") else []
    for call in message.get("tool_calls") or []:
        try:
            args = json.loads(call["function"].get("arguments") or "{}")
        except ValueError:
            args = {}
        parts.append({"functionCall": {"name": call["function"]["name"],
                                       "args": args if isinstance(args, dict) else {},
                                       "id": call["id"]}})
    raw = {k: v for k, v in message.items() if k in ("role", "content", "tool_calls",
                                                     "reasoning_details") and v is not None}
    return {"role": "model", "parts": parts, "raw": raw}


def ask(provider, endpoint, model, api_key, system, contents, tools):
    if provider == "Anthropic":
        url = (endpoint or ANTHROPIC).rstrip("/") + "/messages"
        headers = {"x-api-key": api_key, "anthropic-version": "2023-06-01"}
        body, read = anthropic_body(model, system, contents, tools), from_anthropic
    else:  # OpenAI, OpenRouter and compatible servers share Chat Completions
        url = (endpoint or OPENAI).rstrip("/") + "/chat/completions"
        headers = {"Authorization": f"Bearer {api_key}"}
        body, read = chat_body(model, system, contents, tools), from_chat
    response = httpx.post(url, headers=headers, json=body, timeout=120)
    response.raise_for_status()
    return read(response.json())
