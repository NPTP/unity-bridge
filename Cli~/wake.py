#!/usr/bin/env python3
"""
Bring a Unity Editor window to the foreground without going through the bridge.

This exists for the moments when the bridge cannot help, which are exactly the moments it is most
needed:

- The package has just been added and the Editor has not imported it yet, so there is no server to
  talk to. Unity imports on focus, so focusing the window is the bootstrap step.
- The project has a compile error, so the Editor is in Safe Mode and no user assemblies load. The
  bridge is not running, and only a person, or this, can get the Editor's attention.
- An unfocused Editor ticks its update loop slowly, so a client verifying a running game wants the
  window in front first.

Windows only, by necessity: there is no portable way to raise another process's window. Elsewhere it
reports that plainly rather than pretending.
"""

from __future__ import annotations

import os
import sys
from typing import List, Optional, Tuple

SHOW_RESTORE = 9


def is_windows() -> bool:
    return os.name == "nt"


def find_editor_windows(project_name: str) -> List[Tuple[int, str]]:
    """Visible top level windows whose title looks like a Unity Editor on this project."""
    import ctypes
    from ctypes import wintypes

    user32 = ctypes.windll.user32
    matches: List[Tuple[int, str]] = []

    callback_type = ctypes.WINFUNCTYPE(ctypes.c_bool, wintypes.HWND, wintypes.LPARAM)

    def visit(window, _parameter):
        if not user32.IsWindowVisible(window):
            return True

        length = user32.GetWindowTextLengthW(window)
        if length <= 0:
            return True

        buffer = ctypes.create_unicode_buffer(length + 1)
        user32.GetWindowTextW(window, buffer, length + 1)
        title = buffer.value

        # Unity titles read "<project> - <scene> - <platform> - Unity <version>".
        if " - Unity " in title and project_name.lower() in title.lower():
            matches.append((int(window), title))
        return True

    user32.EnumWindows(callback_type(visit), 0)
    return matches


def focus(window: int) -> bool:
    import ctypes

    user32 = ctypes.windll.user32
    if user32.IsIconic(window):
        user32.ShowWindow(window, SHOW_RESTORE)

    if user32.SetForegroundWindow(window):
        return True

    # Windows refuses a foreground change from a process that does not already own the
    # foreground. This is the usual way round it.
    user32.SwitchToThisWindow(window, True)
    return True


def wake(project_path: str) -> dict:
    project_name = os.path.basename(os.path.abspath(project_path.rstrip("\\/")))

    if not is_windows():
        return {
            "focused": False,
            "project": project_name,
            "error": "Raising another process's window is only implemented on Windows. "
                     "Click the Unity Editor window instead.",
        }

    windows = find_editor_windows(project_name)
    if not windows:
        return {
            "focused": False,
            "project": project_name,
            "error": "No visible Unity Editor window mentions '%s'. Is the project open?" % project_name,
        }

    window, title = windows[0]
    focused = focus(window)
    return {
        "focused": focused,
        "project": project_name,
        "window": title,
        "others": [other_title for _handle, other_title in windows[1:]],
    }


if __name__ == "__main__":
    import json

    target = sys.argv[1] if len(sys.argv) > 1 else os.getcwd()
    print(json.dumps(wake(target), indent=2))
