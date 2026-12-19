using System.Collections.Generic;

namespace Emily.Models;

public sealed class AppSettings
{
    public const string DefaultBaseUrl = "https://api.openai.com/v1";
    public const string DefaultModel = "gpt-5-codex";
    public const string DefaultAgentName = "Emily";
    public const string DefaultAgentDescription = "agente de desarrollo especializada en aplicaciones Laravel con Inertia + Vue y Livewire";
    public const int DefaultTokenBudgetPerSession = 200_000;

    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string Model { get; set; } = DefaultModel;
    public string ApiKey { get; set; } = "";
    public string ActiveModelId { get; set; } = "";
    public List<ModelProfile> Models { get; set; } = new();
    public string AgentName { get; set; } = "";
    public string AgentDescription { get; set; } = "";
    public string AgentInstructions { get; set; } = "";
    public int TokenBudgetPerSession { get; set; } = DefaultTokenBudgetPerSession;
}
