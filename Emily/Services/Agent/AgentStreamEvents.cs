using System;

namespace Emily.Services.Agent;

public abstract record AgentStreamEvent;

public sealed record AgentTextDelta(string Text) : AgentStreamEvent;

public sealed record AgentToolCall(string CallId, string Name, string ArgumentsJson) : AgentStreamEvent;

public sealed record AgentToolResult(string CallId, string Name, string Result, bool IsError) : AgentStreamEvent;

/// <summary>Consumo estimado o real de tokens del turno (entrada + salida).</summary>
public sealed record AgentUsage(int InputTokens, int OutputTokens, bool IsEstimate) : AgentStreamEvent
{
    public int TotalTokens => Math.Max(0, InputTokens) + Math.Max(0, OutputTokens);
}
