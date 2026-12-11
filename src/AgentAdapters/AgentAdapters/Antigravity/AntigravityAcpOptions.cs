using AgentAdapters.Models;

namespace AgentAdapters.Antigravity;

public sealed record AntigravityAcpOptions : AdapterLaunchOptions
{
    public IReadOnlyList<string> SubcommandArguments { get; init; } = ["acp"];

    public int ProtocolVersion { get; init; } = 1;

    public IReadOnlyList<string> BuildArguments()
    {
        var args = new List<string>(SubcommandArguments.Count + ExtraArguments.Count);
        args.AddRange(SubcommandArguments);
        args.AddRange(ExtraArguments);
        return args;
    }
}
