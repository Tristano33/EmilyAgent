using System;

namespace Emily.Models;

public sealed class Session
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string ProjectId { get; init; } = "";
    public string Title { get; set; } = "Nueva sesión";
    public AgentModeKind Mode { get; set; } = AgentModeKind.Development;
    public string UpdatedLabel { get; set; } = "ahora";
    public string Summary { get; set; } = "";
    public bool IsCorrupted { get; set; }
    public string RecoveryNote { get; set; } = "";
}
