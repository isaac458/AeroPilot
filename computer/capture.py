"""Sample a window in memory. Screenshots are never written to disk."""
import atexit
from concurrent.futures import ThreadPoolExecutor
from io import BytesIO
import os
import mss
from PIL import Image, ImageChops, ImageDraw, ImageFont, ImageStat
from agent.contracts import Bounds, Observation
from computer.windows import bounds_of, title_of

_OBS_POOL = ThreadPoolExecutor(max_workers=4, thread_name_prefix="AeroPilotObs")
atexit.register(_OBS_POOL.shutdown, wait=False)


def with_coordinate_grid(image, step=100, minor_step=50, major_alpha=54, minor_alpha=22):
    """Return a copy of image with a subtle 0..1000 normalized grid and edge labels.

    The original image is never modified so change-detection fingerprints and
    UI previews stay untouched.
    """
    if image is None or image.width < 64 or image.height < 64:
        return image
    base = image.convert("RGBA")
    overlay = Image.new("RGBA", base.size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(overlay)
    width, height = base.size

    if minor_step and minor_step > 0:
        for value in range(minor_step, 1000, minor_step):
            if step and value % step == 0:
                continue
            px = round(value * (width - 1) / 1000)
            py = round(value * (height - 1) / 1000)
            draw.line([(px, 0), (px, height - 1)], fill=(255, 255, 255, minor_alpha), width=1)
            draw.line([(0, py), (width - 1, py)], fill=(255, 255, 255, minor_alpha), width=1)

    # Dual-stroke faint lines (dark shadow + bright cyan-white) stay legible on
    # both light web pages and dark apps/video frames without cluttering text.
    dark_alpha = max(12, major_alpha // 2)
    font = ImageFont.load_default()
    for value in range(step, 1000, step):
        px = round(value * (width - 1) / 1000)
        py = round(value * (height - 1) / 1000)
        draw.line([(px + 1, 0), (px + 1, height - 1)], fill=(0, 0, 0, dark_alpha), width=1)
        draw.line([(px, 0), (px, height - 1)], fill=(120, 235, 255, major_alpha), width=1)
        draw.line([(0, py + 1), (width - 1, py + 1)], fill=(0, 0, 0, dark_alpha), width=1)
        draw.line([(0, py), (width - 1, py)], fill=(120, 235, 255, major_alpha), width=1)

        label = str(value)
        bbox = draw.textbbox((0, 0), label, font=font)
        tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
        pad_x, pad_y = 2, 1
        # Top and bottom X labels
        tx = max(1, min(width - tw - 2 * pad_x - 1, px - (tw // 2) - pad_x))
        for ty in (1, max(1, height - th - 2 * pad_y - 1)):
            draw.rectangle([tx, ty, tx + tw + 2 * pad_x, ty + th + 2 * pad_y],
                           fill=(10, 14, 22, 165))
            draw.text((tx + pad_x, ty + pad_y - bbox[1]), label, fill=(235, 250, 255, 235), font=font)
        # Left and right Y labels
        ly = max(1, min(height - th - 2 * pad_y - 1, py - (th // 2) - pad_y))
        for lx in (1, max(1, width - tw - 2 * pad_x - 1)):
            draw.rectangle([lx, ly, lx + tw + 2 * pad_x, ly + th + 2 * pad_y],
                           fill=(10, 14, 22, 165))
            draw.text((lx + pad_x, ly + pad_y - bbox[1]), label, fill=(235, 250, 255, 235), font=font)

    return Image.alpha_composite(base, overlay).convert("RGB")


def gridded_jpeg_bytes(image, quality=85):
    return jpeg_bytes(with_coordinate_grid(image), quality=quality)


def diff_box(prev_image, cur_image, threshold=24):
    """Return (changed_fraction, bbox_or_None) between two PIL images."""
    if cur_image is None:
        return 0.0, None
    if prev_image is None or prev_image.size != cur_image.size:
        return 1.0, (0, 0, cur_image.width, cur_image.height)
    w = 160
    h = max(1, round(cur_image.height * w / max(1, cur_image.width)))
    a = prev_image.convert("L").resize((w, h), Image.Resampling.BILINEAR)
    b = cur_image.convert("L").resize((w, h), Image.Resampling.BILINEAR)
    delta = ImageChops.difference(a, b).point(lambda v: 255 if v > threshold else 0)
    box = delta.getbbox()
    if box is None:
        return 0.0, None
    sx, sy = cur_image.width / w, cur_image.height / h
    full = (int(box[0] * sx), int(box[1] * sy), min(cur_image.width, int(box[2] * sx) + 1), min(cur_image.height, int(box[3] * sy) + 1))
    frac = (box[2] - box[0]) * (box[3] - box[1]) / (w * h)
    return frac, full


def zoom_region_with_grid(image, cx_norm, cy_norm, width_norm=280, height_norm=280, upscale_min_width=900):
    """Crop a region around normalized (cx, cy) and label it in ORIGINAL 0..1000 coordinates.

    This lets any vision model verify exact pixel locations on tiny/dense targets
    (video controls, seekbars, Task Manager rows, icons) without site-specific hacks.
    """
    if image is None or image.width < 32 or image.height < 32:
        raise ValueError("No desktop image is available to inspect.")
    cx = max(0, min(1000, int(cx_norm)))
    cy = max(0, min(1000, int(cy_norm)))
    wn = max(80, min(700, int(width_norm)))
    hn = max(80, min(700, int(height_norm)))
    x1n = max(0, min(1000 - wn, cx - wn // 2))
    y1n = max(0, min(1000 - hn, cy - hn // 2))
    x2n = x1n + wn
    y2n = y1n + hn
    w, h = image.size
    left = max(0, min(w - 2, round(x1n * (w - 1) / 1000)))
    top = max(0, min(h - 2, round(y1n * (h - 1) / 1000)))
    right = max(left + 2, min(w, round(x2n * (w - 1) / 1000) + 1))
    bottom = max(top + 2, min(h, round(y2n * (h - 1) / 1000) + 1))
    crop = image.crop((left, top, right, bottom))
    if crop.width < upscale_min_width:
        scale = min(4.0, upscale_min_width / max(1, crop.width))
        crop = crop.resize((round(crop.width * scale), round(crop.height * scale)),
                           Image.Resampling.LANCZOS)
    base = crop.convert("RGBA")
    overlay = Image.new("RGBA", base.size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(overlay)
    cw, ch = base.size
    font = ImageFont.load_default()
    step = 20 if max(wn, hn) <= 220 else 50
    first_x = ((x1n + step - 1) // step) * step
    first_y = ((y1n + step - 1) // step) * step
    for gx in range(first_x, x2n, step):
        px = round((gx - x1n) * (cw - 1) / max(1, x2n - x1n))
        draw.line([(px + 1, 0), (px + 1, ch - 1)], fill=(0, 0, 0, 40), width=1)
        draw.line([(px, 0), (px, ch - 1)], fill=(120, 235, 255, 85), width=1)
        label = str(gx)
        bbox = draw.textbbox((0, 0), label, font=font)
        tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
        tx = max(1, min(cw - tw - 5, px - tw // 2 - 2))
        for ty in (1, max(1, ch - th - 4)):
            draw.rectangle([tx, ty, tx + tw + 4, ty + th + 3], fill=(10, 14, 22, 195))
            draw.text((tx + 2, ty + 1 - bbox[1]), label, fill=(240, 252, 255, 250), font=font)
    for gy in range(first_y, y2n, step):
        py = round((gy - y1n) * (ch - 1) / max(1, y2n - y1n))
        draw.line([(0, py + 1), (cw - 1, py + 1)], fill=(0, 0, 0, 40), width=1)
        draw.line([(0, py), (cw - 1, py)], fill=(120, 235, 255, 85), width=1)
        label = str(gy)
        bbox = draw.textbbox((0, 0), label, font=font)
        tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
        ly = max(1, min(ch - th - 4, py - th // 2 - 1))
        for lx in (1, max(1, cw - tw - 5)):
            draw.rectangle([lx, ly, lx + tw + 4, ly + th + 3], fill=(10, 14, 22, 195))
            draw.text((lx + 2, ly + 1 - bbox[1]), label, fill=(240, 252, 255, 250), font=font)
    composed = Image.alpha_composite(base, overlay).convert("RGB")
    return jpeg_bytes(composed), [x1n, y1n, x2n, y2n]


def clipped(bounds, monitor):
    left = max(bounds.left, monitor["left"])
    top = max(bounds.top, monitor["top"])
    right = min(bounds.left + bounds.width, monitor["left"] + monitor["width"])
    bottom = min(bounds.top + bounds.height, monitor["top"] + monitor["height"])
    if right - left < 8 or bottom - top < 8:
        raise RuntimeError("The selected window is outside the visible desktop.")
    return Bounds(left, top, right - left, bottom - top)


def fingerprint(image):
    return image.convert("L").resize((128, 96), Image.Resampling.BILINEAR).tobytes()


def difference(a, b):
    if len(a) != len(b) or not a:
        return 1.0
    left = Image.frombytes("L", (len(a), 1), a)
    right = Image.frombytes("L", (len(b), 1), b)
    return ImageStat.Stat(ImageChops.difference(left, right)).mean[0] / 255


def scene_changed(a, b):
    """Detect local changes as well as changes across the whole view."""
    if len(a) != 128 * 96 or len(b) != len(a):
        return True
    if a == b:
        return False
    left = Image.frombytes("L", (128, 96), a)
    right = Image.frombytes("L", (128, 96), b)
    delta = ImageChops.difference(left, right)
    if ImageStat.Stat(delta).mean[0] / 255 > 0.0015:
        return True
    bounds = delta.getbbox()
    if not bounds:
        return False
    for y in range((bounds[1] // 16) * 16, bounds[3], 16):
        for x in range((bounds[0] // 16) * 16, bounds[2], 16):
            tile = delta.crop((x, y, x + 16, y + 16))
            if ImageStat.Stat(tile).mean[0] / 255 > 0.035:
                return True
    return False


def region_difference(a, b, x, y, radius=8):
    if len(a) != 128 * 96 or len(b) != len(a):
        return 1.0
    cx, cy = round(x * 127 / 1000), round(y * 95 / 1000)
    total = count = 0
    for row in range(max(0, cy-radius), min(96, cy+radius+1)):
        for col in range(max(0, cx-radius), min(128, cx+radius+1)):
            i = row * 128 + col
            total += abs(a[i] - b[i])
            count += 1
    return total / (255 * max(1, count))


def visually_changed(a, b):
    if len(a) != 128 * 96 or len(b) != len(a):
        return a != b
    if difference(a, b) > 0.008:
        return True
    return any(region_difference(a, b, x, y) > 0.035
               for x in range(60, 1000, 125) for y in range(75, 1000, 150))


def grab_image(grabber, hwnd, width, fast=False):
    if hwnd:
        bounds = bounds_of(hwnd)
    else:
        m = grabber.monitors[0]
        bounds = Bounds(m["left"], m["top"], m["width"], m["height"])
    bounds = clipped(bounds, grabber.monitors[0])
    shot = grabber.grab({"left": bounds.left, "top": bounds.top,
                         "width": bounds.width, "height": bounds.height})
    image = Image.frombytes("RGB", shot.size, shot.bgra, "raw", "BGRX")
    if image.width > width:
        image.thumbnail((width, 10000), Image.Resampling.BILINEAR if fast else Image.Resampling.LANCZOS)
    return bounds, image


def capture_image(hwnd, width):
    with mss.mss() as grabber:
        return grab_image(grabber, hwnd, width)


def jpeg_bytes(image, quality=85):
    buffer = BytesIO()
    image.save(buffer, "JPEG", quality=int(quality), optimize=False)
    return buffer.getvalue()


def observe(hwnd, width, with_elements=True):
    bounds, image = capture_image(hwnd, width)
    return observe_image(hwnd, bounds, image, with_elements)


def _collect_controls(hwnd, bounds, image, ocr_fallback=False):
    from computer.accessibility import _PASSIVE_OVERLAY_PROCESSES, elements, taskbar_hwnd
    from computer.browser_bridge import SHARED_BRIDGE
    from computer.windows import process_id, process_name, user, window_available
    raw_controls = []
    controls = []
    scan_hwnd = hwnd
    max_seconds = 0.28
    limit = 240
    if not scan_hwnd:
        fg = int(user.GetForegroundWindow() or 0)
        if fg and process_id(fg) != os.getpid() and window_available(fg):
            fg_title = (title_of(fg) or "").strip().casefold()
            fg_proc = process_name(fg)
            if fg_title != "program manager" and fg_proc not in _PASSIVE_OVERLAY_PROCESSES:
                scan_hwnd = fg
    if scan_hwnd:
        raw_controls = list(elements(scan_hwnd, bounds, limit=limit, max_seconds=max_seconds) or [])
        for item in raw_controls:
            item.setdefault("hwnd", scan_hwnd)
        # Prioritize focused/content controls below Chrome/app toolbars so large
        # bookmark bars do not crowd out web page links, search inputs, or video controls.
        chrome_cutoff = bounds.top + min(130, int(bounds.height * 0.16))
        prioritized = []
        chrome = []
        for item in raw_controls:
            if item.get("focused") or item.get("type") in ("Edit", "Document") or item["y"] >= chrome_cutoff:
                prioritized.append(item)
            else:
                chrome.append(item)
        controls = prioritized[:75] + chrome[:max(0, 95 - min(75, len(prioritized)))]
        if len(controls) < 95:
            seen_ids = {id(c) for c in controls}
            controls.extend(c for c in raw_controls if id(c) not in seen_ids)
            controls = controls[:95]
        # Merge fresh Chrome/Edge extension DOM elements when available for this browser,
        # placing them right after top focused/content items so compact prompts see them.
        if SHARED_BRIDGE.running and process_name(scan_hwnd) in {"chrome.exe", "msedge.exe", "brave.exe"}:
            dom = SHARED_BRIDGE.current_elements(bounds=bounds, limit=45)
            if dom:
                focused_top = [c for c in controls if c.get("focused") or c.get("type") in ("Edit", "Document")][:6]
                dom_keys = {(round(d["x"] / 12), round(d["y"] / 12)) for d in dom}
                rest = [c for c in controls if c not in focused_top and (round(c["x"] / 12), round(c["y"] / 12)) not in dom_keys]
                for d in dom:
                    d.setdefault("hwnd", scan_hwnd)
                controls = (focused_top + dom + rest)[:95]
    if not hwnd and not controls:
        tray = taskbar_hwnd()
        if tray:
            controls = list(elements(tray, bounds, limit=120, max_seconds=0.20) or [])
            for item in controls:
                item.setdefault("hwnd", tray)
    if ocr_fallback and len(controls) < 4 and image is not None:
        from computer.ocr import ocr_elements
        ocr_items = ocr_elements(image, bounds, limit=25)
        seen = {(round(c["x"] / 12), round(c["y"] / 12)) for c in controls}
        for o in ocr_items:
            key = (round(o["x"] / 12), round(o["y"] / 12))
            if key not in seen:
                seen.add(key)
                controls.append(o)
    for index, item in enumerate(controls):
        item["id"] = index
    return controls


def observe_image(hwnd, bounds, image, with_elements=True, ocr_fallback=False, encode_jpeg=True):
    from computer.windows import windows
    if not with_elements:
        jpeg = gridded_jpeg_bytes(image) if encode_jpeg and image is not None else b""
        return Observation(hwnd, title_of(hwnd) if hwnd else "Desktop", bounds, jpeg,
                           fingerprint(image), [], [])
    # Reuse persistent pool threads so COM UIA apartments remain alive without leaking.
    ctrl_future = _OBS_POOL.submit(_collect_controls, hwnd, bounds, image, ocr_fallback)
    win_future = _OBS_POOL.submit(windows, True)
    jpeg = gridded_jpeg_bytes(image) if encode_jpeg and image is not None else b""
    controls = ctrl_future.result()
    available = [{"id": i, "hwnd": w.hwnd, "title": w.title[:100]}
                 for i, w in enumerate(win_future.result()[:25])]
    return Observation(hwnd, title_of(hwnd) if hwnd else "Desktop", bounds, jpeg,
                       fingerprint(image), controls, available)

