"""Win32 notification-area launcher and non-activating telemetry overlay."""

from __future__ import annotations

import ctypes
import logging
import os
import sys
import time
from collections.abc import Callable
from concurrent.futures import Future, ThreadPoolExecutor
from contextlib import suppress
from ctypes import wintypes
from importlib import import_module

import httpx
from pydantic import BaseModel, ConfigDict, Field, ValidationError

_logger = logging.getLogger(__name__)
_SIZE = (380, 116)
_DEFAULT_GUI_FONT = 17
_TRAY_COMMAND_OPEN = 201
_TRAY_COMMAND_HUD = 202
_TRAY_COMMAND_EXIT = 203


class HudTelemetry(BaseModel):
    model_config = ConfigDict(frozen=True, strict=True)

    thought: str | None = None
    rtt_ms: float | None = Field(default=None, ge=0, allow_inf_nan=False)
    inference_ms: float | None = Field(default=None, ge=0, allow_inf_nan=False)
    state: str
    hud_visible: bool | None = None

    def display(self) -> tuple[str, str]:
        rtt = "—" if self.rtt_ms is None else f"{self.rtt_ms:.0f} ms"
        inference = "—" if self.inference_ms is None else f"{self.inference_ms:.0f} ms"
        headline = f"{self.state}   RTT {rtt}   推理 {inference}"
        detail = " ".join((self.thought or "").split())[:320]
        return headline, detail or "等待模型思考"


