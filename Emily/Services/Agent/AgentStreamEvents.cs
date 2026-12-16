namespace Emily.Services.Agent;

public abstract record AgentStreamEvent;

public sealed record AgentTextDelta(string Text) : AgentStreamEvent;

public sealed record AgentToolCall(string CallId, string Name, string ArgumentsJson) : AgentStreamEvent;

public sealed record AgentToolResult(string CallId, string Name, string Result, bool IsError) : AgentStreamEvent;
