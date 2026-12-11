"""Exercise conditional aggregate sync, small heartbeats and interruptible polls."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from datetime import datetime, timezone
import json
from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
import time
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import Request
from uuid import uuid4

from verify_accounts import Fixture


def get(fixture, path, token, etag=None, status=200):
    headers = {"Authorization": "Bearer " + token}
    if etag is not None:
        headers["If-None-Match"] = etag
    try:
        response = fixture.opener.open(Request(fixture.address + path, headers=headers), timeout=8)
    except HTTPError as error:
        response = error
    with response:
        assert response.status == status, (path, response.status, status)
        data = response.read()
        return response.headers, json.loads(data) if data else None


def verify(fixture, binary):
    call = fixture.request
    with fixture.server(binary):
        owner = fixture.auth("register", "transport_owner", 201)["token"]
        other = fixture.auth("register", "transport_other", 201)["token"]
        pc_id = str(uuid4())
        pc = fixture.pair(fixture.invite(owner), pc_id)["token"]
        other_pc_id = str(uuid4())
        other_pc = fixture.pair(fixture.invite(other), other_pc_id)["token"]
        heartbeat = "/v1/pc/heartbeat"
        assert call("POST", heartbeat, pc, status=409)["error"] == "snapshot_required"
        call("POST", heartbeat, owner, status=403)
        call("POST", heartbeat, status=401)

        session = {
            "sessionId": "native-codex:" + str(uuid4()),
            "workspaceId": "qa",
            "title": "Transport QA",
            "status": "running",
            "provider": "codex",
            "updatedAtUtc": datetime.now(timezone.utc).isoformat(),
        }
        workspace = {"workspaceId": "qa", "displayName": "QA", "provider": "codex"}
        snapshot_path = "/v1/pcs/snapshots"
        overview_path = snapshot_path + "?overview=true"
        detail_path = snapshot_path + "?pcId=" + pc_id
        uploaded = call("PUT", "/v1/pc/snapshot", pc, {"workspaces": [workspace], "sessions": [session]})

        headers, overview = get(fixture, overview_path, owner)
        assert [row["pcId"] for row in overview["pcs"]] == [pc_id]
        assert overview["pcs"][0]["lastSeenAtUtc"] == uploaded["lastSeenAtUtc"]
        assert overview["snapshots"] == []
        assert headers["ETag"].startswith('W/"') and "private" in headers["Cache-Control"]
        overview_tag = headers["ETag"]
        assert get(fixture, overview_path, owner, overview_tag, status=304)[1] is None
        assert get(fixture, overview_path, owner, overview_tag[2:], status=304)[1] is None
        _, unrelated = get(fixture, overview_path, other, overview_tag)
        assert unrelated["pcs"][0]["pcId"] == other_pc_id
        assert get(fixture, detail_path, other)[1]["snapshots"] == []
        assert get(fixture, detail_path, pc, status=403)[1]["error"] == "forbidden"

        detail_headers, detail = get(fixture, detail_path, owner)
        assert detail["snapshots"] == [uploaded]
        assert get(fixture, detail_path, owner, detail_headers["ETag"], status=304)[1] is None
        assert get(fixture, snapshot_path, owner)[1] == detail

        time.sleep(0.01)
        call("POST", heartbeat, pc, status=204)
        headers, updated = get(fixture, overview_path, owner, overview_tag)
        assert headers["ETag"] != overview_tag
        seen = updated["pcs"][0]["lastSeenAtUtc"]
        assert seen > uploaded["lastSeenAtUtc"]
        refreshed = call("GET", f"/v1/pcs/{pc_id}/snapshot", owner)
        assert refreshed == {**uploaded, "lastSeenAtUtc": seen}
        with closing(sqlite3.connect(fixture.database)) as database:
            original_seen, = database.execute(
                "SELECT last_seen_at_utc FROM pc_snapshots WHERE pc_id = ?", (pc_id,)
            ).fetchone()
            assert datetime.fromisoformat(original_seen) == datetime.fromisoformat(uploaded["lastSeenAtUtc"])
        print("PASS aggregate, conditional ETag, authorization and heartbeat without updating snapshot payload")

        command_poll = "/v1/pc/commands?waitSeconds=4"
        history_poll = "/v1/pc/history-requests?waitSeconds=4"
        started = time.monotonic()
        headers, empty = get(fixture, "/v1/pc/commands?waitSeconds=1", pc)
        assert time.monotonic() - started >= 0.8
        assert headers["X-Arc-Wait"] == "1" and empty == {"commands": []}
        command = {"commandId": str(uuid4()), "pcId": pc_id, "sessionId": session["sessionId"], "text": "QA"}
        history = f"/v1/pcs/{pc_id}/sessions/{quote(session['sessionId'], safe='')}/history"

        with ThreadPoolExecutor(max_workers=2) as pool:
            command_response = pool.submit(get, fixture, command_poll, pc)
            history_response = pool.submit(get, fixture, history_poll, pc)
            time.sleep(0.25)
            assert not command_response.done() and not history_response.done()
            call("POST", "/v1/commands", owner, command, 201)
            commands = command_response.result(timeout=2)[1]["commands"]
            assert [c["commandId"] for c in commands] == [command["commandId"]]
            assert not history_response.done()
            assert call("GET", history, owner)["status"] == "pending"
            work = history_response.result(timeout=2)[1]["request"]
            assert work["sessionId"] == session["sessionId"]
            assert call("GET", "/v1/pc/history-requests", pc)["request"] is None
            assert call("GET", "/v1/pc/commands", other_pc)["commands"] == []
            assert call("GET", "/v1/pc/history-requests", other_pc)["request"] is None
            retiring = pool.submit(get, fixture, history_poll, pc, None, 401)
            time.sleep(0.25)
            assert not retiring.done()
            call("DELETE", f"/v1/pcs/{pc_id}", owner, status=204)
            assert retiring.result(timeout=2)[1]["error"] == "unauthorized"

        call("POST", heartbeat, pc, status=401)
        new_pc = fixture.pair(fixture.invite(owner), pc_id)["token"]
        call("POST", heartbeat, new_pc, status=409)
        assert get(fixture, detail_path, owner)[1]["snapshots"][0]["lastSeenAtUtc"] is None
        print("PASS idle timeout, independent immediate command/history wakes, old APIs and rebinding")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("server", type=Path)
    with TemporaryDirectory() as temp:
        verify(Fixture(Path(temp)), parser.parse_args().server.resolve())
