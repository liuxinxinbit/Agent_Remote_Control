"""Black-box checks for account/device isolation and the optional legacy upgrade."""

import argparse
from contextlib import closing, contextmanager
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
from tempfile import TemporaryDirectory
import time
from urllib.error import HTTPError, URLError
from urllib.request import ProxyHandler, Request, build_opener
from uuid import uuid4


class Fixture:
    def __init__(self, directory):
        self.directory = directory
        self.claim_code = secrets.token_urlsafe(24)
        self.password = secrets.token_urlsafe(24)
        self.database = directory / "accounts-validation.db"
        self.opener = build_opener(ProxyHandler({}))

    @contextmanager
    def server(self, binary):
        with socket.socket() as reservation:
            reservation.bind(("127.0.0.1", 0))
            self.address = f"http://127.0.0.1:{reservation.getsockname()[1]}"
        command = ["dotnet", str(binary)] if binary.suffix.lower() == ".dll" else [str(binary)]
        environment = dict(
            os.environ, ASPNETCORE_URLS=self.address,
            Server__ClaimCode=self.claim_code, Server__DatabasePath=str(self.database),
        )
        with (self.directory / "server.log").open("w", encoding="utf-8") as log:
            child = subprocess.Popen(command, env=environment, stdout=log, stderr=subprocess.STDOUT)
            try:
                for _ in range(100):
                    if child.poll() is not None:
                        raise RuntimeError(f"Server terminated ({child.returncode})")
                    try:
                        self.request("GET", "/healthz")
                        break
                    except URLError:
                        time.sleep(0.1)
                else:
                    raise TimeoutError("Server did not become healthy")
                yield
            finally:
                if child.poll() is None:
                    child.terminate()
                    child.wait(timeout=8)

    def request(self, method, path, token=None, payload=None, status=200):
        headers = {"Accept": "application/json"}
        if token:
            headers["Authorization"] = "Bearer " + token
        content = None
        if payload is not None:
            headers["Content-Type"] = "application/json"
            content = json.dumps(payload).encode()
        req = Request(self.address + path, data=content, headers=headers, method=method)
        try:
            res = self.opener.open(req, timeout=8)
        except HTTPError as response:
            res = response
        with res:
            data = res.read()
            codes = (status,) if isinstance(status, int) else status
            assert res.status in codes, (method, path, res.status, codes)
        return json.loads(data) if data else None

    def auth(self, action, username, status=200, password=None):
        data = {"username": username, "password": password or self.password, "deviceName": "Test phone"}
        return self.request("POST", "/v1/auth/" + action, payload=data, status=status)

    def invite(self, phone):
        return self.request("POST", "/v1/pair/invites", phone, {}, 201)["inviteCode"]

    def pair(self, invite, pc_id, status=201):
        body = {"pcId": pc_id, "inviteCode": invite, "displayName": "Same PC name"}
        return self.request("POST", "/v1/pair/pcs", payload=body, status=status)

    def devices(self, token):
        return self.request("GET", "/v1/pcs", token)["pcs"]


