"""Verify the Windows desktop client remains paired and executes a command after WM_CLOSE."""

import argparse
import base64
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import secrets
import subprocess
from tempfile import TemporaryDirectory
from uuid import uuid4

from verify_android_cloud import Api, wait_for


WINDOW_TITLE = "Agent Remote Control"
WM_CLOSE = 0x0010
USER32 = ctypes.WinDLL("user32", use_last_error=True)
ENUM_CALLBACK = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
USER32.EnumWindows.argtypes = (ENUM_CALLBACK, wintypes.LPARAM)
USER32.GetWindowThreadProcessId.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.DWORD))
USER32.GetWindowTextW.argtypes = (wintypes.HWND, wintypes.LPWSTR, ctypes.c_int)
USER32.IsWindowVisible.argtypes = (wintypes.HWND,)
USER32.PostMessageW.argtypes = (wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM)


def desktop_window(pid):
    result = []

    @ENUM_CALLBACK
    def match(hwnd, _):
        owner = wintypes.DWORD()
        USER32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value == pid and USER32.IsWindowVisible(hwnd):
            title = ctypes.create_unicode_buffer(200)
            USER32.GetWindowTextW(hwnd, title, len(title))
            if WINDOW_TITLE in title.value:
                result.append(hwnd)
        return True

    USER32.EnumWindows(match, 0)
    return result[0] if result else None


def click_exit(hwnd):
    # Uses the real Avalonia accessibility buttons on the existing window handle.
    script = r"""
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$window = [Windows.Automation.AutomationElement]::FromHandle([IntPtr]::new([long]$env:ARC_TEST_HWND))
function Invoke-Button([string]$name) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name)
    for ($attempt = 0; $attempt -lt 25; $attempt++) {
        $button = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if ($button -and $button.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
            $pattern.Invoke()
            return
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Desktop button not found: $name"
}
$pattern = $null
Invoke-Button '高级'
Invoke-Button '退出程序'
"""
    encoded_script = base64.b64encode(script.encode("utf-16-le")).decode("ascii")
    subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded_script],
        env=dict(os.environ, ARC_TEST_HWND=str(hwnd)), check=True, timeout=30,
        capture_output=True,
    )


@contextmanager
def launch(executable, state, *flags):
    process = subprocess.Popen([str(executable), "--state-dir", str(state), *flags])
    try:
        yield process
    finally:
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=8)


def run(args, state):
    api = Api(args.server)
    suffix = uuid4().hex[:8]
    token = api.call("/v1/auth/register", payload={
        "username": f"arcqa_pc_bg_{suffix}", "password": secrets.token_hex(12),
        "deviceName": "Windows PC background acceptance",
    }, status=201)["token"]
    pc_id = None
    try:
        invite = api.call("/v1/pair/invites", token, {}, status=201)["inviteCode"]
        subprocess.run(["dotnet", str(args.pc_cli), "pair", "--server", args.server,
                        "--invite", invite, "--name", "QA Windows Background", "--state-dir", str(state)],
                       check=True, timeout=25, capture_output=True)
        pc_id = json.loads((state / "device-identity.json").read_text())["deviceId"]

        def snapshot():
            return api.call(f"/v1/pcs/{pc_id}/snapshot", token)

        with launch(args.desktop, state) as process:
            hwnd = wait_for(lambda: desktop_window(process.pid), "Desktop did not open")
            workspace = wait_for(lambda: next((item["workspaceId"] for item in snapshot()["workspaces"]
                                                if item["provider"] == "codex"), None),
                                 "Desktop did not publish a Codex workspace", 45)
            assert USER32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            wait_for(lambda: not desktop_window(process.pid) and process.poll() is None,
                     "Desktop did not hide while continuing to run", 12)

            command = str(uuid4())
            session = str(uuid4())
            marker = "ARC-BACKGROUND-" + suffix
            api.call("/v1/commands", token, {
                "commandId": command, "sessionId": session, "pcId": pc_id,
                "action": "start", "provider": "codex", "workspaceId": workspace,
                "text": f"Reply with exactly {marker}. Do not use any tools.",
            }, status=201)

            def command_status():
                receipt = api.call(f"/v1/commands/{command}", token)
                assert receipt["status"] != "failed", receipt.get("resultMessage")
                return receipt["status"] == "completed"

            wait_for(command_status, "Desktop did not finish the command in the background", 100)
            wait_for(lambda: any(item["sessionId"] == session and marker in (item.get("lastText") or "")
                                 for item in snapshot()["sessions"]), "Background result was not published", 15)
            assert not desktop_window(process.pid) and process.poll() is None
            print("PASS Windows desktop executed real Codex through the cloud while hidden", flush=True)

            with launch(args.desktop, state) as secondary:
                assert secondary.wait(timeout=8) == 0
            assert wait_for(lambda: desktop_window(process.pid), "Second launch did not restore desktop", 12) == hwnd
            print("PASS reopening restores the original Windows window and process", flush=True)

            click_exit(hwnd)
            assert process.wait(timeout=20) == 0
            print("PASS explicit Windows exit ends the desktop process", flush=True)

        with launch(args.desktop, state, "--no-background") as diagnostic:
            hwnd = wait_for(lambda: desktop_window(diagnostic.pid), "Diagnostic desktop did not open")
            assert USER32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            assert diagnostic.wait(timeout=20) == 0
            print("PASS --no-background closes normally", flush=True)
    finally:
        if pc_id:
            api.call(f"/v1/pcs/{pc_id}", token, status=204, method="DELETE")
        api.call("/v1/auth/logout", token, {}, status=204)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True)
    parser.add_argument("--desktop", type=Path, required=True)
    parser.add_argument("--pc-cli", type=Path, required=True)
    with TemporaryDirectory(prefix="arc-windows-background-test-") as directory:
        run(parser.parse_args(), Path(directory))
