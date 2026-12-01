"""Launch the packaged executable with an external edit control as the input target."""
import ctypes as C
from ctypes import wintypes as W
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from input_smoke import active, find, presented, rect, wait, type_letters

# A separate GUI thread/process must pump messages while DeskCal changes activation.
editor_script = """
import tkinter as tk
root = tk.Tk()
root.title("DeskCal integration keyboard target")
root.geometry("260x60+0+0")
entry = tk.Entry(root)
entry.pack(fill="both", expand=True)
entry.focus_force()
entry.bind("<KeyRelease>", lambda event: print(entry.get(), flush=True))
root.mainloop()
"""

def bounds(hwnd):
    r = W.RECT()
    assert rect(hwnd, C.byref(r))
    return (r.right, r.bottom)

exe = Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
    output = Path(tmp) / "typed.txt"
    with output.open("w") as stream:
        editor = subprocess.Popen([sys.executable, "-c", editor_script], stdout=stream)
        try:
            target = wait(lambda: find(None, "DeskCal integration keyboard target"), "editor")
            wait(lambda: active() == target, "external foreground")
            for cycle in range(3):
                app = subprocess.Popen([exe], env=dict(os.environ, WEBVIEW2_USER_DATA_FOLDER=tmp, DESKCAL_TRACE_REVEAL="1"))
                try:
                    hwnd = wait(lambda: find(None, "DeskCal 1.0.6"), "main window", 60)
                    wait(lambda: presented(hwnd), "first reveal", 60)
                    log = wait(lambda: next((Path(os.environ["LOCALAPPDATA"])/"DeskCal"/"logs").glob(f"reveal-*-{app.pid}.log"), None), "trace")
                    wait(lambda: "revealed route=startup" in log.read_text(), "startup trace")
                    wait(lambda: active() == target, "returned foreground")
                    type_letters("a")
                    wait(lambda: output.read_text().splitlines()[-1:] == ["a"*(cycle+1)], "actual typed character")
                    print("Cold launch", cycle+1, bounds(hwnd), log.read_text(), flush=True)
                finally:
                    app.kill()
                    app.wait()
        finally:
            editor.terminate()
            editor.wait()
