"""Shared content parts for OpenAI Realtime conversation events."""
import base64


def image_part(jpeg):
    return {"type": "input_image",
            "image_url": "data:image/jpeg;base64," + base64.b64encode(jpeg).decode("ascii")}


def text_part(text):
    return {"type": "input_text", "text": text}
