"""Drive a disposable Android emulator and distinct Windows PC clients against live ARC."""

import argparse
from contextlib import ExitStack, contextmanager
import json
import os
from pathlib import Path
import re
import secrets
import signal
import subprocess
import sys
import tempfile
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4
from xml.etree import ElementTree


def wait_for(check, label, seconds=35):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        value = check()
        if value:
            return value
        time.sleep(.45)
    raise TimeoutError(label)


class Android:
    def __init__(self, adb, serial, evidence):
        self.command = [str(adb), "-s", serial]
        self.evidence = evidence

    def adb(self, *args):
        return subprocess.check_output(
            [*self.command, *args], stderr=subprocess.STDOUT, timeout=18
        )

    def nodes(self):
        try:
            self.adb("shell", "uiautomator", "dump", "/data/local/tmp/arc-qa.xml")
            raw = self.adb("exec-out", "cat", "/data/local/tmp/arc-qa.xml")
            return [element.attrib for element in ElementTree.fromstring(raw).iter("node")]
        except (subprocess.SubprocessError, ElementTree.ParseError):
            return []

    @staticmethod
    def inside(node):
        x1, y1, x2, y2 = (int(x) for x in re.findall(r"\d+", node["bounds"]))
        return str((x1 + x2) // 2), str((y1 + y2) // 2)

    @staticmethod
    def matches(node, label):
        return label in (node.get("text"), node.get("content-desc"))

    def tap_node(self, node):
        self.adb("shell", "input", "tap", *self.inside(node))

    def await_text(self, fragment, seconds=35):
        return wait_for(
            lambda: next((n for n in self.nodes() if fragment in n.get("text", "")), None),
            f"Android text did not appear: {fragment}", seconds,
        )

    def tap(self, label, last=False):
        def find():
            matches = [n for n in self.nodes() if self.matches(n, label)]
            return matches[-1 if last else 0] if matches else None
        node = wait_for(
            find,
            f"Android control not found: {label}", 16,
        )
        self.tap_node(node)

    def field(self, index, value):
        fields = [node for node in self.nodes() if node["class"] == "android.widget.EditText"]
        self.tap_node(fields[index])
        if fields[index].get("text"):
            # Ctrl+A can be lost while the emulator's keyboard is opening.
            # Move to the end first so a prefilled URL cannot surround the test URL.
            time.sleep(0.35)
            self.adb("shell", "input", "keyevent", "KEYCODE_MOVE_END",
                     *(["KEYCODE_DEL"] * len(fields[index]["text"])))
        self.adb("shell", "input", "text", value.replace(" ", "%s"))
        ime = self.adb("shell", "dumpsys", "input_method")
        if re.search(rb"mInputShown=true|mIsInputViewShown=true", ime):
            self.adb("shell", "input", "keyevent", "KEYCODE_BACK")

    def alternate_scroll(self, label):
        for _ in range(7):
            for node in self.nodes():
                if self.matches(node, label):
                    self.tap_node(node)
                    return
            self.adb("shell", "input", "swipe", "450", "1150", "450", "570", "350")
        raise TimeoutError(f"Android scroll target did not appear: {label}")

    def screenshot(self, name):
        frame = self.adb("exec-out", "screencap", "-p")
        if frame.startswith(b"\x89PNG\r\n\x1a\n"):
            (self.evidence / (name + ".png")).write_bytes(frame)


class Api:
    def __init__(self, base):
        self.base = base.rstrip("/")

    def call(self, path, token=None, payload=None, status=200, method=None):
        headers = {"Accept": "application/json"}
        data = None
        if token:
            headers["Authorization"] = f"Bearer {token}"
        if payload is not None:
            headers["Content-Type"] = "application/json"
            data = json.dumps(payload).encode()
        req = Request(self.base + path, data=data, headers=headers, method=method)
        try:
            res = urlopen(req, timeout=20)
        except HTTPError as response:
            res = response
        with res:
            raw = res.read()
            assert res.status == status, (path, status, res.status)
        return json.loads(raw) if raw else None

    def login(self, user, password):
        return self.call("/v1/auth/login", payload={
            "username": user, "password": password, "deviceName": "Emulator acceptance observer",
        })["token"]


@contextmanager
def start_pc(cli, state, env):
    process = subprocess.Popen(
        ["dotnet", str(cli), "run", "--state-dir", str(state)],
        env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        creationflags=subprocess.CREATE_NEW_PROCESS_GROUP,
    )
    try:
        yield
    finally:
        if process.poll() is None:
            process.send_signal(signal.CTRL_BREAK_EVENT)
            try:
                process.wait(timeout=6)
            except subprocess.TimeoutExpired:
                process.terminate()
                process.wait(timeout=6)


def login_ui(android, server, user, password, register):
    android.await_text("Agent 远程控制")
    android.tap("注册" if register else "登录")
    android.field(0, server)
    android.field(1, user)
    android.field(2, password)
    android.tap("注册并进入" if register else "登录", last=not register)
    android.await_text(f"@{user}")


def enter_device(android, label):
    android.await_text(label)
    android.tap("查看电脑详情")
    android.await_text("搜索对话标题")


def pair_pc(android, args, label, state):
    android.tap("添加电脑")
    code = wait_for(
        lambda: next((n["text"] for n in android.nodes()
                      if re.fullmatch(r"arc_inv_[A-Za-z0-9_-]+", n.get("text", ""))), None),
        "Android did not receive a one-time invitation", 25,
    )
    android.tap("关闭")
    subprocess.run(
        ["dotnet", str(args.pc_cli), "pair", "--server", args.server,
         "--invite", code, "--name", label, "--state-dir", str(state)],
        capture_output=True, check=True, timeout=35,
    )
    return json.loads((state / "device-identity.json").read_text())["deviceId"]


def submit(android, prompt, tool, resume=False):
    if resume:
        android.alternate_scroll("继续任务")
        android.await_text("继续当前会话")
    else:
        android.tap("新建任务")
        android.await_text("新建远程任务")
        android.tap(tool)
    android.field(0, prompt)
    android.tap("下一步：确认目标")
    android.await_text("确认发送指令")
    android.tap("确认发送")


def receipt(api, observer, pc, marker, android, follow=False):
    path = f"/v1/pcs/{pc}/snapshot"
    def visible_result():
        return next((
            row["sessionId"] for row in api.call(path, observer)["sessions"]
            if row.get("status") == "completed" and marker in (row.get("lastText") or "")
        ), None)
    result = wait_for(visible_result, f"Real agent reply did not complete: {marker}", 95)
    android.await_text("已完成", 30)
    if not follow:
        print(f"PASS {marker}: cloud result and Android completion card", flush=True)
    return result


def run(args):
    sys.stdout.reconfigure(encoding="utf-8")
    work = args.evidence / ("run-" + uuid4().hex[:8])
    work.mkdir(parents=True)
    android = Android(args.adb, args.serial, work)
    assert args.serial.startswith("emulator-") and android.adb(
        "shell", "getprop", "ro.kernel.qemu"
    ).strip() == b"1", "Only a disposable Android emulator can be reset by this test"
    state_root = Path(tempfile.mkdtemp(prefix="arc-emulator-pc-states-"))
    api = Api(args.server)
    assert api.call("/healthz") == {"status": "ok"}
    android.adb("shell", "settings", "put", "secure", "show_ime_with_hard_keyboard", "0")
    android.adb("shell", "pm", "clear", "com.agentremotecontrol.app.debug")
    android.adb("shell", "am", "start", "-W", "-n",
                "com.agentremotecontrol.app.debug/com.agentremotecontrol.app.MainActivity")
    marker = work.name[-8:]
    accounts = []
    fixtures = []
    environment = dict(os.environ, PATH=str(args.agy_directory) + os.pathsep + os.environ["PATH"])
    try:
        with ExitStack() as clients:
            for index, (provider, label) in enumerate((("Codex", "QA-PC-A"), ("Antigravity", "QA-PC-B"))):
                username = f"arcqa_{marker}_{index}"
                password = secrets.token_hex(12)
                login_ui(android, args.server, username, password, register=True)
                observer = api.login(username, password)
                accounts.append((username, password, observer))
                assert api.call("/v1/pcs", observer)["pcs"] == []
                if index == 1:
                    assert all(n.get("text") != "QA-PC-A" for n in android.nodes())
                    api.call(f"/v1/pcs/{fixtures[0]}/snapshot", observer, status=404)
                    api.call("/v1/commands", observer, {
                        "commandId": str(uuid4()), "sessionId": str(uuid4()),
                        "pcId": fixtures[0], "text": "Synthetic cross-account check",
                    }, status=404)
                    print("PASS second account cannot see first account's device", flush=True)

                state = state_root / f"pc-{index}"
                pc_id = pair_pc(android, args, label, state)
                assert pc_id not in fixtures
                fixtures.append(pc_id)
                clients.enter_context(start_pc(args.pc_cli, state, environment))
                wait_for(
                    lambda: {"codex", "antigravity"}.issubset(
                        ws["provider"] for ws in api.call(f"/v1/pcs/{pc_id}/snapshot", observer)["workspaces"]
                    ),
                    "Windows PC did not automatically publish workspaces for both tools", 45,
                )
                enter_device(android, label)
                expected = f"ARC-{provider.upper()}-{marker}"
                submit(android, f"Reply with exactly {expected}. Do not use any tools.", provider)
                session = receipt(api, observer, pc_id, expected, android)
                android.screenshot(f"{provider.lower()}-completed")

                follow = f"ARC-{provider.upper()}-FOLLOWUP-{marker}"
                conversation = wait_for(
                    lambda: next((row for row in api.call(f"/v1/pcs/{pc_id}/snapshot", observer)["sessions"]
                                  if row["sessionId"] == session), None),
                    "Completed conversation missing from snapshot",
                )
                android.alternate_scroll(conversation["title"])
                android.await_text("对话记录")
                submit(android, f"Reply with exactly {follow}. Do not use any tools.", provider, resume=True)
                assert receipt(api, observer, pc_id, follow, android, follow=True) == session
                print(f"PASS Android follow-up updated the same {provider} session", flush=True)

                android.tap("返回对话列表")
                android.tap("返回我的电脑")
                android.tap("设备菜单")
                android.tap("重命名")
                android.field(0, label + "-RENAMED")
                android.tap("保存")
                android.await_text(label + "-RENAMED")
                assert api.call("/v1/pcs", observer)["pcs"][0]["displayName"] == label + "-RENAMED"
                if index == 1:
                    android.tap("设备菜单")
                    android.tap("移除电脑")
                    android.tap("确认移除")
                    wait_for(lambda: not api.call("/v1/pcs", observer)["pcs"],
                             "Emulator did not remove the PC from its account")
                    print("PASS Android rename and revoke", flush=True)

                android.tap("退出登录")
                android.tap("确认退出")
                android.await_text("Agent 远程控制")
                print(f"PASS Android registration, pairing, task and logout for {provider}", flush=True)

            user, password, observer = accounts[0]
            login_ui(android, args.server, user, password, register=False)
            android.await_text("QA-PC-A-RENAMED")
            assert [pc["pcId"] for pc in api.call("/v1/pcs", observer)["pcs"]] == [fixtures[0]]
            print("PASS Android relogin restores only the original account's devices", flush=True)

            extra_state = state_root / "pc-extra"
            extra_pc = pair_pc(android, args, "QA-PC-A-EXTRA", extra_state)
            assert extra_pc not in fixtures
            clients.enter_context(start_pc(args.pc_cli, extra_state, environment))
            android.await_text("QA-PC-A-EXTRA")
            android.await_text("QA-PC-A-RENAMED")
            assert {pc["pcId"] for pc in api.call("/v1/pcs", observer)["pcs"]} == {fixtures[0], extra_pc}
            android.screenshot("android-cloud-my-pcs")
            print("PASS one account manages two independent PC identities", flush=True)

            android.tap("退出登录")
            android.tap("确认退出")
            android.await_text("Agent 远程控制")
    finally:
        for _, _, credential in accounts:
            for pc in api.call("/v1/pcs", credential)["pcs"]:
                api.call(f"/v1/pcs/{pc['pcId']}", credential, status=204, method="DELETE")
            api.call("/v1/auth/logout", credential, {}, status=204)
    print(f"PASS cloud Android acceptance. Evidence: {work}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True)
    parser.add_argument("--adb", type=Path, required=True)
    parser.add_argument("--serial", required=True)
    parser.add_argument("--pc-cli", type=Path, required=True)
    parser.add_argument("--agy-directory", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    run(parser.parse_args())
