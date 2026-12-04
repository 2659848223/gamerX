"""ctypes bindings for Windows display checks, SendInput, and the emergency chord."""

from __future__ import annotations

import ctypes as ct
import logging
import sys
import threading
from collections.abc import Callable
from ctypes import wintypes as wt

_logger = logging.getLogger(__name__)
_DWORD = ct.c_uint32
_LONG = ct.c_int32
_ULONG_PTR = ct.c_size_t

INPUT_MOUSE = 0
INPUT_KEYBOARD = 1
KEYEVENTF_EXTENDEDKEY = 0x0001
KEYEVENTF_KEYUP = 0x0002
KEYEVENTF_SCANCODE = 0x0008
MOUSEEVENTF_MOVE = 0x0001
MOUSEEVENTF_LEFTDOWN = 0x0002
MOUSEEVENTF_LEFTUP = 0x0004
MOUSEEVENTF_RIGHTDOWN = 0x0008
MOUSEEVENTF_RIGHTUP = 0x0010
MOUSEEVENTF_MIDDLEDOWN = 0x0020
MOUSEEVENTF_MIDDLEUP = 0x0040
MOUSEEVENTF_WHEEL = 0x0800
MOUSEEVENTF_MOVE_NOCOALESCE = 0x2000

_WM_KEYDOWN = 0x0100
_WM_KEYUP = 0x0101
_WM_SYSKEYDOWN = 0x0104
_WM_SYSKEYUP = 0x0105
_WM_QUIT = 0x0012
_WH_KEYBOARD_LL = 13
_LLKHF_INJECTED = 0x0010
_VK_F12 = 0x7B
_CTRL_KEYS = frozenset({0x11, 0xA2, 0xA3})


class MouseInput(ct.Structure):
    dx: int
    dy: int
    mouseData: int
    dwFlags: int

    _fields_ = [
        ("dx", _LONG),
        ("dy", _LONG),
        ("mouseData", _DWORD),
        ("dwFlags", _DWORD),
        ("time", _DWORD),
        ("dwExtraInfo", _ULONG_PTR),
    ]


class KeyInput(ct.Structure):
    wVk: int
    wScan: int
    dwFlags: int

    _fields_ = [
        ("wVk", ct.c_uint16),
        ("wScan", ct.c_uint16),
        ("dwFlags", _DWORD),
        ("time", _DWORD),
        ("dwExtraInfo", _ULONG_PTR),
    ]


class _HardwareInput(ct.Structure):
    _fields_ = [
        ("uMsg", _DWORD),
        ("wParamL", ct.c_uint16),
        ("wParamH", ct.c_uint16),
    ]


class _InputPayload(ct.Union):
    mi: MouseInput
    ki: KeyInput

    _fields_ = [("mi", MouseInput), ("ki", KeyInput), ("hi", _HardwareInput)]


class Input(ct.Structure):
    type: int
    payload: _InputPayload

    _fields_ = [("type", _DWORD), ("payload", _InputPayload)]

    @classmethod
    def keyboard(cls, scan_code: int, flags: int) -> Input:
        payload = _InputPayload()
        payload.ki = KeyInput(0, scan_code, flags, 0, 0)
        return cls(INPUT_KEYBOARD, payload)

    @classmethod
    def mouse(cls, flags: int, dx: int = 0, dy: int = 0, data: int = 0) -> Input:
        payload = _InputPayload()
        payload.mi = MouseInput(dx, dy, _DWORD(data).value, flags, 0, 0)
        return cls(INPUT_MOUSE, payload)


class _KeyboardHookEvent(ct.Structure):
    vkCode: int
    flags: int

    _fields_ = [
        ("vkCode", _DWORD),
        ("scanCode", _DWORD),
        ("flags", _DWORD),
        ("time", _DWORD),
        ("dwExtraInfo", _ULONG_PTR),
    ]


class _MonitorInfo(ct.Structure):
    size: int
    monitor: wt.RECT

    _fields_ = [
        ("size", _DWORD),
        ("monitor", wt.RECT),
        ("work", wt.RECT),
        ("flags", _DWORD),
    ]


