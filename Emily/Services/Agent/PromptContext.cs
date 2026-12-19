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
    string SessionChanges = "",
    string AgentName = AppSettings.DefaultAgentName,
    string AgentDescription = AppSettings.DefaultAgentDescription,
    string AgentInstructions = "",
    string SecurityReport = "",
    string AdditionalSystemPrompt = "",
    string ProjectMemory = "",
    string ProjectMetrics = "",
    string RefactorBaseline = "");
