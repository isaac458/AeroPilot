"""Read visible Windows UI Automation control names and bounds."""
import ctypes
from ctypes import wintypes as w
import os
import threading
import time

INTERACTIVE_TYPES = {
    "Button", "Edit", "ComboBox", "TabItem", "MenuItem", "Hyperlink", "ListItem",
    "TreeItem", "CheckBox", "RadioButton", "DataItem", "Document", "Slider",
    "Spinner", "SplitButton",
}

_UIA_TYPE_NAMES = (
    "Button", "CheckBox", "ComboBox", "Edit", "Hyperlink", "ListItem",
    "MenuItem", "RadioButton", "Slider", "Spinner", "TabItem", "TreeItem",
    "DataItem", "Document", "SplitButton",
)
_THREAD_LOCAL = threading.local()

_PASSIVE_OVERLAY_PROCESSES = {
    "nvidia overlay.exe", "nvsphelper64.exe", "nvidia share.exe",
    "gamebar.exe", "xboxgamebar.exe", "amdow.exe",
}
_PASSIVE_OVERLAY_NAMES = {
    "nvidia geforce overlay", "geforce experience", "game bar", "xbox game bar",
}


def taskbar_hwnd():
    """Return the Windows taskbar handle (Shell_TrayWnd), or 0."""
    try:
        return int(ctypes.windll.user32.FindWindowW("Shell_TrayWnd", None) or 0)
    except (AttributeError, OSError):
        return 0


def _is_sensitive_name(name):
    folded = str(name or "").casefold()
    return "password" in folded or "كلمة المرور" in folded or "كلمه المرور" in folded


def _safe_control_value(item, info, name, control_type):
    if control_type not in ("Edit", "ComboBox"):
        return ""
    if bool(getattr(info, "is_password", False)) or _is_sensitive_name(name):
        return ""
    try:
        value = item.iface_value.CurrentValue
        if isinstance(value, str) and value.strip():
            return value.strip()[:80]
    except Exception:
        pass
    return ""


def _uia_context():
    ctx = getattr(_THREAD_LOCAL, "uia_ctx", None)
    if ctx is not None:
        return ctx
    import comtypes
    import comtypes.client
    try:
        comtypes.CoInitialize()
    except OSError:
        pass
    uiac = comtypes.client.GetModule("UIAutomationCore.dll")
    uia = comtypes.CoCreateInstance(
        uiac.CUIAutomation._reg_clsid_,
        interface=uiac.IUIAutomation,
        clsctx=comtypes.CLSCTX_INPROC_SERVER,
    )
    cache_req = uia.CreateCacheRequest()
    for pid in (
        uiac.UIA_NamePropertyId,
        uiac.UIA_ControlTypePropertyId,
        uiac.UIA_BoundingRectanglePropertyId,
        uiac.UIA_IsEnabledPropertyId,
        uiac.UIA_IsOffscreenPropertyId,
        uiac.UIA_HasKeyboardFocusPropertyId,
        uiac.UIA_IsPasswordPropertyId,
        uiac.UIA_ValueValuePropertyId,
        uiac.UIA_ProcessIdPropertyId,
    ):
        cache_req.AddProperty(pid)
    cache_req.TreeScope = uiac.TreeScope_Element
    type_map = {}
    conds = []
    for type_name in _UIA_TYPE_NAMES:
        tid = getattr(uiac, f"UIA_{type_name}ControlTypeId", None)
        if isinstance(tid, int):
            type_map[tid] = type_name
            conds.append(uia.CreatePropertyCondition(uiac.UIA_ControlTypePropertyId, tid))
    cond = conds[0]
    for extra in conds[1:]:
        cond = uia.CreateOrCondition(cond, extra)
    ctx = (uiac, uia, cache_req, cond, type_map)
    _THREAD_LOCAL.uia_ctx = ctx
    return ctx


def _elements_com(hwnd, bounds, limit=250, max_seconds=0.0):
    uiac, uia, cache_req, cond, type_map = _uia_context()
    root = uia.ElementFromHandle(int(hwnd))
    if not root:
        return []
    deadline = (time.monotonic() + max_seconds) if max_seconds and max_seconds > 0 else 0.0
    arr = root.FindAllBuildCache(uiac.TreeScope_Descendants, cond, cache_req)
    total = int(getattr(arr, "Length", 0) or 0)
    interactive = []
    for i in range(total):
        if deadline and (i & 15) == 0 and time.monotonic() >= deadline:
            break
        try:
            item = arr.GetElement(i)
            name = (item.CachedName or "").strip()
            if not name:
                continue
            if bool(item.CachedIsOffscreen):
                continue
            rect = item.CachedBoundingRectangle
            rw = rect.right - rect.left
            rh = rect.bottom - rect.top
            if rw < 2 or rh < 2:
                continue
            x, y = (rect.left + rect.right) // 2, (rect.top + rect.bottom) // 2
            if not (bounds.left <= x < bounds.left + bounds.width and
                    bounds.top <= y < bounds.top + bounds.height):
                continue
            control_type = type_map.get(int(item.CachedControlType), "")
            if not control_type:
                continue
            entry = {
                "id": len(interactive),
                "name": name[:100],
                "type": control_type,
                "x": x,
                "y": y,
                "rect": (rect.left, rect.top, rect.right, rect.bottom),
                "enabled": bool(item.CachedIsEnabled),
                "focused": bool(item.CachedHasKeyboardFocus),
            }
            if control_type in ("Edit", "ComboBox") and not bool(item.CachedIsPassword) and not _is_sensitive_name(name):
                try:
                    raw_val = item.GetCachedPropertyValue(uiac.UIA_ValueValuePropertyId)
                    if isinstance(raw_val, str) and raw_val.strip():
                        entry["value"] = raw_val.strip()[:80]
                except Exception:
                    pass
            interactive.append(entry)
            if len(interactive) >= limit:
                break
        except Exception:
            continue
    return interactive


