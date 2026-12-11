namespace PcClient.Core.Models;

internal static class FullDeviceWorkspace
{
    public const string CodexId = "ws-full-codex";
    public const string AntigravityId = "ws-full-antigravity";

    public static bool IsReservedId(string? workspaceId) => workspaceId is CodexId or AntigravityId;

    public static string ForProvider(string provider) =>
        provider == ProviderNames.Antigravity ? AntigravityId : CodexId;

    public static string ForManagedSession(ManagedSessionRecord session, PcClientState state) =>
        state.FullDeviceAccess && !state.Workspaces.Any(workspace =>
            workspace.WorkspaceId == session.WorkspaceId && Directory.Exists(workspace.AbsolutePath))
            ? ForProvider(session.Provider)
            : session.WorkspaceId;

    public static AuthorizedWorkspace? Resolve(string? workspaceId, string defaultDirectory)
    {
        string? provider = workspaceId switch
        {
            CodexId => ProviderNames.Codex,
            AntigravityId => ProviderNames.Antigravity,
            _ => null
        };
        return provider is null ? null : new AuthorizedWorkspace
        {
            WorkspaceId = workspaceId!,
            DisplayName = provider == ProviderNames.Codex ? "整机访问（Codex）" : "整机访问（Antigravity）",
            Provider = provider,
            AbsolutePath = defaultDirectory,
            AllowRemoteControl = true,
            UseFullDeviceAccess = true
        };
    }
}
