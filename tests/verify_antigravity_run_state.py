"""Check Antigravity status mapping and duplicate native session projection."""

from pathlib import Path
from tempfile import TemporaryDirectory
from xml.sax.saxutils import quoteattr
import subprocess


SOURCE = r"""
using System.Reflection;
using System.Text;
using Arc.Protocol;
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

var resolve = monitor.GetMethod("ResolveDesktopWorkspaceId", PrivateStatic)!;
var workspace = new AuthorizedWorkspace {
    WorkspaceId = "studio", AbsolutePath = Directory.GetCurrentDirectory(),
    Provider = "antigravity", AllowRemoteControl = true
};
var state = new PcClientState { Workspaces = [workspace] };
var observed = new ManagedSessionRecord {
    NativeSessionId = Guid.NewGuid().ToString(), NativeWorkspacePath = workspace.AbsolutePath
};
typeof(ManagedSessionRecord).GetProperty("UseAntigravityDesktopStorage",
    BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(observed, true);
string Route() => (string)resolve.Invoke(null, ["antigravity", observed, state])!;
Require(Route() == "studio", "The matching authorized Antigravity project was not routable");
workspace.AllowRemoteControl = false;
Require(Route() == "antigravity-observed", "A revoked project remained writable");
workspace.AllowRemoteControl = true;
workspace.Provider = "codex";
Require(Route() == "antigravity-observed", "Codex permission granted Antigravity access");
workspace.Provider = "antigravity";
observed.NativeWorkspacePath = Path.GetTempPath();
Require(Route() == "antigravity-observed", "A different project inherited access");

static byte[] Field(int number, byte[] value)
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write7BitEncodedInt(number * 8 + 2);
    writer.Write7BitEncodedInt(value.Length);
    writer.Write(value);
    return stream.ToArray();
}
static byte[] Str(int number, string value) => Field(number, Encoding.UTF8.GetBytes(value));
var history = monitor.Assembly.GetType("PcClient.Core.Execution.AntigravityConversationHistory")!;
var parse = history.GetMethod("ParseStep", PrivateStatic)!;
ContentBlock Tool(string name, string args, string output)
{
    byte[] call = Field(5, Field(4, [..Str(2, name), ..Str(3, args)]));
    byte[] payload = [..call, ..Field(140, Field(2, Str(1, output)))];
    var message = (ConversationMessage)parse.Invoke(null, ["1", 132, payload, 3])!;
    return message.Blocks!.Single();
}
var commandBlock = Tool("run_command", "{\"CommandLine\":\"dotnet test\"}", "Command exited with code 1\nCommand output:\nfailed");
Require(commandBlock.ExitCode == 1 && commandBlock.Status == "error" && commandBlock.Output!.EndsWith("failed"),
    "Missing command output or incorrect exit status");
var change = Tool("edit_file", "{\"Path\":\"app.py\",\"Edits\":[{\"Target\":\"old\",\"Replacement\":\"new\"}]}", "");
Require(change.Kind == "file_diff" && change.Additions == 1 && change.Deletions == 1 && change.Diff!.Contains("+new"),
    "Edit details lost");
var longAnswer = new ConversationMessage("1", "assistant", "final", Blocks:
    [..Enumerable.Repeat(new ContentBlock("command", Command:"echo"), 90), new ContentBlock("markdown", Text:"final")]);
var limit = typeof(PcClientRuntime).GetMethod("LimitPhoneHistoryPage", PrivateStatic)!;
var page = (ConversationMessage[])limit.Invoke(null, [new[] { longAnswer }])!;
Require(page[0].Blocks!.Count <= 64 && page[0].Blocks!.Last().Text == "final", "Long history lost its final answer");
Console.WriteLine("PASS scoped Antigravity permissions, command exit, edits and long answer preservation");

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
