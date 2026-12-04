"""Rebuild and restart DEV while preserving its selected operating mode."""

import ctypes as ct
import os
import subprocess as sp
import sys
import time
import winreg
from ctypes import wintypes as wt
from pathlib import Path

import build
import build_core
from common import ROOT, app_name, artifact_root, cli
from install import elevate, elevated_cli
from service_control import service_state, stop_service

user32 = ct.WinDLL("user32", use_last_error=True)
kernel32 = ct.WinDLL("kernel32", use_last_error=True)
callback_type = ct.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
user32.EnumWindows.argtypes = [callback_type, wt.LPARAM]
user32.GetWindowTextW.argtypes = [wt.HWND, wt.LPWSTR, ct.c_int]
user32.GetClassNameW.argtypes = [wt.HWND, wt.LPWSTR, ct.c_int]
user32.GetWindowThreadProcessId.argtypes = [wt.HWND, ct.POINTER(wt.DWORD)]
user32.SendMessageTimeoutW.argtypes = [wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM, wt.UINT, wt.UINT, ct.POINTER(ct.c_size_t)]
user32.SendMessageTimeoutW.restype = ct.c_size_t
kernel32.OpenProcess.argtypes = [wt.DWORD, wt.BOOL, wt.DWORD]
kernel32.OpenProcess.restype = wt.HANDLE
kernel32.QueryFullProcessImageNameW.argtypes = [wt.HANDLE, wt.DWORD, wt.LPWSTR, ct.POINTER(wt.DWORD)]
kernel32.WaitForSingleObject.argtypes = [wt.HANDLE, wt.DWORD]
kernel32.CloseHandle.argtypes = [wt.HANDLE]
kernel32.GetExitCodeProcess.argtypes = [wt.HANDLE, ct.POINTER(wt.DWORD)]
kernel32.OpenMutexW.argtypes = [wt.DWORD, wt.BOOL, wt.LPCWSTR]
kernel32.OpenMutexW.restype = wt.HANDLE


def workspace_windows(title="MegaProxy DEV"):
    windows = []

    @callback_type
    def collect(window, _):
        text, window_class = ct.create_unicode_buffer(256), ct.create_unicode_buffer(256)
        user32.GetWindowTextW(window, text, 256)
        user32.GetClassNameW(window, window_class, 256)
        if text.value == title and window_class.value.startswith("HwndWrapper"):
            pid = wt.DWORD()
            user32.GetWindowThreadProcessId(window, ct.byref(pid))
            windows.append((window, pid.value))
        return True

    user32.EnumWindows(collect, 0)
    return windows


def _app_mutex_exists(dev):
    handle = kernel32.OpenMutexW(0x100000, False, "Local\\" + app_name(dev))
    if not handle:
        if ct.get_last_error() == 2:
            return False
        raise ct.WinError(ct.get_last_error())
    kernel32.CloseHandle(handle)
    return True


def stop_workspace_app(dev=True, workspace_only=True):
    for _ in range(300):
        windows = workspace_windows("MegaProxy DEV" if dev else "MegaProxy")
        if windows:
            _stop_windows(windows, dev, workspace_only)
            return
        if not _app_mutex_exists(dev):
            return
        time.sleep(0.1)
    raise RuntimeError("MegaProxy is still starting or has an open dialog. Close it and retry.")


def _request_exit(window, pid, process):
    deadline = time.monotonic() + 30
    while True:
        if kernel32.WaitForSingleObject(process, 0) == 0:
            return False
        owner = wt.DWORD()
        user32.GetWindowThreadProcessId(window, ct.byref(owner))
        if owner.value != pid:
            raise RuntimeError("The MegaProxy window changed during shutdown. Retry the operation.")
        reply = ct.c_size_t()
        ct.set_last_error(0)
        delivered = user32.SendMessageTimeoutW(window, 0x8487, 0, 0, 2, 1000, ct.byref(reply))
        if delivered and reply.value == 0x487:
            return True
        error = ct.get_last_error()
        if not delivered and error not in (0, 1460):
            raise ct.WinError(error)
        if time.monotonic() >= deadline:
            raise RuntimeError("MegaProxy did not acknowledge the exit request within 30 seconds. Exit from its tray menu and retry.")
        time.sleep(0.1)


def _stop_windows(windows, dev, workspace_only):
    for window, pid in windows:
        process = kernel32.OpenProcess(0x1000 | 0x100000, False, pid)
        if not process:
            raise ct.WinError(ct.get_last_error())
        try:
            image, size = ct.create_unicode_buffer(32768), wt.DWORD(32768)
            if not kernel32.QueryFullProcessImageNameW(process, 0, image, ct.byref(size)):
                raise ct.WinError(ct.get_last_error())
            path = Path(image.value).resolve()
            if path.name.casefold() != (app_name(dev) + ".exe").casefold() or workspace_only and not path.is_relative_to(ROOT):
                continue
            print(f"Stopping MegaProxy PID {pid} gracefully...", flush=True)
            if not _request_exit(window, pid, process):
                continue
            if kernel32.WaitForSingleObject(process, 30000) != 0:
                raise RuntimeError("MegaProxy did not exit within 30 seconds. Finish the current operation and retry.")
        finally:
            kernel32.CloseHandle(process)


def configured_mode():
    try:
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WindowsMegaProxy.Dev") as key:
            mode = winreg.QueryValueEx(key, "Mode")[0]
    except FileNotFoundError:
        return "service" if service_state(app_name(True)) is not None else "manual"
    if mode not in ("manual", "login", "service"):
        raise RuntimeError("Invalid DEV operating mode. Use cleanup-dev.cmd to reset it.")
    return mode


def restart():
    mode = configured_mode()
    if mode != "manual":
        print(f"Rebuilding and restarting DEV in {mode} mode...", flush=True)
        sp.run([sys.executable, str(ROOT / "scripts/install.py"), "--dev", "--launch", "--mode", mode], check=True)
        return
    stop_workspace_app(workspace_only=False)
    stop_service(app_name(True))
    build.main(dev=True, app_only=True)
    env = os.environ.copy()
    env["DOTNET_ROOT"] = str(ROOT / ".tools/dotnet")
    for directory, variable in (("sing-box", "WINDOWSMEGAPROXY_CORE"), ("sing-box-h3", "WINDOWSMEGAPROXY_H3_CORE")):
        destination = ROOT / ".tools/dev-cores" / directory
        build_core.install(destination, experimental=directory == "sing-box-h3", dev=True)
        env[variable] = str(destination / "WindowsMegaProxy.Dev.Core.exe")
    sp.Popen([str(artifact_root(True) / "app/WindowsMegaProxy.Dev.exe")], cwd=ROOT, env=env)


def main():
    if not ct.windll.shell32.IsUserAnAdmin():
        elevate(Path(__file__))
        return
    restart()


if __name__ == "__main__":
    elevated_cli(main)