class _EmergencyChord:
    """Track only physical Control/F12 transitions from the hook stream."""

    def __init__(self) -> None:
        self._control: set[int] = set()
        self._f12_down = False

    def feed(self, vk: int, flags: int, pressed: bool) -> bool:
        if flags & _LLKHF_INJECTED:
            return False
        if vk in _CTRL_KEYS:
            if pressed:
                self._control.add(vk)
            else:
                self._control.discard(vk)
        if vk != _VK_F12:
            return False
        triggered = pressed and not self._f12_down and bool(self._control)
        self._f12_down = pressed
        return triggered


class Win32Input:
    def __init__(self) -> None:
        if sys.platform != "win32":
            raise OSError("Windows runtime is required")
        self.user32 = ct.WinDLL("user32", use_last_error=True)
        self.kernel32 = ct.WinDLL("kernel32", use_last_error=True)
        self.user32.SendInput.argtypes = (wt.UINT, ct.POINTER(Input), ct.c_int)
        self.user32.SendInput.restype = wt.UINT
        self.user32.SystemParametersInfoW.argtypes = (wt.UINT, wt.UINT, wt.LPVOID, wt.UINT)
        self.user32.SystemParametersInfoW.restype = wt.BOOL
        self.user32.SetThreadDpiAwarenessContext.argtypes = (ct.c_void_p,)
        self.user32.SetThreadDpiAwarenessContext.restype = ct.c_void_p
        self.user32.MonitorFromPoint.argtypes = (wt.POINT, wt.DWORD)
        self.user32.MonitorFromPoint.restype = wt.HMONITOR
        self.user32.GetMonitorInfoW.argtypes = (wt.HMONITOR, ct.POINTER(_MonitorInfo))
        self.user32.GetMonitorInfoW.restype = wt.BOOL
        self.user32.CreateWindowExW.argtypes = (
            wt.DWORD, wt.LPCWSTR, wt.LPCWSTR, wt.DWORD, ct.c_int, ct.c_int,
            ct.c_int, ct.c_int, wt.HWND, wt.HMENU, wt.HINSTANCE, wt.LPVOID,
        )
        self.user32.CreateWindowExW.restype = wt.HWND
        self.user32.DestroyWindow.argtypes = (wt.HWND,)
        self.user32.DestroyWindow.restype = wt.BOOL
        self.user32.GetDpiForWindow.argtypes = (wt.HWND,)
        self.user32.GetDpiForWindow.restype = wt.UINT

    def display(self) -> tuple[int, int, int]:
        previous_dpi = self.user32.SetThreadDpiAwarenessContext(ct.c_void_p(-4))
        if not previous_dpi:
            raise ct.WinError(ct.get_last_error())
        try:
            monitor = self.user32.MonitorFromPoint(wt.POINT(0, 0), 1)
            info = _MonitorInfo()
            info.size = ct.sizeof(info)
            if not self.user32.GetMonitorInfoW(monitor, ct.byref(info)):
                raise ct.WinError(ct.get_last_error())
            rect = info.monitor
            window = self.user32.CreateWindowExW(
                0, "STATIC", "", 0x80000000, rect.left, rect.top, 1, 1,
                None, None, None, None,
            )
            if not window:
                raise ct.WinError(ct.get_last_error())
            try:
                dpi = self.user32.GetDpiForWindow(window)
            finally:
                self.user32.DestroyWindow(window)
            if not dpi:
                raise OSError("could not determine monitor DPI")
            return rect.right - rect.left, rect.bottom - rect.top, int(dpi)
        finally:
            self.user32.SetThreadDpiAwarenessContext(previous_dpi)

    def pointer_acceleration(self) -> bool:
        parameters = (ct.c_int * 3)()
        if not self.user32.SystemParametersInfoW(0x0003, 0, ct.byref(parameters), 0):
            raise ct.WinError(ct.get_last_error())
        return bool(parameters[2])

    def send_input(self, events: list[Input]) -> tuple[int, int]:
        inputs = (Input * len(events))(*events)
        ct.set_last_error(0)
        count = int(self.user32.SendInput(len(inputs), inputs, ct.sizeof(Input)))
        return count, ct.get_last_error()

    def emergency_hook(self, callback: Callable[[], None]) -> GlobalEmergencyHook:
        return GlobalEmergencyHook(self.user32, self.kernel32, callback)