def _elements_pywinauto(hwnd, bounds, limit=250, max_seconds=0.0):
    deadline = (time.monotonic() + max_seconds) if max_seconds and max_seconds > 0 else 0.0
    from pywinauto import Desktop
    window = Desktop(backend="uia").window(handle=hwnd).wrapper_object()
    descendants = window.descendants()
    interactive = []
    other = []
    for item in descendants:
        if deadline and time.monotonic() >= deadline:
            break
        try:
            info = item.element_info
            name = (info.name or "").strip()
            control_type = info.control_type or ""
            if not name or control_type in ("Window", "Pane", "Group", "Text"):
                continue
            visible = getattr(info, "visible", None)
            if visible is None:
                visible = item.is_visible()
            if not visible:
                continue
            rect = info.rectangle
            x, y = (rect.left + rect.right) // 2, (rect.top + rect.bottom) // 2
            if not (bounds.left <= x < bounds.left + bounds.width and
                    bounds.top <= y < bounds.top + bounds.height):
                continue
            enabled_attr = getattr(info, "enabled", None)
            if enabled_attr is not None:
                enabled = bool(enabled_attr)
            else:
                try:
                    enabled = bool(item.is_enabled())
                except Exception:
                    enabled = True
            if control_type in ("Edit", "Document", "ComboBox"):
                try:
                    focused = bool(item.has_keyboard_focus())
                except Exception:
                    focused = False
            else:
                focused = False
            entry = {
                "id": 0, "name": name[:100], "type": control_type, "x": x, "y": y,
                "rect": (rect.left, rect.top, rect.right, rect.bottom),
                "enabled": enabled, "focused": focused,
            }
            value = _safe_control_value(item, info, name, control_type)
            if value:
                entry["value"] = value
            if control_type in INTERACTIVE_TYPES:
                interactive.append(entry)
            else:
                other.append(entry)
            if len(interactive) >= limit:
                break
        except Exception:
            continue
    result = (interactive + other)[:limit]
    for index, entry in enumerate(result):
        entry["id"] = index
    return result


def elements(hwnd, bounds, limit=250, max_seconds=0.0):
    try:
        return _elements_com(hwnd, bounds, limit=limit, max_seconds=max_seconds)
    except Exception:
        pass
    try:
        return _elements_pywinauto(hwnd, bounds, limit=limit, max_seconds=max_seconds)
    except Exception:
        return []


def is_passive_overlay_element(element):
    """Return True when ElementFromPoint landed on a passive transparent overlay."""
    if not isinstance(element, dict):
        return False
    pid = int(element.get("pid") or 0)
    if pid and pid == os.getpid():
        return True
    if pid:
        from computer import windows as _win
        handle = _win.kernel.OpenProcess(0x1000, False, pid)
        if handle:
            try:
                size = w.DWORD(32768)
                buf = ctypes.create_unicode_buffer(size.value)
                if _win.kernel.QueryFullProcessImageNameW(handle, 0, buf, ctypes.byref(size)):
                    if os.path.basename(buf.value).casefold() in _PASSIVE_OVERLAY_PROCESSES:
                        return True
            finally:
                _win.kernel.CloseHandle(handle)
    names = [str(element.get("name", ""))] + [str(n) for n in (element.get("names", ()) or ())]
    return any(n.strip().casefold() in _PASSIVE_OVERLAY_NAMES for n in names if n)


