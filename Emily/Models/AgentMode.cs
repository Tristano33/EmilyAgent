namespace Emily.Models;

public enum AgentModeKind
{
    Development,
    Refactor,
    Sanitization
}

public sealed record AgentMode(
    AgentModeKind Kind,
    string Name,
    string Description);
