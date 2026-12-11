namespace Arc.Protocol;

public sealed record ConversationMessage(string Id, string Role, string Text);

public sealed record ConversationPage(string Status, IReadOnlyList<ConversationMessage> Messages, string? NextCursor = null);

public sealed record ConversationReadRequest(Guid RequestId, string SessionId, string? Cursor);
