"""Exercise desktop Codex status reconciliation using an isolated app-server and projection."""

import argparse
from contextlib import closing
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile
from time import time

from verify_accounts import Fixture


APP_SERVER = r"""
using System.Text.Json;
using System.Text.Json.Nodes;

var fixture = JsonNode.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("ARC_CODEX_STATUS_FIXTURE")!))!;
while (Console.ReadLine() is { } line)
{
    var request = JsonNode.Parse(line)!;
    if (request["id"] is not { } id) continue;
    var arguments = request["params"];
    string? method = request["method"]?.GetValue<string>();
    object result = method switch
    {
        "initialize" => new { userAgent = "arc-status-fixture/1", protocolVersion = "codex-app-server-v2" },
        "thread/list" when arguments?["archived"]?.GetValue<bool>() == false => new { data = fixture["threads"] },
        "thread/list" => new { data = Array.Empty<object>() },
        "thread/turns/list" => new { data = new[] { fixture["turns"]![arguments!["threadId"]!.GetValue<string>()] } },
        _ => new { }
    };
    Console.WriteLine(JsonSerializer.Serialize(new { id, result }));
}
"""


def verify(server, pc_cli):
    with tempfile.TemporaryDirectory(prefix="arc-codex-status-") as directory:
        root = Path(directory)
        home = root / "codex"
        home.mkdir()
        source = root / "mock"
        source.mkdir()
        (source / "MockCodex.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
            '<TargetFramework>net9.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>'
            '<Nullable>enable</Nullable></PropertyGroup></Project>', encoding="utf-8",
        )
        (source / "Program.cs").write_text(APP_SERVER, encoding="utf-8")
        subprocess.run(["dotnet", "build", str(source / "MockCodex.csproj"), "--nologo", "-v:q"], check=True, timeout=40)
        exe = source / "bin/Debug/net9.0" / ("MockCodex.exe" if os.name == "nt" else "MockCodex")

        now = int(time())
        cases = {
            "inProgress": ("running", "interrupted", "inProgress", 0, False, None),
            "stale": ("unknown", "interrupted", "inProgress", 900, False, None),
            "realInterrupt": ("idle", "interrupted", "inProgress", 0, True, None),
            "finished": ("completed", "interrupted", "completed", 0, False, None),
            "rolloutActive": ("running", "interrupted", None, 0, False, "task_started"),
            "rolloutEnded": ("idle", "interrupted", None, 0, False, "turn_aborted"),
        }
        threads, turns = [], {}
        with closing(sqlite3.connect(home / "thread_history_1.sqlite")) as projection:
            projection.execute("CREATE TABLE thread_turns (thread_id TEXT, turn_id TEXT, status TEXT, "
                               "started_at INT, completed_at INT, rollout_ordinal INT)")
            for key, (_, rpc_status, local_status, age, rpc_terminal, rollout_event) in cases.items():
                item = {"id": key, "cwd": str(root), "name": key, "updatedAt": now - age,
                        "status": {"type": "notLoaded"}}
                if rollout_event:
                    path = home / (key + ".jsonl")
                    records = [{"type": "event_msg", "payload": {"type": kind}} for kind in
                               ("task_started", rollout_event)]
                    path.write_text("".join(json.dumps(row) + "\n" for row in records), encoding="utf-8")
                    item["path"] = str(path)
                threads.append(item)
                turns[key] = {"id": key + "-turn", "status": rpc_status, "items": [],
                              "startedAt": now - age, "completedAt": now if rpc_terminal else None}
                if local_status:
                    projection.execute("INSERT INTO thread_turns VALUES (?,?,?,?,?,?)",
                                       (key, key + "-turn", local_status, now - age,
                                        now if local_status == "completed" else None, 1))
            projection.commit()

        path = root / "fixture.json"
        path.write_text(json.dumps({"threads": threads, "turns": turns}), encoding="utf-8")
        env = os.environ | {"CODEX_HOME": str(home), "ARC_CODEX_STATUS_FIXTURE": str(path), "NO_PROXY": "127.0.0.1"}
        fixture = Fixture(root)
        state = ["--state-dir", str(root / "pc")]
        with fixture.server(server):
            owner = fixture.auth("register", "codex_activity_check", 201)["token"]

            def cli(*args):
                subprocess.run(["dotnet", str(pc_cli), *args, *state], check=True, env=env, timeout=20,
                               capture_output=True, text=True)

            cli("pair", "--server", fixture.address, "--invite", fixture.invite(owner))
            cli("config", "--codex-exe", str(exe))
            cli("sync-once")
            pc = fixture.devices(owner)[0]["pcId"]
            rows = fixture.request("GET", f"/v1/pcs/{pc}/snapshot", owner)["sessions"]
            observed = {row["sessionId"].split(":", 1)[-1]: row["status"] for row in rows
                        if row["provider"] == "codex"}
            assert observed == {key: case[0] for key, case in cases.items()}, observed
            print("PASS running Codex projection, stale snapshot, genuine terminal results, and rollout fallback")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("server", type=Path)
    parser.add_argument("pc_cli", type=Path)
    args = parser.parse_args()
    verify(args.server.resolve(), args.pc_cli.resolve())
