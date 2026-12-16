using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using Emily.Models;
using Emily.Services.Settings;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;
using EmilyChatMessage = Emily.Models.ChatMessage;

namespace Emily.Services.Agent;

public sealed class OpenAiCompatibleAgentService : IAgentService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly IAppSettingsService _settingsService;

    public OpenAiCompatibleAgentService(IAppSettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    public async IAsyncEnumerable<AgentStreamEvent> StreamReplyAsync(
        AgentRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var settings = _settingsService.Load();
        var baseUrl = (settings.BaseUrl ?? "").Trim().TrimEnd('/');
        var model = (settings.Model ?? "").Trim();
        var apiKey = (settings.ApiKey ?? "").Trim();

        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                "La URL base del proveedor no es válida. Configúrala en Ajustes (⚙), por ejemplo https://api.openai.com/v1.");
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException(
                "Falta el modelo. Configúralo en Ajustes (⚙), por ejemplo gpt-5-codex o llama3.1.");
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            if (!IsLocalEndpoint(endpoint))
            {
                throw new InvalidOperationException(
                    "Falta la API key. Configúrala en Ajustes (⚙) o define OPENAI_API_KEY.");
            }

            // Ollama/LM Studio locales no requieren key, pero el SDK exige un valor no vacío.
            apiKey = "no-key";
        }

        var client = new OpenAIClient(
            new ApiKeyCredential(apiKey),
            new OpenAIClientOptions { Endpoint = endpoint });

        var chatClient = client.GetChatClient(model).AsIChatClient();
        var tools = request.Tools?.ToList() ?? [];
        var agent = new ChatClientAgent(
            chatClient,
            instructions: request.SystemPrompt,
            name: "Emily",
            description: "Agente de desarrollo Laravel + Inertia Vue + Livewire",
            tools: tools.Count > 0 ? tools : null);
        var session = await agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);

        var messages = new List<AiChatMessage>();
        foreach (var message in request.History)
        {
            if (string.IsNullOrWhiteSpace(message.Text))
                continue;

            var role = message.Role == ChatMessageRole.User ? ChatRole.User : ChatRole.Assistant;
            messages.Add(new AiChatMessage(role, message.Text));
        }

        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);

        await foreach (var update in agent.RunStreamingAsync(messages, session, cancellationToken: cancellationToken))
        {
            var emittedText = false;

            if (update.Contents is { Count: > 0 })
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextContent text when !string.IsNullOrEmpty(text.Text):
                            emittedText = true;
                            yield return new AgentTextDelta(text.Text);
                            break;

                        case FunctionCallContent call:
                            var args = call.Arguments is null
                                ? "{}"
                                : JsonSerializer.Serialize(call.Arguments, JsonOptions);
                            if (!string.IsNullOrEmpty(call.CallId))
                                toolNames[call.CallId] = call.Name;
                            yield return new AgentToolCall(call.CallId ?? "", call.Name, args);
                            break;

                        case FunctionResultContent functionResult:
                            toolNames.TryGetValue(functionResult.CallId ?? "", out var toolName);
                            var resultText = functionResult.Result switch
                            {
                                null => "",
                                string s => s,
                                _ => JsonSerializer.Serialize(functionResult.Result, JsonOptions)
                            };
                            var isError = functionResult.Exception is not null;
                            if (isError && resultText.Length == 0)
                                resultText = functionResult.Exception!.Message;
                            yield return new AgentToolResult(
                                functionResult.CallId ?? "",
                                toolName ?? "",
                                resultText,
                                isError);
                            break;
                    }
                }
            }

            if (!emittedText && !string.IsNullOrEmpty(update.Text))
                yield return new AgentTextDelta(update.Text);
        }
    }

    private static bool IsLocalEndpoint(Uri endpoint)
    {
        var host = endpoint.Host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host == "127.0.0.1"
            || host == "::1"
            || host.Equals("0.0.0.0", StringComparison.OrdinalIgnoreCase);
    }
}
