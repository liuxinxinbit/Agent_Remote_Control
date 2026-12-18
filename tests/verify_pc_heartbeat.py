"""Check snapshot heartbeats and automatic recovery while command polling is blocked."""

import argparse
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from queue import Queue
import subprocess
import tempfile
from threading import Event, Thread
from time import monotonic
from urllib.parse import parse_qs, urlsplit


def verify(pc_cli, supports_heartbeat):
    poll_started, release_poll = Event(), Event()
    first_heartbeat = Event()
    events = Queue()

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_args):
            pass

        def respond(self, code, payload):
            body = json.dumps(payload).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            try:
                self.wfile.write(body)
            except (BrokenPipeError, ConnectionResetError):
                pass

        def read_body(self):
            if self.headers.get("Transfer-Encoding") != "chunked":
                return self.rfile.read(int(self.headers.get("Content-Length", "0")))

            body = bytearray()
            while size := int(self.rfile.readline(), 16):
                body.extend(self.rfile.read(size))
                self.rfile.read(2)
            self.rfile.readline()
            return body

        def do_POST(self):
            if self.path == "/v1/pc/heartbeat":
                assert self.headers["Authorization"] == "Bearer fixture"
                code = (409 if first_heartbeat.is_set() else 503) if supports_heartbeat else 404
                first_heartbeat.set()
                events.put(("heartbeat", code))
                self.respond(code, {})
                return

            assert self.path == "/v1/pair/pcs"
            request = json.loads(self.read_body())
            self.respond(201, {"pcId": request["pcId"], "displayName": "Heartbeat test",
                               "token": "fixture", "pairedAtUtc": "2026-12-09T00:00:00Z"})

        def do_GET(self):
            url = urlsplit(self.path)
            if url.path == "/healthz":
                self.respond(200, {"status": "ok"})
                return
            if url.path in ("/v1/pc/history-requests", "/v1/pc/speech-requests"):
                self.respond(200, {"request": None})
                return
            assert url.path == "/v1/pc/commands"
            assert int(parse_qs(url.query)["waitSeconds"][0]) > 0
            poll_started.set()
            release_poll.wait(30)
            self.respond(200, {"commands": []})

        def do_PUT(self):
            assert self.path == "/v1/pc/snapshot"
            assert self.headers["Authorization"] == "Bearer fixture"
            self.read_body()
            if poll_started.is_set():
                events.put(("snapshot", 200))
            self.respond(200, {})

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server, tempfile.TemporaryDirectory() as temp:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        base = f"http://127.0.0.1:{server.server_port}"
        state = ["--state-dir", str(Path(temp) / "state")]
        env = os.environ | {"CODEX_HOME": str(Path(temp) / "codex"), "NO_PROXY": "127.0.0.1"}
        runner = None
        try:
            subprocess.run([*pc_cli, "pair", "--server", base, "--invite", "fixture", *state],
                           check=True, env=env, timeout=15)
            runner = subprocess.Popen([*pc_cli, "run", "--skip-discover", *state], env=env)
            assert poll_started.wait(15), "PC did not poll for commands"
            start = monotonic()
            assert events.get(timeout=14) == ("heartbeat", 503 if supports_heartbeat else 404)
            if supports_heartbeat:
                assert events.get(timeout=5) == ("heartbeat", 409)
            assert events.get(timeout=5) == ("snapshot", 200)
            print(f"PASS {'heartbeat retry and snapshot repair' if supports_heartbeat else 'legacy snapshot fallback'} "
                  f"while command polling was blocked ({monotonic() - start:.1f}s)")
        finally:
            release_poll.set()
            if runner is not None:
                runner.terminate()
                runner.wait(timeout=10)
            server.shutdown()
            thread.join(timeout=5)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pc_cli", type=Path, help="Built PcClient.Cli.dll")
    command = ["dotnet", str(parser.parse_args().pc_cli.resolve())]
    verify(command, supports_heartbeat=True)
    verify(command, supports_heartbeat=False)
