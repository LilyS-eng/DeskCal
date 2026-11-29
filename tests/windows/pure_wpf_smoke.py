"""Exercise the diagnostic executable with no browser or in-process test host."""
import ctypes as C
from ctypes import wintypes as W
import os
from pathlib import Path
import subprocess
import sys
import time

u = C.windll.user32
u.SetProcessDpiAwarenessContext(-4)
u.FindWindowW.restype = W.HWND
cb = C.WINFUNCTYPE(W.BOOL, W.HWND, W.LPARAM)
u.PostMessageW.argtypes = [W.HWND, W.UINT, W.WPARAM, W.LPARAM]
dwm = C.windll.dwmapi.DwmGetWindowAttribute
dwm.argtypes = [W.HWND, W.DWORD, C.c_void_p, W.DWORD]


def wait(fn):
    stop = time.monotonic() + 20
    while time.monotonic() < stop:
        result = fn()
        if result:
            return result
        time.sleep(.08)
    raise AssertionError(fn)


def shown(h):
    cloak = W.DWORD()
    return u.IsWindowVisible(h) and dwm(h, 14, C.byref(cloak), 4) == 0 and cloak.value == 0


def click(x, y):
    u.SetCursorPos(x, y)
    u.mouse_event(2, 0, 0, 0, 0)
    u.mouse_event(4, 0, 0, 0, 0)


def bounds(h):
    r = W.RECT()
    assert u.GetWindowRect(h, C.byref(r))
    return r


def tray_windows(pid):
    handles = []
    @cb
    def collect(h, _):
        owner = W.DWORD()
        u.GetWindowThreadProcessId(h, C.byref(owner))
        name = C.create_unicode_buffer(128)
        u.GetClassNameW(h, name, len(name))
        if owner.value == pid and name.value.startswith('WindowsForms10.'):
            handles.append(h)
        return True
    u.EnumWindows(collect, 0)
    return handles


