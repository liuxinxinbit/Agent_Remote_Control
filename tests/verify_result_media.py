"""Check result media range, replay, and account isolation on an isolated server."""

import argparse
from pathlib import Path
from tempfile import TemporaryDirectory
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request
from uuid import uuid4

from verify_accounts import Fixture


def request_bytes(fixture, method, path, token, status, body=None, headers=None):
    headers = dict(headers or {})
    if token:
        headers["Authorization"] = "Bearer " + token
    request = Request(fixture.address + path, data=body, headers=headers, method=method)
    try:
        response = fixture.opener.open(request, timeout=12)
    except HTTPError as error:
        response = error
    with response:
        assert response.status == status, (method, path, response.status, status)
        return response.headers, response.read()


def verify_media(fixture, binary):
    with fixture.server(binary):
        owner = fixture.auth("register", "media_owner", 201)["token"]
        outsider = fixture.auth("register", "media_outsider", 201)["token"]
        pc_id = str(uuid4())
        pc_token = fixture.pair(fixture.invite(owner), pc_id)["token"]
        media_id = str(uuid4())
        session_id = "native-codex:" + str(uuid4())
        params = urlencode({"sessionId": session_id, "fileName": "result.png"})
        upload = f"/v1/pc/media/{media_id}?{params}"
        listing = f"/v1/pcs/{pc_id}/sessions/{session_id}/media"
        content = f"/v1/pcs/{pc_id}/media/{media_id}"
        image = b"\x89PNG\r\n\x1a\n" + bytes(range(40))
        mime = {"Content-Type": "image/png"}
        request_bytes(fixture, "PUT", upload, owner, 403, image, mime)
        request_bytes(fixture, "PUT", upload, pc_token, 201, image, mime)
        request_bytes(fixture, "PUT", upload, pc_token, 200, image, mime)
        request_bytes(fixture, "PUT", upload, pc_token, 409, image[:-1] + b"x", mime)
        request_bytes(fixture, "PUT", upload, pc_token, 415, image, {"Content-Type": "text/html"})
        media = fixture.request("GET", listing, owner)["media"]
        assert len(media) == 1 and media[0]["mediaId"] == media_id and media[0]["sizeBytes"] == len(image)
        assert fixture.request("GET", listing.replace(session_id, str(uuid4())), owner)["media"] == []

        headers, data = request_bytes(fixture, "GET", content, owner, 206, headers={"Range": "bytes=8-15"})
        assert data == image[8:16] and headers["Content-Range"] == f"bytes 8-15/{len(image)}"
        request_bytes(fixture, "GET", content, None, 401)
        request_bytes(fixture, "GET", content, outsider, 404, headers={"Range": "bytes=0-0"})
        fixture.request("GET", listing, outsider, status=404)

        fixture.request("DELETE", f"/v1/pcs/{pc_id}", owner, status=204)
        request_bytes(fixture, "GET", content, owner, 404)
        request_bytes(fixture, "PUT", upload, pc_token, 401, image, mime)
    print("PASS immutable replay, media range requests, session scope, account isolation, and device revocation")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("server", type=Path)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="arc-media-contract-") as temp:
        verify_media(Fixture(Path(temp)), args.server.resolve(strict=True))
