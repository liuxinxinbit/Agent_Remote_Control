"""Verify the Server APIs using two fixtures, a random port, and a disposable database."""

import concurrent.futures
from contextlib import closing, contextmanager
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import sys
from tempfile import TemporaryDirectory
import time
from urllib.error import HTTPError, URLError
from urllib.request import ProxyHandler, Request, build_opener
from uuid import uuid4


def verify(binary, directory):
    with socket.socket() as port_reservation:
        port_reservation.bind(("127.0.0.1", 0))
        address = f"http://127.0.0.1:{port_reservation.getsockname()[1]}"
    database = directory / "validation.db"
    claim = secrets.token_urlsafe(24)
    opener = build_opener(ProxyHandler({}))
    environment = dict(
        os.environ,
        ASPNETCORE_URLS=address,
        Server__ClaimCode=claim,
        Server__DatabasePath=str(database),
    )
    command = ["dotnet", str(binary)] if binary.suffix == ".dll" else [str(binary)]

    def request(method, path, token=None, payload=None, expected=(200,)):
        headers = {"Accept": "application/json"}
        data = None
        if token:
            headers["Authorization"] = f"Bearer {token}"
        if payload is not None:
            headers["Content-Type"] = "application/json"
            data = json.dumps(payload).encode()
        req = Request(address + path, data=data, headers=headers, method=method)
        try:
            response = opener.open(req, timeout=8)
        except HTTPError as error:
            response = error
        with response:
            status, content = response.status, response.read()
        assert status in expected, (method, path, status, expected)
        return status, json.loads(content) if content else None

    @contextmanager
    def server():
        with (directory / "server.log").open("w", encoding="utf-8") as log:
            proc = subprocess.Popen(command, env=environment, stdout=log, stderr=subprocess.STDOUT)
            try:
                for _ in range(100):
                    if proc.poll() is not None:
                        raise RuntimeError(f"Server exited with status {proc.returncode}")
                    try:
                        request("GET", "/healthz")
                        break
                    except URLError:
                        time.sleep(0.1)
                else:
                    raise TimeoutError("Server health endpoint did not respond")
                yield
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    proc.wait(timeout=8)

    def claim_phone(_):
        return request("POST", "/v1/pair/claim", payload={"claimCode": claim}, expected=(200, 409))

    def invite():
        return request("POST", "/v1/pair/invites", phone, {}, (201,))[1]["inviteCode"]

    def pair(pc_id, invite_code, expected=(201,)):
        payload = {"pcId": pc_id, "inviteCode": invite_code, "displayName": "Same name"}
        return request("POST", "/v1/pair/pcs", payload=payload, expected=expected)[1]

    pc_a, pc_b, session_id, command_id = (str(uuid4()) for _ in range(4))
    workspace = {"workspaceId": "fixture", "displayName": "Fixture", "provider": "codex"}
    snapshot = {"workspaces": [workspace], "sessions": [{
        "sessionId": session_id, "workspaceId": "fixture", "provider": "codex",
        "title": "Fixture", "status": "completed", "lastText": "Synthetic result",
        "updatedAtUtc": "2026-12-09T00:00:00Z",
    }]}
    message = {
        "commandId": command_id, "pcId": pc_a, "sessionId": session_id,
        "workspaceId": "fixture", "provider": "codex", "action": "start",
        "text": "Synthetic prompt",
    }
    ack = f"/v1/pc/commands/{command_id}/ack"
    result = f"/v1/pc/commands/{command_id}/result"

    with server():
        request("GET", "/v1/pcs", expected=(401,))
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
            [phone] = [body["token"] for status, body in pool.map(claim_phone, range(4)) if status == 200]
        code_a = invite()
        token_a = pair(pc_a, code_a)["token"]
        pair(pc_b, code_a, expected=(409,))
        code_b = invite()
        token_b = pair(pc_b, code_b)["token"]
        assert {item["pcId"] for item in request("GET", "/v1/pcs", phone)[1]["pcs"]} == {pc_a, pc_b}
        request("GET", "/v1/pcs", token_a, expected=(403,))
        print("PASS one-time claim/invites, role authorization and distinct same-name PCs")

        request("PUT", "/v1/pc/snapshot", token_a, snapshot, (200, 204))
        assert request("GET", f"/v1/pcs/{pc_a}/snapshot", phone)[1]["sessions"][0]["lastText"] == "Synthetic result"
        assert request("GET", f"/v1/pcs/{pc_b}/snapshot", phone)[1]["sessions"] == []
        request("PUT", "/v1/pc/snapshot", token_b, dict(snapshot, pcId=pc_a), (403,))
        print("PASS snapshot routing and source identity binding")

        def submit(_):
            return request("POST", "/v1/commands", phone, message, (200, 201))

        with concurrent.futures.ThreadPoolExecutor(max_workers=5) as pool:
            submissions = list(pool.map(submit, range(5)))
        assert sorted(status for status, _ in submissions) == [200, 200, 200, 200, 201]
        request("POST", "/v1/commands", phone, dict(message, text="Different payload"), (409,))
        assert [item["commandId"] for item in request("GET", "/v1/pc/commands", token_a)[1]["commands"]] == [command_id]
        assert request("GET", "/v1/pc/commands", token_b)[1]["commands"] == []
        request("POST", ack, token_b, {}, (404,))
        receipt = request("POST", ack, token_a, {"message": "Received"})[1]
        assert receipt["status"] == "acknowledged"
        assert request("POST", ack, token_a, {})[1] == receipt
        outcome = {"status": "completed", "message": "Finished"}
        request("POST", result, token_b, outcome, (404,))
        final = request("POST", result, token_a, outcome)[1]
        assert final["status"] == "completed"
        assert request("POST", result, token_a, outcome)[1] == final
        print("PASS concurrent command deduplication, destination isolation and receipts")

    with server():
        assert request("GET", f"/v1/commands/{command_id}", phone)[1] == final
        assert request("GET", f"/v1/pcs/{pc_a}/snapshot", phone)[1]["sessions"][0]["sessionId"] == session_id
        assert claim_phone(None)[0] == 409
    with closing(sqlite3.connect(database)) as connection:
        assert connection.execute("select count(*) from commands").fetchone() == (1,)
        dump = "\n".join(connection.iterdump())
        assert all(secret not in dump for secret in (claim, code_a, code_b, phone, token_a, token_b))
    print("PASS snapshots and results survive restart; plaintext credentials absent from database")


if __name__ == "__main__":
    with TemporaryDirectory(prefix="arc-server-acceptance-") as temporary:
        verify(Path(sys.argv[1]).resolve(strict=True), Path(temporary))
