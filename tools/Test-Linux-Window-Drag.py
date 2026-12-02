#!/usr/bin/env python3
"""Exercise native title-bar dragging in the private X11 sandbox, without extra Python packages."""
import ctypes as c
import ctypes.util
import os
import selectors
import subprocess
import sys
import tempfile
import time


def main():
    x11 = c.CDLL(ctypes.util.find_library("X11"))
    xtst = c.CDLL(ctypes.util.find_library("Xtst"))
    display_type, window_type = c.c_void_p, c.c_ulong
    x11.XOpenDisplay.argtypes = [c.c_char_p]
    x11.XOpenDisplay.restype = display_type
    x11.XDefaultRootWindow.argtypes = [display_type]
    x11.XDefaultRootWindow.restype = window_type
    x11.XTranslateCoordinates.argtypes = [display_type, window_type, window_type, c.c_int, c.c_int, c.POINTER(c.c_int), c.POINTER(c.c_int), c.POINTER(window_type)]
    x11.XFlush.argtypes = [display_type]
    x11.XCloseDisplay.argtypes = [display_type]
    xtst.XTestFakeMotionEvent.argtypes = [display_type, c.c_int, c.c_int, c.c_int, c.c_ulong]
    xtst.XTestFakeButtonEvent.argtypes = [display_type, c.c_uint, c.c_int, c.c_ulong]
    display = x11.XOpenDisplay(None)
    if not display:
        raise RuntimeError("An X11 sandbox desktop is required")
    root = x11.XDefaultRootWindow(display)

    def position(window):
        x, y, child = c.c_int(), c.c_int(), window_type()
        if not x11.XTranslateCoordinates(display, window, root, 0, 0, c.byref(x), c.byref(y), c.byref(child)):
            raise RuntimeError("Could not query preview window position")
        return x.value, y.value

    def motion(x, y):
        xtst.XTestFakeMotionEvent(display, -1, x, y, 0)
        x11.XFlush(display)
        time.sleep(0.08)

    def button(pressed):
        xtst.XTestFakeButtonEvent(display, 1, pressed, 0)
        x11.XFlush(display)
        time.sleep(0.08)

    with tempfile.TemporaryDirectory(prefix="fst-window-drag-") as profile:
        # Isolate FST state/settings while retaining the sandbox's initialized font cache.
        env = os.environ | {"XDG_DATA_HOME": profile + "/data", "XDG_CONFIG_HOME": profile + "/config"}
        process = subprocess.Popen(sys.argv[1:] + ["--preview-window-drag"], env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, bufsize=0)
        try:
            with selectors.DefaultSelector() as selector:
                selector.register(process.stdout, selectors.EVENT_READ)
                deadline = time.monotonic() + 30
                window = None
                output = b""
                while time.monotonic() < deadline:
                    if not selector.select(timeout=0.2):
                        if process.poll() is not None:
                            raise RuntimeError("Preview exited before opening a window")
                        continue
                    output += os.read(process.stdout.fileno(), 4096)
                    ready = [line for line in output.splitlines() if line.startswith(b"WINDOW_DRAG_XID=")]
                    if ready:
                        window = int(ready[0].split(b"=", 1)[1])
                        break
                if window is None:
                    raise RuntimeError("Preview window did not become ready: " + output.decode(errors="replace"))
            for name, point in [("blank header", (450, 30)), ("title", (120, 30)), ("top margin", (300, 8))]:
                before = position(window)
                x, y = before[0] + point[0], before[1] + point[1]
                motion(x, y)
                button(True)
                for step in range(1, 6):
                    motion(x + step * 12, y + step * 4)
                button(False)
                after = position(window)
                if abs(after[0] - before[0] - 60) > 3 or abs(after[1] - before[1] - 20) > 3:
                    raise AssertionError(f"Dragging {name} did not move the window: {before} -> {after}")
                print(f"PASS native drag from {name}: {before} -> {after}")
            # The settings control must receive its click instead of starting a move.
            before = position(window)
            motion(before[0] + 580, before[1] + 40)
            button(True)
            motion(before[0] + 600, before[1] + 40)
            button(False)
            if position(window) != before:
                raise AssertionError("Settings button started dragging the window")
            print("PASS header buttons do not start native dragging")
        finally:
            button(False)
            process.terminate()
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
            x11.XCloseDisplay(display)


if __name__ == "__main__":
    main()