class GlobalEmergencyHook:
    def __init__(
        self, user32: ct.WinDLL, kernel32: ct.WinDLL, callback: Callable[[], None]
    ) -> None:
        self._user32 = user32
        self._kernel32 = kernel32
        self._callback = callback
        self._ready = threading.Event()
        self._stopping = threading.Event()
        self._thread_id = 0
        self._error: Exception | None = None
        self._thread = threading.Thread(target=self._listen, name="Ctrl+F12", daemon=True)
        self._user32.PostThreadMessageW.argtypes = (wt.DWORD, wt.UINT, wt.WPARAM, wt.LPARAM)
        self._user32.PostThreadMessageW.restype = wt.BOOL

    def start(self) -> None:
        self._thread.start()
        if not self._ready.wait(timeout=3):
            self.stop()
            raise TimeoutError("Ctrl+F12 hook installation timed out")
        if self._error is not None:
            raise self._error

    def stop(self) -> None:
        self._stopping.set()
        if self._thread_id:
            self._user32.PostThreadMessageW(self._thread_id, _WM_QUIT, 0, 0)
        if self._thread.is_alive():
            self._thread.join(timeout=3)
        if self._thread.is_alive():
            raise TimeoutError("Ctrl+F12 hook shutdown timed out")

    def _listen(self) -> None:
        user32 = self._user32
        kernel32 = self._kernel32
        hook_type = ct.WINFUNCTYPE(ct.c_ssize_t, ct.c_int, wt.WPARAM, wt.LPARAM)
        user32.SetWindowsHookExW.argtypes = (ct.c_int, hook_type, wt.HINSTANCE, wt.DWORD)
        user32.SetWindowsHookExW.restype = wt.HANDLE
        user32.CallNextHookEx.argtypes = (wt.HANDLE, ct.c_int, wt.WPARAM, wt.LPARAM)
        user32.CallNextHookEx.restype = ct.c_ssize_t
        user32.UnhookWindowsHookEx.argtypes = (wt.HANDLE,)
        user32.UnhookWindowsHookEx.restype = wt.BOOL
        user32.GetMessageW.argtypes = (ct.POINTER(wt.MSG), wt.HWND, wt.UINT, wt.UINT)
        user32.GetMessageW.restype = ct.c_int
        user32.PeekMessageW.argtypes = (
            ct.POINTER(wt.MSG), wt.HWND, wt.UINT, wt.UINT, wt.UINT,
        )
        user32.PeekMessageW.restype = wt.BOOL
        kernel32.GetCurrentThreadId.argtypes = ()
        kernel32.GetCurrentThreadId.restype = wt.DWORD
        kernel32.GetModuleHandleW.argtypes = (wt.LPCWSTR,)
        kernel32.GetModuleHandleW.restype = wt.HMODULE

        chord = _EmergencyChord()

        def on_keyboard(code: int, event: int, address: int) -> int:
            if code == 0 and event in (_WM_KEYDOWN, _WM_KEYUP, _WM_SYSKEYDOWN, _WM_SYSKEYUP):
                key = ct.cast(address, ct.POINTER(_KeyboardHookEvent)).contents
                if chord.feed(key.vkCode, key.flags, event in (_WM_KEYDOWN, _WM_SYSKEYDOWN)):
                    self._callback()
            return int(user32.CallNextHookEx(None, code, event, address))

        callback = hook_type(on_keyboard)
        handle = None
        try:
            message = wt.MSG()
            user32.PeekMessageW(ct.byref(message), None, 0, 0, 0)
            self._thread_id = int(kernel32.GetCurrentThreadId())
            handle = user32.SetWindowsHookExW(
                _WH_KEYBOARD_LL, callback, kernel32.GetModuleHandleW(None), 0
            )
            if not handle:
                raise ct.WinError(ct.get_last_error())
            self._ready.set()
            while not self._stopping.is_set():
                result = int(user32.GetMessageW(ct.byref(message), None, 0, 0))
                if result == 0:
                    break
                if result == -1:
                    raise ct.WinError(ct.get_last_error())
        except Exception as error:
            self._error = error
            if self._ready.is_set():
                _logger.exception("Ctrl+F12 hook failed")
                self._callback()
        finally:
            if handle:
                user32.UnhookWindowsHookEx(handle)
            self._ready.set()