def underlying_element_at_point(x, y, preferred_hwnd=0):
    """Probe the real window/taskbar control at (x, y) beneath a passive overlay."""
    from computer import windows as _win
    px, py = int(x), int(y)
    candidates = []
    seen = set()

    def _add_candidate(cand_hwnd):
        cand_hwnd = int(cand_hwnd or 0)
        if not cand_hwnd or cand_hwnd in seen or not _win.window_available(cand_hwnd):
            return
        if _win.process_id(cand_hwnd) == os.getpid():
            return
        if _win.process_name(cand_hwnd) in _PASSIVE_OVERLAY_PROCESSES:
            return
        if (_win.title_of(cand_hwnd) or "").strip().casefold() in _PASSIVE_OVERLAY_NAMES:
            return
        try:
            b = _win.bounds_of(cand_hwnd)
        except Exception:
            return
        if b.left <= px < b.left + b.width and b.top <= py < b.top + b.height:
            seen.add(cand_hwnd)
            candidates.append((cand_hwnd, b))

    _add_candidate(preferred_hwnd)
    _add_candidate(taskbar_hwnd())
    for win_info in _win.windows(include_minimized=False)[:12]:
        _add_candidate(win_info.hwnd)
        if len(candidates) >= 3:
            break

    for cand_hwnd, cand_bounds in candidates:
        items = elements(cand_hwnd, cand_bounds, limit=180, max_seconds=0.18)
        containing = []
        nearest = None
        best_dist = 25 * 25
        for item in items:
            rect = item.get("rect")
            if not rect or len(rect) != 4:
                continue
            l, t, r, b = rect
            if (l - 4) <= px <= (r + 4) and (t - 4) <= py <= (b + 4):
                area = max(1, (r - l) * (b - t))
                containing.append((area, item))
            else:
                dx = px - int(item.get("x", 0))
                dy = py - int(item.get("y", 0))
                d2 = dx * dx + dy * dy
                if d2 < best_dist:
                    best_dist = d2
                    nearest = item
        chosen = min(containing, key=lambda pair: pair[0])[1] if containing else nearest
        if chosen is not None:
            win_title = (_win.title_of(cand_hwnd) or "").strip()[:100]
            cname = str(chosen.get("name", ""))
            names = [cname] if cname else []
            if win_title and win_title not in names:
                names.append(win_title)
            return {
                "name": cname,
                "names": names,
                "type": chosen.get("type", ""),
                "rect": chosen.get("rect"),
            }
    return None


def element_at_point(x, y):
    """Inspect the live UI Automation control (plus immediate parent labels) under (x, y)."""
    try:
        uiac, uia, cache_req, _cond, type_map = _uia_context()
        pt = w.POINT(int(x), int(y))
        item = uia.ElementFromPointBuildCache(pt, cache_req)
        if item is not None:
            name = (item.CachedName or "").strip()[:100]
            control_type = type_map.get(int(item.CachedControlType), str(item.CachedControlType))
            rect = item.CachedBoundingRectangle
            pid = int(getattr(item, "CachedProcessId", 0) or 0)
            names = [name] if name else []
            try:
                walker = uia.ControlViewWalker
                cur = item
                for _ in range(8):
                    parent = walker.GetParentElement(cur)
                    if not parent:
                        break
                    p_name = (parent.CurrentName or "").strip()[:100]
                    if p_name and p_name not in names:
                        names.append(p_name)
                    cur = parent
            except Exception:
                pass
            result = {
                "name": name,
                "names": names,
                "type": control_type,
                "rect": (rect.left, rect.top, rect.right, rect.bottom),
                "pid": pid,
            }
            if is_passive_overlay_element(result):
                underlying = underlying_element_at_point(x, y)
                if underlying is not None:
                    return underlying
            return result
    except Exception:
        pass
    try:
        from pywinauto import Desktop
        item = Desktop(backend="uia").from_point(int(x), int(y))
        if item is None:
            return None
        info = item.element_info
        rect = info.rectangle
        name = (info.name or "").strip()[:100]
        return {
            "name": name,
            "names": [name] if name else [],
            "type": info.control_type or "",
            "rect": (rect.left, rect.top, rect.right, rect.bottom),
        }
    except Exception:
        return None


def _try_native_uia_action(item, control_type, control=None):
    """Invoke native UIA Invoke/Select/Toggle patterns before falling back to mouse."""
    from pywinauto.uia_defines import NoPatternInterfaceError
    if control_type in ("TabItem", "ListItem", "TreeItem", "RadioButton"):
        try:
            pattern = item.iface_selection_item
            if control:
                control.check_active()
            pattern.Select()
            return True
        except NoPatternInterfaceError:
            pass
    if control_type == "CheckBox":
        try:
            pattern = item.iface_toggle
            if control:
                control.check_active()
            pattern.Toggle()
            return True
        except NoPatternInterfaceError:
            pass
    try:
        pattern = item.iface_invoke
        if control:
            control.check_active()
        pattern.Invoke()
        return True
    except NoPatternInterfaceError:
        return False


def activate_control(hwnd, expected, control=None):
    """Resolve a previously observed control again before activating it natively."""
    from pywinauto import Desktop
    window = Desktop(backend="uia").window(handle=hwnd).wrapper_object()
    for item in window.descendants():
        info = item.element_info
        rect = info.rectangle
        same = ((info.name or "").strip()[:100] == expected["name"] and
                info.control_type == expected["type"] and
                (rect.left, rect.top, rect.right, rect.bottom) == expected["rect"])
        if not same or not item.is_visible() or not item.is_enabled():
            continue
        return _try_native_uia_action(item, info.control_type or "", control=control)
    raise RuntimeError("The selected control changed. Observe the window again.")

