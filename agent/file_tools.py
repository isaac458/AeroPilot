"""Direct file and folder actions on the desktop, in Documents and in Downloads.

No mouse or keyboard. Names cannot leave those three places, nothing is overwritten,
deleting goes to the Recycle Bin, and only documents and media are opened.
"""
import os
import shutil
import sys
from pathlib import Path

PLACES = {"desktop": "Desktop", "documents": "Personal",
          "downloads": "{374DE290-123F-4565-9164-39C4925E467B}"}
OPENABLE = {".txt", ".md", ".csv", ".pdf", ".docx", ".xlsx", ".pptx", ".png", ".jpg", ".jpeg",
            ".gif", ".bmp", ".webp", ".mp3", ".wav", ".m4a", ".mp4", ".mkv", ".mov"}
_TEXT = {"type": "string"}
_PLACE = {"type": "string", "enum": list(PLACES)}


def _tool(name, description, more=None, required=()):
    return {"name": name, "description": description, "inputSchema": {"type": "object",
            "properties": {"folder": _PLACE, "name": _TEXT, **(more or {})},
            "required": ["folder", *required]}}


TOOLS = [
    _tool("list_folder", "List what is on the desktop, in Documents or in Downloads, or in a "
          "folder inside them. Call it first when unsure of an exact name."),
    _tool("rename_item", "Rename a file or folder.", {"new_name": _TEXT}, ("name", "new_name")),
    _tool("move_item", "Move a file or folder.", {"to_folder": _PLACE, "to_subfolder": _TEXT},
          ("name", "to_folder")),
    _tool("copy_item", "Copy a file or folder.", {"to_folder": _PLACE, "to_subfolder": _TEXT},
          ("name", "to_folder")),
    _tool("open_item", "Open a folder, a document or a media file.", None, ("name",)),
    _tool("delete_item", "Send a file or folder to the Recycle Bin. Only when the user asked to "
          "delete it.", None, ("name",)),
]
NAMES = {t["name"] for t in TOOLS}


def place(key):
    """The real folder: OneDrive often moves these away from the home folder."""
    try:
        import winreg
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion"
                            r"\Explorer\User Shell Folders") as handle:
            return Path(os.path.expandvars(winreg.QueryValueEx(handle, PLACES[key])[0]))
    except (ImportError, OSError):
        return Path.home() / key.capitalize()


def _inside(folder, name):
    base = place(folder).resolve()
    path = (base / str(name or "")).resolve()
    if path != base and base not in path.parents:
        raise ValueError("That name leaves the folder.")
    return path


def _item(args):
    path = _inside(args["folder"], args.get("name"))
    if path == place(args["folder"]).resolve():
        raise ValueError("Give the name of a file or folder.")
    if not path.exists():
        raise FileNotFoundError(f"Not found: {args.get('name')}. Call list_folder for exact names.")
    return path


def _free(path):
    if path.exists():
        raise FileExistsError(f"Already exists, nothing was changed: {path.name}")
    return path


def list_folder(args):
    path = _inside(args["folder"], args.get("name"))
    entries = sorted(path.iterdir(), key=lambda p: p.name.lower())
    lines = [p.name + ("\\" if p.is_dir() else "") for p in entries[:200]]
    return "\n".join(lines) or "The folder is empty."


def rename_item(args):
    path, new = _item(args), str(args["new_name"]).strip(" .")
    if not new or any(c in new for c in '<>:"/\\|?*'):
        raise ValueError("That is not a valid name.")
    if path.is_file() and not Path(new).suffix:
        new += path.suffix
    elif path.is_file() and Path(new).suffix.lower() != path.suffix.lower():
        raise ValueError("Changing the file type is not allowed.")
    target = _free(path.with_name(new))
    path.rename(target)
    return f"Renamed to: {target}"


def _target(args, path):
    folder = _inside(args["to_folder"], args.get("to_subfolder"))
    if not folder.is_dir():
        raise FileNotFoundError("The destination folder does not exist.")
    if folder == path or path in folder.parents:
        raise ValueError("A folder cannot go inside itself.")
    return _free(folder / path.name)


def move_item(args):
    path = _item(args)
    target = _target(args, path)
    shutil.move(str(path), str(target))
    return f"Moved to: {target}"


def copy_item(args):
    path = _item(args)
    target = _target(args, path)
    (shutil.copytree if path.is_dir() else shutil.copy2)(path, target)
    return f"Copied to: {target}"


def open_item(args):
    path = _item(args)
    if not path.is_dir() and path.suffix.lower() not in OPENABLE:
        raise ValueError("Only folders, documents and media are opened this way.")
    os.startfile(path)
    return f"Opened: {path}"


def recycle(path):
    """To the Recycle Bin. Windows warns first if the item would be lost for good."""
    if sys.platform != "win32":
        raise OSError("The Recycle Bin is only available on Windows.")
    import ctypes
    from ctypes import wintypes

    class Operation(ctypes.Structure):
        _fields_ = [("hwnd", wintypes.HWND), ("wFunc", wintypes.UINT), ("pFrom", wintypes.LPCWSTR),
                    ("pTo", wintypes.LPCWSTR), ("fFlags", wintypes.WORD),
                    ("fAnyOperationsAborted", wintypes.BOOL), ("hNameMappings", ctypes.c_void_p),
                    ("lpszProgressTitle", wintypes.LPCWSTR)]

    # delete, allow undo, no confirmation, no progress box, warn before a permanent delete
    operation = Operation(None, 3, str(path) + "\0", None, 0x40 | 0x10 | 0x4 | 0x4000)
    code = ctypes.windll.shell32.SHFileOperationW(ctypes.byref(operation))
    if code or operation.fAnyOperationsAborted or path.exists():
        raise OSError(f"Not deleted (code {code}).")


def delete_item(args):
    path = _item(args)
    recycle(path)
    return f"Sent to the Recycle Bin: {path.name}"


HANDLERS = {t["name"]: globals()[t["name"]] for t in TOOLS}
