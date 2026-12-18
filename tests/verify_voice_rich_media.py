"""Verify rich Blocks history, GIF & LRU media eviction, and ephemeral speech transcription relay."""

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Thread
from urllib.error import HTTPError
from urllib.parse import quote, urlencode
from urllib.request import Request
from uuid import uuid4

from verify_accounts import Fixture


def raw_request(fixture, method, path, token, expected_status, body=None, headers=None):
    hdrs = dict(headers or {})
    if token:
        hdrs["Authorization"] = "Bearer " + token
    req = Request(fixture.address + path, data=body, headers=hdrs, method=method)
    try:
        resp = fixture.opener.open(req, timeout=20)
    except HTTPError as err:
        resp = err
    with resp:
        raw = resp.read()
        assert resp.status == expected_status, (method, path, resp.status, expected_status, raw.decode(errors="replace"))
        return resp.headers, raw


def verify_rich_blocks_and_speech(fixture, binary):
    call = fixture.request
    with fixture.server(binary):
        owner = fixture.auth("register", "rich_owner", 201)["token"]
        outsider = fixture.auth("register", "rich_other", 201)["token"]
        pc_id, other_pc_id = str(uuid4()), str(uuid4())
        pc = fixture.pair(fixture.invite(owner), pc_id)["token"]
        other_pc = fixture.pair(fixture.invite(outsider), other_pc_id)["token"]

        session_id = "native-codex:" + str(uuid4())
        workspace = {"workspaceId": "ws-rich", "displayName": "RichRepo", "provider": "codex"}
        session = {
            "sessionId": session_id,
            "workspaceId": "ws-rich",
            "title": "Rich Blocks Test",
            "provider": "codex",
            "status": "completed",
            "updatedAtUtc": datetime.now(timezone.utc).isoformat(),
        }
        call("PUT", "/v1/pc/snapshot", pc, {"workspaces": [workspace], "sessions": [session]})

        # 1. Rich Blocks conversation history + validation
        history_path = f"/v1/pcs/{pc_id}/sessions/{quote(session_id, safe='')}/history"
        assert call("GET", history_path, owner)["status"] == "pending"
        job = call("GET", "/v1/pc/history-requests", pc)["request"]
        assert job is not None

        bad_page = {
            "status": "ready",
            "messages": [{"id": "m1", "role": "assistant", "text": "x", "blocks": [{"kind": "invalid_kind"}]}],
        }
        call("PUT", f"/v1/pc/history-requests/{job['requestId']}", pc, bad_page, 400)

        rich_page = {
            "status": "ready",
            "messages": [
                {
                    "id": "m-rich",
                    "role": "assistant",
                    "text": "完成修复并生成截图",
                    "timestampUtc": "2026-12-18T10:00:00Z",
                    "status": "completed",
                    "blocks": [
                        {"kind": "thinking", "title": "思考过程", "text": "先定位媒体配额代码"},
                        {"kind": "command", "title": "dotnet test", "command": "dotnet test", "exitCode": 0, "status": "success", "output": "Passed!"},
                        {"kind": "file_diff", "title": "src/Server/Data/MediaStore.cs", "language": "diff", "additions": 3, "deletions": 1, "diff": "@@ -1 +1 @@\n-old\n+new"},
                        {"kind": "tool_call", "title": "read_file", "status": "success", "command": "MediaStore.cs"},
                        {"kind": "markdown", "text": "## 结果\n已完成修复。"},
                        {
                            "kind": "media",
                            "media": {
                                "mediaId": str(uuid4()),
                                "previewMediaId": str(uuid4()),
                                "kind": "image",
                                "fileName": "preview.png",
                                "contentType": "image/png",
                                "sizeBytes": 12345,
                                "state": "ready",
                            },
                        },
                    ],
                }
            ],
        }
        call("PUT", f"/v1/pc/history-requests/{job['requestId']}", pc, rich_page, 204)
        got = call("GET", history_path, owner)
        assert got["status"] == "ready"
        assert len(got["messages"]) == 1
        assert len(got["messages"][0]["blocks"]) == 6
        assert got["messages"][0]["blocks"][1]["exitCode"] == 0
        assert got["messages"][0]["blocks"][2]["additions"] == 3
        assert got["messages"][0]["blocks"][5]["media"]["previewMediaId"] is not None

        # 2. GIF media upload & download
        gif_id = str(uuid4())
        gif_bytes = b"GIF89a\x01\x00\x01\x00\x80\x00\x00\x00\x00\x00\xff\xff\xff!\xf9\x04\x01\x00\x00\x00\x00,\x00\x00\x00\x00\x01\x00\x01\x00\x00\x02\x02D\x01\x00;"
        gif_upload = f"/v1/pc/media/{gif_id}?{urlencode({'sessionId': session_id, 'fileName': 'demo.gif'})}"
        raw_request(fixture, "PUT", gif_upload, pc, 201, gif_bytes, {"Content-Type": "image/gif"})
        _, fetched_gif = raw_request(fixture, "GET", f"/v1/pcs/{pc_id}/media/{gif_id}", owner, 200)
        assert fetched_gif == gif_bytes

        # 3. Ephemeral speech transcription relay (phone <-> server <-> PC)
        sample_audio = b"FAKE-M4A-AUDIO-PAYLOAD-" + bytes(range(64))
        raw_request(fixture, "POST", f"/v1/pcs/{pc_id}/speech/transcribe?language=zh", outsider, 404, sample_audio, {"Content-Type": "audio/mp4"})

        phone_result = {}

        def submit_from_phone():
            _, raw = raw_request(
                fixture,
                "POST",
                f"/v1/pcs/{pc_id}/speech/transcribe?language=zh",
                owner,
                200,
                sample_audio,
                {"Content-Type": "audio/mp4"},
            )
            phone_result["body"] = json.loads(raw.decode("utf-8"))

        t = Thread(target=submit_from_phone)
        t.start()

        speech_job = call("GET", "/v1/pc/speech-requests?waitSeconds=5", pc)["request"]
        assert speech_job is not None and speech_job["language"] == "zh" and speech_job["sizeBytes"] == len(sample_audio)
        req_id = speech_job["requestId"]

        # Cross-PC isolation on audio fetch and completion
        raw_request(fixture, "GET", f"/v1/pc/speech-requests/{req_id}/audio", other_pc, 404)
        call("PUT", f"/v1/pc/speech-requests/{req_id}", other_pc, {"status": "ready", "text": "hijack"}, 404)

        _, downloaded_audio = raw_request(fixture, "GET", f"/v1/pc/speech-requests/{req_id}/audio", pc, 200)
        assert downloaded_audio == sample_audio

        call("PUT", f"/v1/pc/speech-requests/{req_id}", pc, {"status": "ready", "text": "重构 SqliteStore 并运行 dotnet test"}, 204)
        t.join(timeout=10)
        assert phone_result["body"]["status"] == "ready"
        assert phone_result["body"]["text"] == "重构 SqliteStore 并运行 dotnet test"

        # Audio bytes must be cleared from memory immediately after completion
        raw_request(fixture, "GET", f"/v1/pc/speech-requests/{req_id}/audio", pc, 404)

    print("PASS rich Blocks history, GIF media support, and ephemeral speech transcription relay")