class WindowsHud:
    def __init__(self, open_console: Callable[[], None], *, visible: bool = True) -> None:
        if sys.platform != "win32":
            raise OSError("The desktop HUD requires Windows")
        self._gui = import_module("win32gui")
        self._api = import_module("win32api")
        self._con = import_module("win32con")
        self._open_console = open_console
        self._instance = self._api.GetModuleHandle(None)
        self._window_name = f"LuminePilot.{os.getpid()}"
        self._telemetry = HudTelemetry(state="等待控制台")
        self._last_remote_visible: bool | None = None
        self._visible = visible
        self._tray = 0
        self._window = 0
        self._closed = False
        gui = self._gui
        con = self._con
        self._tray_event = con.WM_USER + 21
        self._taskbar_created = gui.RegisterWindowMessage("TaskbarCreated")
        window_class = gui.WNDCLASS()
        window_class.hInstance = self._instance
        window_class.lpszClassName = self._window_name
        window_class.lpfnWndProc = self._window_proc
        gui.RegisterClass(window_class)
        try:
            self._tray = self._create_window(0, 0, 0, 0, 0)
            styles = (
                con.WS_EX_LAYERED | con.WS_EX_TOOLWINDOW
                | con.WS_EX_NOACTIVATE | con.WS_EX_TRANSPARENT
            )
            self._window = self._create_window(styles, 24, 32, *_SIZE)
            gui.SetLayeredWindowAttributes(self._window, 0, 225, con.LWA_ALPHA)
            self._exclude_from_capture()
            self._add_icon()
            self._show(visible)
        except BaseException:
            self.close()
            raise

    def _create_window(self, styles: int, x: int, y: int, width: int, height: int) -> int:
        return int(self._gui.CreateWindowEx(
            styles, self._window_name, "Lumine Pilot", self._con.WS_POPUP,
            x, y, width, height, 0, 0, self._instance, None,
        ))

    def _exclude_from_capture(self) -> None:
        if sys.getwindowsversion().build >= 19041:
            user32 = ctypes.WinDLL("user32", use_last_error=True)
            user32.SetWindowDisplayAffinity.argtypes = (wintypes.HWND, wintypes.DWORD)
            user32.SetWindowDisplayAffinity.restype = wintypes.BOOL
            if not user32.SetWindowDisplayAffinity(self._window, 0x11):
                _logger.warning("Windows didn't enable HUD capture exclusion")

    def _add_icon(self) -> None:
        gui = self._gui
        icon = gui.LoadIcon(0, self._con.IDI_APPLICATION)
        gui.Shell_NotifyIcon(gui.NIM_ADD, (
            self._tray, 1, gui.NIF_ICON | gui.NIF_MESSAGE | gui.NIF_TIP,
            self._tray_event, icon, "Lumine Pilot",
        ))

    def _show(self, visible: bool) -> None:
        self._visible = visible
        gui = self._gui
        con = self._con
        visibility = con.SWP_SHOWWINDOW if visible else con.SWP_HIDEWINDOW
        gui.SetWindowPos(
            self._window, con.HWND_TOPMOST, 0, 0, 0, 0,
            con.SWP_NOMOVE | con.SWP_NOSIZE | con.SWP_NOACTIVATE | visibility,
        )

    def run(self, fetch: Callable[[], HudTelemetry]) -> None:
        next_poll = 0.0
        pending: Future[HudTelemetry] | None = None
        with ThreadPoolExecutor(max_workers=1, thread_name_prefix="HUD telemetry") as worker:
            while not self._closed and not self._gui.PumpWaitingMessages():
                if pending is not None and pending.done():
                    try:
                        telemetry = pending.result()
                    except (httpx.HTTPError, ValidationError):
                        telemetry = HudTelemetry(state="控制台离线")
                    self._apply(telemetry)
                    pending = None
                now = time.monotonic()
                if pending is None and now >= next_poll:
                    pending = worker.submit(fetch)
                    next_poll = now + 0.4
                time.sleep(0.025)

    def _apply(self, telemetry: HudTelemetry) -> None:
        visible = telemetry.hud_visible
        if visible is not None and visible != self._last_remote_visible:
            self._last_remote_visible = visible
            self._show(visible)
        if telemetry != self._telemetry:
            self._telemetry = telemetry
            self._gui.InvalidateRect(self._window, None, False)

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        gui = self._gui
        if self._tray:
            with suppress(Exception):
                gui.Shell_NotifyIcon(gui.NIM_DELETE, (self._tray, 1))
        for handle in (self._window, self._tray):
            if handle:
                gui.DestroyWindow(handle)
        gui.UnregisterClass(self._window_name, self._instance)

    def _window_proc(self, hwnd: int, message: int, wparam: int, lparam: int) -> int:
        con = self._con
        gui = self._gui
        if hwnd == self._tray:
            if message == self._taskbar_created:
                self._add_icon()
                return 0
            if message == self._tray_event:
                if lparam == con.WM_LBUTTONUP:
                    self._open_console()
                if lparam == con.WM_RBUTTONUP:
                    self._menu()
                return 0
        elif hwnd == self._window:
            if message == con.WM_NCHITTEST:
                return int(con.HTTRANSPARENT)
            if message == con.WM_MOUSEACTIVATE:
                return int(con.MA_NOACTIVATE)
            if message == con.WM_PAINT:
                self._paint(hwnd)
                return 0
        return int(gui.DefWindowProc(hwnd, message, wparam, lparam))

    def _menu(self) -> None:
        gui = self._gui
        con = self._con
        menu = gui.CreatePopupMenu()
        try:
            gui.AppendMenu(menu, con.MF_STRING, _TRAY_COMMAND_OPEN, "打开控制台")
            label = "隐藏悬浮窗" if self._visible else "显示悬浮窗"
            gui.AppendMenu(menu, con.MF_STRING, _TRAY_COMMAND_HUD, label)
            gui.AppendMenu(menu, con.MF_STRING, _TRAY_COMMAND_EXIT, "退出")
            x, y = gui.GetCursorPos()
            with suppress(Exception):
                gui.SetForegroundWindow(self._tray)
            selected = gui.TrackPopupMenu(
                menu, con.TPM_RIGHTBUTTON | con.TPM_RETURNCMD | con.TPM_NONOTIFY,
                x, y, 0, self._tray, None,
            )
            gui.PostMessage(self._tray, con.WM_NULL, 0, 0)
        finally:
            gui.DestroyMenu(menu)
        if selected == _TRAY_COMMAND_OPEN:
            self._open_console()
        elif selected == _TRAY_COMMAND_HUD:
            self._show(not self._visible)
        elif selected == _TRAY_COMMAND_EXIT:
            self.close()

    def _paint(self, hwnd: int) -> None:
        gui = self._gui
        con = self._con
        dc, paint = gui.BeginPaint(hwnd)
        brush = gui.CreateSolidBrush(self._api.RGB(17, 24, 39))
        try:
            gui.FillRect(dc, gui.GetClientRect(hwnd), brush)
            gui.SelectObject(dc, gui.GetStockObject(_DEFAULT_GUI_FONT))
            gui.SetBkMode(dc, con.TRANSPARENT)
            headline, detail = self._telemetry.display()
            gui.SetTextColor(dc, self._api.RGB(154, 225, 214))
            flags = con.DT_SINGLELINE | con.DT_END_ELLIPSIS | con.DT_NOPREFIX
            gui.DrawText(dc, headline, -1, (12, 9, 366, 27), flags)
            gui.SetTextColor(dc, self._api.RGB(235, 242, 250))
            gui.DrawText(
                dc, detail, -1, (12, 30, 366, 87),
                con.DT_WORDBREAK | con.DT_END_ELLIPSIS | con.DT_NOPREFIX,
            )
            gui.SetTextColor(dc, self._api.RGB(255, 153, 161))
            gui.DrawText(dc, "Ctrl+F12 急停", -1, (12, 92, 366, 109), flags)
        finally:
            gui.DeleteObject(brush)
            gui.EndPaint(hwnd, paint)
