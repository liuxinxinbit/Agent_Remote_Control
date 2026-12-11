"""Check Antigravity status mapping and duplicate native session projection."""

from pathlib import Path
from tempfile import TemporaryDirectory
from xml.sax.saxutils import quoteattr
import subprocess


SOURCE = r"""
using System.Reflection;
using Microsoft.Data.Sqlite;
using PcClient.Core.Models;
using PcClient.Core.Runtime;

const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
var monitor = typeof(PcClientRuntime).Assembly.GetType("PcClient.Core.Execution.DesktopSessionMonitor")!;
var readIndex = monitor.GetMethod("ReadAntigravityIndex", PrivateStatic)!;
var useMirror = monitor.GetMethod("ShouldUseAntigravityMirror", PrivateStatic)!;
var project = typeof(PcClientRuntime).GetMethod("ProjectManagedConversation", PrivateStatic)!;
var now = DateTimeOffset.UtcNow;
using var db = new SqliteConnection("Data Source=:memory:");
db.Open();

ManagedSessionRecord Read(string raw, bool busy, bool killed, DateTimeOffset updated, bool inferred = false)
{
    using var command = db.CreateCommand();
    command.CommandText = "SELECT $id, 'test', '', $updated, $status, $busy, $killed, NULL, NULL, 'antigravity', $inferred";
    command.Parameters.AddWithValue("$id", "e3305041-84fb-4890-9d5c-eddb38756d90");
    command.Parameters.AddWithValue("$updated", updated.ToString("O"));
    command.Parameters.AddWithValue("$status", raw);
    command.Parameters.AddWithValue("$busy", busy);
    command.Parameters.AddWithValue("$killed", killed);
    command.Parameters.AddWithValue("$inferred", inferred);
    using var row = command.ExecuteReader();
    var entries = (IEnumerable<(ManagedSessionRecord Session, bool InferredIdle)>)
        readIndex.Invoke(null, [row, ".", false, null])!;
    var result = entries.Single();
    Require(result.InferredIdle == inferred, "Fallback provenance was lost");
    return result.Session;
}

bool UseMirror(ManagedSessionRecord desktop, ManagedSessionRecord mirror) =>
    (bool)useMirror.Invoke(null, [desktop, mirror])!;
ManagedSessionRecord Project(ManagedSessionRecord managed, ManagedSessionRecord source, bool executing = false) =>
    (ManagedSessionRecord)project.Invoke(null, [managed, source, executing])!;

var busy = Read("CASCADE_RUN_STATUS_IDLE", true, false, now);
var done = Read("CASCADE_RUN_STATUS_IDLE", false, false, now.AddSeconds(2));
var mirror = Read("", false, false, now.AddSeconds(2), inferred: true);
Require(busy.Status == "running", "IDLE with background work was ignored");
Require(done.Status == "idle", "Fully idle still displayed running");
Require(Read("CASCADE_RUN_STATUS_PAUSED", true, false, now).Status == "waiting", "Paused lost its state");
Require(Read("CASCADE_RUN_STATUS_RUNNING", true, true, now).Status == "idle", "Killed displayed running");
Require(!UseMirror(busy, mirror) && !UseMirror(busy, done), "Mirror hid authoritative desktop activity");
Require(UseMirror(done, Read("CASCADE_RUN_STATUS_RUNNING", false, false, now.AddSeconds(3))),
    "Explicit newer activity was hidden");

var managed = new ManagedSessionRecord { SessionId = "managed", WorkspaceId = "original", Status = "idle",
    UpdatedAtUtc = now.AddSeconds(-1), NativeSessionId = busy.NativeSessionId };
var projected = Project(managed, busy);
Require(projected.Status == "running" && projected.SessionId == "managed" && projected.WorkspaceId == "original" &&
    managed.Status == "idle", "Native status lost the managed route or changed durable state");
Require(Project(managed, busy, executing: true).Status == "idle", "Current managed command lost precedence");
Require(Project(projected, done).Status == "idle", "Desktop completion was hidden by stale managed state");
Console.WriteLine("PASS Antigravity background run, waiting, completion, and managed shadow handling");

static void Require(bool test, string error)
{
    if (!test) throw new InvalidOperationException(error);
}
"""


if __name__ == "__main__":
    core = (Path(__file__).resolve().parents[1] / "src/PcClient/PcClient.Core/PcClient.Core.csproj").resolve()
    with TemporaryDirectory(prefix="arc-antigravity-status-") as temp:
        project = Path(temp) / "Fixture.csproj"
        project.write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net9.0</TargetFramework>'
            '<OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>'
            f'<ItemGroup><ProjectReference Include={quoteattr(str(core))}/></ItemGroup></Project>',
            encoding="utf-8",
        )
        (project.parent / "Program.cs").write_text(SOURCE, encoding="utf-8")
        subprocess.run(["dotnet", "run", "--project", str(project)], check=True, timeout=90)