def test_accounts(fixture, binary):
    r = fixture.request
    pc_a, pc_b, command_id, session_id = (str(uuid4()) for _ in range(4))
    with fixture.server(binary):
        alice = fixture.auth("register", "alice_fixture", 201)
        bob = fixture.auth("register", "bob_fixture", 201)
        assert alice["userId"] != bob["userId"]
        a, b = alice["token"], bob["token"]
        fixture.auth("register", "ALICE_FIXTURE", 409)
        fixture.auth("login", "alice_fixture", 401, "wrong-secret-password")
        other_phone = fixture.auth("login", "ALICE_FIXTURE")["token"]
        assert other_phone != a
        assert r("GET", "/v1/auth/me", other_phone)["userId"] == alice["userId"]
        r("GET", "/v1/pcs", status=401)

        code_a = fixture.invite(a)
        token_a = fixture.pair(code_a, pc_a)["token"]
        fixture.pair(code_a, pc_b, (400, 409))
        token_b = fixture.pair(fixture.invite(b), pc_b)["token"]
        assert [row["pcId"] for row in fixture.devices(a)] == [pc_a]
        assert [row["pcId"] for row in fixture.devices(b)] == [pc_b]
        assert [row["pcId"] for row in fixture.devices(other_phone)] == [pc_a]
        r("GET", "/v1/pcs", token_a, status=403)
        r("GET", f"/v1/pcs/{pc_a}/snapshot", b, status=404)
        r("PATCH", f"/v1/pcs/{pc_a}", b, {"displayName": "Unexpected"}, 404)
        r("DELETE", f"/v1/pcs/{pc_a}", b, status=404)
        r("PATCH", f"/v1/pcs/{pc_a}", a, {"displayName": "Renamed"})
        assert fixture.devices(a)[0]["displayName"] == "Renamed"

        r("PUT", "/v1/pc/snapshot", token_a, {"workspaces": [], "sessions": []}, (200, 204))
        r("PUT", "/v1/pc/snapshot", token_b, {"pcId": pc_a, "workspaces": [], "sessions": []}, 403)
        assert r("GET", f"/v1/pcs/{pc_a}/snapshot", a)["lastSeenAtUtc"]
        payload = {"commandId": command_id, "pcId": pc_a, "sessionId": session_id, "text": "Alice fixture"}
        command_uri = f"/v1/commands/{command_id}"
        ack_uri = f"/v1/pc/commands/{command_id}/ack"
        defer_uri = f"/v1/pc/commands/{command_id}/defer"
        result_uri = f"/v1/pc/commands/{command_id}/result"
        r("POST", "/v1/commands", b, payload, 404)
        r("POST", "/v1/commands", a, payload, 201)
        assert r("POST", "/v1/commands", a, payload)["status"] == "received"
        r("POST", "/v1/commands", a, dict(payload, text="Conflicting payload"), 409)
        r("GET", command_uri, b, status=404)
        assert r("GET", command_uri, other_phone)["text"] == "Alice fixture"
        r("POST", ack_uri, token_b, {}, 404)
        r("POST", defer_uri, token_b, {}, 404)
        r("POST", defer_uri, a, {}, 403)
        deferred = r("POST", defer_uri, token_a, {})
        assert deferred["status"] == "received" and deferred["acknowledgedAtUtc"]
        assert "等待" in deferred["ackMessage"]
        assert r("POST", defer_uri, token_a, {}) == deferred
        assert r("GET", command_uri, a)["ackMessage"] == deferred["ackMessage"]
        assert [row["commandId"] for row in r("GET", "/v1/pc/commands", token_a)["commands"]] == [command_id]
        r("POST", result_uri, token_a, {"status": "completed"}, 409)
        r("POST", result_uri, token_b, {"status": "completed"}, 404)
        r("POST", "/v1/commands", b, dict(payload, pcId=pc_b, text="Bob fixture"), 201)
        assert r("GET", command_uri, b)["text"] == "Bob fixture"
        assert [row["text"] for row in r("GET", "/v1/pc/commands", token_b)["commands"]] == ["Bob fixture"]
        assert r("POST", ack_uri, token_a, {})["status"] == "acknowledged"
        assert r("POST", result_uri, token_a, {"status": "completed"})["status"] == "completed"
        assert r("GET", command_uri, b)["status"] == "received"
        print("PASS account-scoped lists, snapshots, rename, commands, receipts and idempotency")

        r("POST", "/v1/auth/logout", a, status=204)
        r("GET", "/v1/pcs", a, status=401)
        assert fixture.devices(other_phone)
        r("GET", "/v1/pc/commands", token_a)
        r("DELETE", f"/v1/pcs/{pc_a}", other_phone, status=204)
        r("GET", "/v1/pc/commands", token_a, status=401)
        assert fixture.devices(other_phone) == []
        fixture.pair(fixture.invite(b), pc_a, (404, 409))
        token_a_new = fixture.pair(fixture.invite(other_phone), pc_a)["token"]
        assert token_a_new != token_a
        r("GET", "/v1/pc/commands", token_a_new)
        print("PASS session logout, device revocation and same-owner re-pair")

    with fixture.server(binary):
        assert [row["pcId"] for row in fixture.devices(other_phone)] == [pc_a]
        assert r("GET", command_uri, other_phone)["text"] == "Alice fixture"
        assert r("GET", command_uri, b)["text"] == "Bob fixture"
    with closing(sqlite3.connect(fixture.database)) as store:
        dump = "\n".join(store.iterdump())
        for secret in (fixture.password, a, b, other_phone, code_a, token_a, token_a_new, token_b):
            assert secret not in dump
    print("PASS ownership survives restart, passwords and tokens absent in plaintext")


def test_migration(fixture, legacy_binary, binary):
    pc_id, command_id, session_id = (str(uuid4()) for _ in range(3))
    r = fixture.request
    with fixture.server(legacy_binary):
        credentials = r("POST", "/v1/pair/claim", payload={"claimCode": fixture.claim_code})
        old_phone = credentials["token"]
        pc_token = fixture.pair(fixture.invite(old_phone), pc_id)["token"]
        command = {"commandId": command_id, "sessionId": session_id, "pcId": pc_id, "text": "Legacy fixture"}
        r("POST", "/v1/commands", old_phone, command, 201)
        r("PUT", "/v1/pc/snapshot", pc_token, {"workspaces": [], "sessions": []}, (200, 204))
    with fixture.server(binary):
        outsider = fixture.auth("register", "outsider_fixture", 201)["token"]
        rightful = fixture.auth("register", "owner_fixture", 201)["token"]
        assert fixture.devices(outsider) == fixture.devices(rightful) == []
        r("GET", "/v1/pcs", old_phone, status=401)
        r("POST", "/v1/auth/adopt-legacy", outsider, {"legacyToken": "incorrect"}, (401, 404))
        r("POST", "/v1/auth/adopt-legacy", rightful, {"legacyToken": old_phone}, 204)
        r("POST", "/v1/auth/adopt-legacy", outsider, {"legacyToken": old_phone}, (401, 404, 409))
        assert [device["pcId"] for device in fixture.devices(rightful)] == [pc_id]
        assert r("GET", f"/v1/commands/{command_id}", rightful)["text"] == "Legacy fixture"
        assert r("GET", "/v1/pc/commands", pc_token)["commands"][0]["commandId"] == command_id
        assert fixture.devices(outsider) == []
    print("PASS legacy migration requires original phone credential and preserves PC token/history")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("server", type=Path)
    parser.add_argument("--legacy-server", type=Path)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="arc-account-check-") as directory:
        test_accounts(Fixture(Path(directory)), args.server.resolve(strict=True))
    if args.legacy_server:
        with TemporaryDirectory(prefix="arc-legacy-check-") as directory:
            test_migration(Fixture(Path(directory)), args.legacy_server.resolve(strict=True),
                           args.server.resolve(strict=True))
