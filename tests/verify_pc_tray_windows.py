"""Check silent sign-in, activation and ongoing sync against an isolated local ARC server."""

import argparse
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from time import sleep

from verify_accounts import Fixture
from verify_pc_background_windows import (
    USER32, WM_CLOSE, click_exit, desktop_window, launch, wait_for,
)


def verify(root, desktop, pc_cli, server):
    state = root / "pc"
    fixture = Fixture(root)
    with fixture.server(server):
        token = fixture.auth("register", "local_tray_check", 201)["token"]
        subprocess.run(["dotnet", str(pc_cli), "pair", "--server", fixture.address,
                        "--invite", fixture.invite(token), "--state-dir", str(state)],
                       capture_output=True, check=True, timeout=20)
        pc_id = fixture.devices(token)[0]["pcId"]

        def last_seen():
            return fixture.request("GET", f"/v1/pcs/{pc_id}/snapshot", token)["lastSeenAtUtc"]

        with launch(desktop, state, "--tray") as primary:
            def hidden_and_syncing():
                assert primary.poll() is None and not desktop_window(primary.pid)
                return last_seen()

            wait_for(hidden_and_syncing, "No initial background synchronization", 50)
            with launch(desktop, state, "--tray") as duplicate:
                assert duplicate.wait(timeout=8) == 0
            sleep(0.5)
            assert hidden_and_syncing()
            print("PASS silent Windows tray launch, sync and repeat sign-in", flush=True)

            with launch(desktop, state) as shortcut:
                assert shortcut.wait(timeout=8) == 0
            hwnd = wait_for(lambda: desktop_window(primary.pid), "Shortcut did not show the client", 10)
            assert USER32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            wait_for(lambda: not desktop_window(primary.pid), "Window did not hide", 8)
            before = hidden_and_syncing()
            wait_for(lambda: hidden_and_syncing() != before, "Sync stopped on close", 30)
            print("PASS shortcut opens the original process, close keeps syncing", flush=True)
            with launch(desktop, state) as shortcut:
                assert shortcut.wait(timeout=8) == 0
            click_exit(wait_for(lambda: desktop_window(primary.pid), "Cannot reopen", 10))
            assert primary.wait(timeout=18) == 0
            print("PASS explicit exit stops tray process", flush=True)

        with launch(desktop, state, "--tray", "--no-background") as diagnostic:
            hwnd = wait_for(lambda: desktop_window(diagnostic.pid), "Diagnostic mode hidden", 10)
            assert USER32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            assert diagnostic.wait(timeout=18) == 0
            print("PASS diagnostic mode overrides tray startup", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("desktop", "pc_cli", "server"):
        parser.add_argument(arg, type=Path)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="arc-tray-") as tmp:
        verify(Path(tmp), args.desktop.resolve(), args.pc_cli.resolve(), args.server.resolve())
