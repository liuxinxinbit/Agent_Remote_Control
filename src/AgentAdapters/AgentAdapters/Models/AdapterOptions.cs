namespace AgentAdapters.Models;

public enum ServerRequestPolicy
{
    DeclineByDefault,
    AcceptForDiagnostics,
    DelegateToHandler
}

public abstract record AdapterLaunchOptions
{
    public required string ExecutablePath { get; init; }

    public required string WorkspacePath { get; init; }

    public IReadOnlyList<string> ExtraArguments { get; init; } = Array.Empty<string>();

    public string ProviderProfileId { get; init; } = "default-local";

    public IReadOnlyDictionary<string, string?> EnvironmentVariables { get; init; } =
        new Dictionary<string, string?>();

    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan TurnTimeout { get; init; } = TimeSpan.FromMinutes(3);

    public int StderrBufferCapacity { get; init; } = 200;

    public ServerRequestPolicy ServerRequestPolicy { get; init; } = ServerRequestPolicy.DeclineByDefault;

    public string ClientName { get; init; } = "AgentRemoteControl";

    public string ClientTitle { get; init; } = "Agent Remote Control";

    public string ClientVersion { get; init; } = "0.1.0";
}
