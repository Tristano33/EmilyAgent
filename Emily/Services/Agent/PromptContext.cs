using System.Collections.Generic;
using Emily.Models;

namespace Emily.Services.Agent;

public sealed record PromptContext(
    AgentModeKind Mode,
    string ProjectName,
    string ProjectPath,
    string StackSummary,
    string Branch,
    IReadOnlyList<string> Attachments,
    string SessionSummary = "",
    string ProjectMap = "",
    string SessionChanges = "");
