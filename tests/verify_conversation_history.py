"""Validate on-demand conversation pages and account/device isolation."""

import argparse
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
from urllib.parse import quote
from uuid import uuid4

from verify_accounts import Fixture


def verify(fixture, binary):
    call = fixture.request
    with fixture.server(binary):
        owner = fixture.auth("register", "chat_owner", 201)["token"]
        other = fixture.auth("register", "chat_other", 201)["token"]
        pc_id, other_pc_id = str(uuid4()), str(uuid4())
        pc = fixture.pair(fixture.invite(owner), pc_id)["token"]
        other_pc = fixture.pair(fixture.invite(other), other_pc_id)["token"]
        session_id = "native-codex:" + str(uuid4())
        workspace = {"workspaceId": "workspace", "displayName": "QA", "provider": "codex"}
        session = {"sessionId": session_id, "workspaceId": "workspace", "title": "Read history",
                   "provider": "codex", "status": "completed", "updatedAtUtc": datetime.now(timezone.utc).isoformat()}
        path = f"/v1/pcs/{pc_id}/sessions/{quote(session_id, safe='')}/history"
        requests = "/v1/pc/history-requests"
        call("PUT", "/v1/pc/snapshot", pc, {"workspaces": [], "sessions": [session]})
        assert call("GET", path, owner)["status"] == "unauthorized_workspace"
        assert call("GET", requests, pc)["request"] is None

        call("PUT", "/v1/pc/snapshot", pc, {"workspaces": [workspace], "sessions": [session]})
        call("GET", path, other, status=404)
        call("GET", path, pc, status=403)
        assert call("GET", path, owner)["status"] == "pending"
        assert call("GET", requests, other_pc)["request"] is None
        job = call("GET", requests, pc)["request"]
        assert job["sessionId"] == session_id and job["cursor"] is None
        assert call("GET", requests, pc)["request"] is None

        latest = {"status": "ready", "messages": [{"id": "reply", "role": "assistant", "text": "New reply"}],
                  "nextCursor": "older+/="}
        finish = f"{requests}/{job['requestId']}"
        call("PUT", finish, other_pc, latest, 404)
        call("PUT", finish, pc, latest, 204)
        call("PUT", finish, pc, latest, 204)
        assert call("GET", path, owner) == latest

        previous_path = path + "?cursor=" + quote(latest["nextCursor"], safe="")
        assert call("GET", previous_path, owner)["status"] == "pending"
        job = call("GET", requests, pc)["request"]
        assert job["cursor"] == latest["nextCursor"]
        previous = {"status": "ready", "messages": [{"id": "prompt", "role": "user", "text": "Original prompt"}]}
        call("PUT", f"{requests}/{job['requestId']}", pc, previous, 204)
        assert call("GET", previous_path, owner)["messages"] == previous["messages"]

        call("PUT", "/v1/pc/snapshot", pc, {"workspaces": [workspace], "sessions": []})
        call("GET", path, owner, status=404)
        call("GET", previous_path, owner, status=404)

    print("PASS history authorization, PC isolation, replay, pagination, and hidden archived sessions")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("server", type=Path)
    with TemporaryDirectory() as directory:
        verify(Fixture(Path(directory)), parser.parse_args().server.resolve())