def verify_media_lru_eviction(binary):
    with TemporaryDirectory(prefix="arc-lru-") as temp:
        fixture = Fixture(Path(temp))
        prev_max = os.environ.get("Server__MaxStoredMediaBytes")
        prev_age = os.environ.get("Server__MediaEvictionMinAgeSeconds")
        os.environ["Server__MaxStoredMediaBytes"] = "2048"
        os.environ["Server__MediaEvictionMinAgeSeconds"] = "0"
        try:
            with fixture.server(binary):
                owner = fixture.auth("register", "lru_owner", 201)["token"]
                pc_id = str(uuid4())
                pc = fixture.pair(fixture.invite(owner), pc_id)["token"]
                session_id = "native-codex:" + str(uuid4())

                ids = [str(uuid4()) for _ in range(3)]
                for idx, mid in enumerate(ids):
                    payload = bytes([(idx + 1) * 17]) * 900
                    upload = f"/v1/pc/media/{mid}?{urlencode({'sessionId': session_id, 'fileName': f'img{idx}.png'})}"
                    raw_request(fixture, "PUT", upload, pc, 201, payload, {"Content-Type": "image/png"})

                # Oldest item (ids[0]) must have been automatically evicted to stay under 2048 bytes, while ids[1] & ids[2] remain.
                raw_request(fixture, "GET", f"/v1/pcs/{pc_id}/media/{ids[0]}", owner, 404)
                raw_request(fixture, "GET", f"/v1/pcs/{pc_id}/media/{ids[1]}", owner, 200)
                raw_request(fixture, "GET", f"/v1/pcs/{pc_id}/media/{ids[2]}", owner, 200)
        finally:
            if prev_max is None:
                os.environ.pop("Server__MaxStoredMediaBytes", None)
            else:
                os.environ["Server__MaxStoredMediaBytes"] = prev_max
            if prev_age is None:
                os.environ.pop("Server__MediaEvictionMinAgeSeconds", None)
            else:
                os.environ["Server__MediaEvictionMinAgeSeconds"] = prev_age
    print("PASS media LRU automatic eviction under tight server quota")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("server", type=Path)
    server_dll = parser.parse_args().server.resolve(strict=True)
    with TemporaryDirectory(prefix="arc-rich-verify-") as temp:
        verify_rich_blocks_and_speech(Fixture(Path(temp)), server_dll)
    verify_media_lru_eviction(server_dll)
