using System.Collections.Generic;
using Microsoft.Extensions.AI;
using EmilyChatMessage = Emily.Models.ChatMessage;

namespace Emily.Services.Agent;

public sealed class AgentRequest
{
    public string SystemPrompt { get; init; } = "";
    public IReadOnlyList<EmilyChatMessage> History { get; init; } = [];
    public IReadOnlyList<AITool> Tools { get; init; } = [];
}
