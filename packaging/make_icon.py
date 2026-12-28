"""Generate the Windows icon from the workspace emblem."""
from pathlib import Path
from PIL import Image, ImageDraw

size = 256
scale = size / 38
image = Image.new("RGBA", (size, size))
draw = ImageDraw.Draw(image)


def coords(points):
    return [(round(x * scale), round(y * scale)) for x, y in points]


draw.rounded_rectangle((7, 7, 249, 249), radius=round(11 * scale), fill="#57d8d0")
draw.polygon(coords([(7, 28), (18, 8), (22, 8), (32, 28), (26, 28), (20, 14), (13, 28)]),
             fill="#14242c")
draw.rounded_rectangle((round(16*scale), round(23*scale), round(24*scale), round(25.5*scale)),
                       radius=round(scale), fill="#14242c")
image.save(Path(__file__).with_name("AeroPilot.ico"), sizes=[(16, 16), (32, 32), (48, 48), (256, 256)])
