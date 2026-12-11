using AgentAdapters.Models;

namespace AgentAdapters.Codex;

public sealed record CodexAppServerOptions : AdapterLaunchOptions
{
    public IReadOnlyList<string> SubcommandArguments { get; init; } = ["app-server"];

    public bool ExperimentalApi { get; init; } = false;
    public bool FullDeviceAccess { get; init; }

    public string? Model { get; init; }

    public IReadOnlyList<string> BuildArguments()
    {
        var args = new List<string>(SubcommandArguments.Count + ExtraArguments.Count);
        args.AddRange(SubcommandArguments);
        args.AddRange(ExtraArguments);
        return args;
    }
}
