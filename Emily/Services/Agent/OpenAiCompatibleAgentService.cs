using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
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

    /// <summary>Límite de rondas de herramientas por turno para evitar bucles y coste descontrolado.</summary>
    private const int MaxToolIterationsPerRequest = 12;
    private const int MaxHistoryToolArgumentChars = 300;
    private const int MaxHistoryToolResultChars = 600;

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
        var invokingClient = new FunctionInvokingChatClient(chatClient)
        {
            MaximumIterationsPerRequest = MaxToolIterationsPerRequest
        };
        var agent = new ChatClientAgent(
            invokingClient,
            new ChatClientAgentOptions
            {
                Name = "Emily",
                Description = "Agente de desarrollo Laravel + Inertia Vue + Livewire",
                ChatOptions = new ChatOptions
                {
                    Instructions = request.SystemPrompt,
                    Tools = tools.Count > 0 ? tools : null
                },
                UseProvidedChatClientAsIs = true
            });
        var session = await agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);

        var messages = new List<AiChatMessage>();
        foreach (var message in request.History)
        {
            var text = BuildHistoryText(message);
            if (string.IsNullOrWhiteSpace(text))
                continue;

            var role = message.Role == ChatMessageRole.User ? ChatRole.User : ChatRole.Assistant;
            messages.Add(new AiChatMessage(role, text));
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

    /// <summary>
    /// Reconstruye el texto de un mensaje del historial incluyendo las herramientas que se
    /// ejecutaron en ese turno, para que el agente recuerde lo que leyó y qué devolvieron.
    /// </summary>
    private static string BuildHistoryText(EmilyChatMessage message)
    {
        var text = (message.Text ?? "").Trim();
        if (message.ToolCalls.Count == 0)
            return text;

        var sb = new StringBuilder();
        if (text.Length > 0)
            sb.AppendLine(text);

        sb.AppendLine();
        sb.AppendLine("[Herramientas ejecutadas en este turno]");
        foreach (var call in message.ToolCalls)
        {
            var result = Truncate(call.Result, MaxHistoryToolResultChars)
                .Replace("\r\n", "\n")
                .Replace('\n', ' ');
            sb.Append("- ").Append(call.Name)
              .Append('(').Append(Truncate(call.Arguments, MaxHistoryToolArgumentChars)).Append(")")
              .Append(" → ").Append(result);
            if (call.IsError)
                sb.Append(" [error]");
            sb.AppendLine();
        }

        return sb.ToString().Trim();
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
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