p = subprocess.Popen([sys.argv[1]])
try:
    h = wait(lambda: u.FindWindowW(None, 'DeskCal Acrylic B (WPF only)'))
    wait(lambda: shown(h))
    log = wait(lambda: next((Path(os.environ['LOCALAPPDATA'])/'DeskCal'/'logs').glob(
        f'acrylic-no-webview2-*-{p.pid}.log'), None))
    def records():
        return log.read_text(encoding='utf-8')
    wait(lambda: "DwmSet attr=13 requested=0 hr=00000000" in records())
    # Focus the window as the user would during the preparatory resize.
    area = bounds(h)
    click(area.right-20, area.bottom-18)
    wait(lambda: u.GetForegroundWindow() == h)
    wait(lambda: "WPF grip lostcapture" in records())
    initial_grips = records().count("WPF grip down")
    for key in "DF":
        chord = (0x11, 0x12, ord("D")) if key == "D" else (0x77,)  # VK_F8
        for vk in chord:
            u.keybd_event(vk, 0, 0, 0)
        for vk in reversed(chord):
            u.keybd_event(vk, 0, 2, 0)
        prefix = f"visible probe {key} "
        wait(lambda: prefix + "end" in records())
        section = records().split(prefix + "begin", 1)[1].split(prefix + "end", 1)[0]
        assert section.count("DwmFlush hr=00000000") == int(key == "F")
        assert not any(s in section for s in ("IsVisibleChanged", "DwmSet attr=13", "WM_SIZE "))
        assert shown(h)
    before = bounds(h)
    for vk in (0x11, 0x12, ord("0")):
        u.keybd_event(vk, 0, 0, 0)
    for vk in (ord("0"), 0x12, 0x11):
        u.keybd_event(vk, 0, 2, 0)
    wait(lambda: "full redraw 1 end" in records())
    interval = records().split("full redraw 1 begin")[1].split("full redraw 1 end")[0]
    for stage in ("request InvalidateVisual", "root OnRender", "WPF Rendering"):
        assert interval.count(stage) == 1
    assert not any(s in interval for s in ("WM_SIZE ", "IsVisibleChanged", "DwmSet attr=", "DwmFlush"))
    assert bytes(before) == bytes(bounds(h)) and shown(h)
    for number, key in enumerate("JK", 1):
        for vk in (0x11, 0x12, ord(key)):
            u.keybd_event(vk, 0, 0, 0)
        for vk in (ord(key), 0x12, 0x11):
            u.keybd_event(vk, 0, 2, 0)
        prefix = f"pixel probe {number} {key} "
        wait(lambda: prefix + "end idle" in records())
        block = records().split(prefix + "begin", 1)[1].split(prefix + "end idle", 1)[0]
        assert prefix + "returned first=True/0 restore=True/0" in block
        assert bytes(bounds(h)) == bytes(before)
        if key == "K":
            w, h0 = before.right-before.left, before.bottom-before.top
            sizes = [line.split(" l=")[1].split()[0] for line in block.splitlines() if " WM_SIZE " in line]
            assert sizes == [f"{(height << 16) | w:X}" for height in (h0+1, h0)], sizes
        else:
            assert " WM_SIZE " not in block
    for cycle in range(2):
        r = bounds(h)
        u.SetForegroundWindow(h)
        u.SetCursorPos(r.right-18, r.bottom-18)
        u.mouse_event(2, 0, 0, 0, 0)
        wait(lambda: records().count("WPF grip down") > initial_grips + cycle)
        assert bounds(h).right == r.right and bounds(h).bottom == r.bottom
        for delta in range(4, 24, 4):
            u.SetCursorPos(r.right-18-delta, r.bottom-18-delta)
            time.sleep(.06)
        u.mouse_event(4, 0, 0, 0, 0)
        wait(lambda: bounds(h).right == r.right-20 and bounds(h).bottom == r.bottom-20)
        r = bounds(h)
        click(r.right-18, r.top+14)
        wait(lambda: not u.IsWindowVisible(h))
        # WinForms NotifyIcon callback (WM_USER+1024). Deliver a tray left click.
        for t in tray_windows(p.pid):
            for msg in (0x201, 0x202):
                u.PostMessageW(t, 0x800, 0, msg)
        wait(lambda: shown(h))
    # Give a separate process foreground ownership. No click on DeskCal before L.
    other = subprocess.Popen([sys.executable, "-c", "import ctypes; ctypes.windll.user32.MessageBoxW(0,'control','DeskCal foreground control',0)"])
    try:
        control = wait(lambda: u.FindWindowW(None, "DeskCal foreground control"))
        u.SetForegroundWindow(control)
        wait(lambda: u.GetForegroundWindow() == control)
        original = bounds(h)
        chord = (0x11, 0x12, 0x10, ord("P"))
        for vk in chord:
            u.keybd_event(vk, 0, 0, 0)
        for vk in reversed(chord):
            u.keybd_event(vk, 0, 2, 0)
        wait(lambda: "P end idle" in records())
        block = records().split("P begin Activate", 1)[1].split("P end idle", 1)
        assert "foregroundMatches=False" in block[0].splitlines()[0]
        assert "foregroundMatches=True" in block[1].splitlines()[0]
        assert "P returned accepted=True" in block[0] and " WM_SIZE " not in block[0]
        assert bytes(original) == bytes(bounds(h)) and u.GetForegroundWindow() == h
    finally:
        other.terminate()
        other.wait()
    for number, key in enumerate("LN", 3):
        rect = bounds(h)
        chord = (0x11, 0x12, 0x10, ord(key)) if key == "L" else (0x11, 0x12, ord(key))
        assert f"{key}=True(" in records()
        for vk in chord:
            u.keybd_event(vk, 0, 0, 0)
        for vk in reversed(chord):
            u.keybd_event(vk, 0, 2, 0)
        prefix = f"pixel probe {number} {key} "
        end = "end held" if key == "L" else "end restore=True/0"
        wait(lambda: prefix + end in records())
        block = records().split(prefix + "begin", 1)[1].split(prefix + end, 1)[0]
        assert prefix + "first=True/0" in block
        assert block.count(" WM_SIZE ") == (1 if key == "L" else 2)
        if key == "N":
            assert block.index(" WM_SIZE ") < block.index(prefix+"WPF Rendering") < block.index(prefix+"post-render dispatcher") < block.rindex(" WM_SIZE ")
        else:
            rect.bottom += 1
        assert bytes(bounds(h)) == bytes(rect) and shown(h)
    for vk in (0x11, 0x12, ord('2')):
        u.keybd_event(vk, 0, 0, 0)
    for vk in (ord('2'), 0x12, 0x11):
        u.keybd_event(vk, 0, 2, 0)
    wait(lambda: 'MARK BEFORE_MANUAL_RESIZE browserModules=[]' in records())
    text = records()
    assert text.count('WPF grip down') == initial_grips + 2 and text.count('after Show') >= 2
    assert 'attr38=00000000/3' in text and 'pure WPF surface ready browserModules=[]' in text
    assert 'child Chrome_' not in text and 'snapshotError' not in text
    print('PASS: cold reveal, physical resize, close, tray callback and restore twice, marker and module census.')
except Exception:
    if 'log' in globals():
        print("\n".join(line.split(" | ")[0] for line in records().splitlines()[-40:]))
    raise
finally:
    if p.poll() is None:
        p.terminate()
    p.wait()
