"""Exercise the prototype on an isolated desktop using actual top-level HWNDs."""
import ctypes as C
from ctypes import wintypes as W
import os
from pathlib import Path
import subprocess
import sys
from input_smoke import window_texts, active, api, find, foreground, key, post, presented, rect, u, visible, wait

def chord(letter):
    keys = [0x11, 0x12, 0x10, ord(letter)]
    for vk in keys:
        key(vk, 0, 0, 0)
    for vk in reversed(keys):
        key(vk, 0, 2, 0)

def size(h):
    r = W.RECT()
    assert rect(h, C.byref(r))
    return r.right, r.bottom

app = subprocess.Popen([sys.argv[1]])
control = None
try:
    log = wait(lambda: next((Path(sys.argv[1]).resolve().parent/"logs").glob(f"*-{app.pid}.log"), None), "startup log")
    assert "startup prototype=tray-left-click" in log.read_text()
    h = wait(lambda: find(None, 'DeskCal 1.0.6'), 'widget', 90)
    wait(lambda: presented(h), 'cold reveal', 120)
    for letter in "RTBAQX":
        assert f"hotkey {letter}=True" in log.read_text()
    control = subprocess.Popen([sys.executable, '-c', "import ctypes; ctypes.windll.user32.MessageBoxW(0,'focus','Tray focus control',0)"])
    other = wait(lambda: find(None, 'Tray focus control'), 'other window')
    initial = size(h)
    for number, letter in enumerate(('T', 'B', 'A', 'Q','X','X','X'), 1):
        assert post(h, 0x10, 0, 0)
        wait(lambda: not visible(h), 'tray hidden')
        foreground(other)
        wait(lambda: active() == other, 'external foreground')
        chord(letter)
        wait(lambda: f'trial={number} +1 accepted=True' in log.read_text(), 'probe step')
        if letter == 'X':
            wait(lambda: f'trial={number} chain end' in log.read_text(), 'automatic handoff')
            assert f'trial={number} restore original verified=True' in log.read_text()
            assert f'trial={number} handoff accepted=True' in log.read_text()
            assert size(h) == initial and active() == other
            continue
        if letter == 'Q':
            wait(lambda: f'trial={number} handoff accepted=True' in log.read_text(), 'return foreground')
        assert size(h) == (initial[0], initial[1]+1)
        assert active() == (h if letter in 'TA' else other)
        if letter == 'T':
            assert u.SetWindowPos(h, 0, 0, 0, initial[0]+7, initial[1]+9, 0x16)
        chord('R')
        wait(lambda: size(h) == initial, 'restored size')
        wait(lambda: f'trial={number} restore original verified=True' in log.read_text(), 'readback')
        assert active() == (h if letter in 'TA' else other)
except Exception:
    print(window_texts(app.pid), flush=True)
    for f in (Path(os.environ["LOCALAPPDATA"])/"DeskCal-TrayPrototype"/"logs").glob(f"*-{app.pid}.log"):
        print(f.read_text()[-4000:])
    raise
finally:
    if control: control.terminate()
    app.terminate()
    app.wait()
