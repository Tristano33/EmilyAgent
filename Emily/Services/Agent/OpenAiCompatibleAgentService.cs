using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
        var chatClient = CreateChatClient(settings);
        var tools = request.Tools?.ToList() ?? [];
        var invokingClient = new FunctionInvokingChatClient(chatClient)
        {
            MaximumIterationsPerRequest = MaxToolIterationsPerRequest
        };
        var agentName = string.IsNullOrWhiteSpace(settings.AgentName) ? AppSettings.DefaultAgentName : settings.AgentName.Trim();
        var agentDescription = string.IsNullOrWhiteSpace(settings.AgentDescription)
            ? AppSettings.DefaultAgentDescription
            : settings.AgentDescription.Trim();
        var agent = new ChatClientAgent(
            invokingClient,
            new ChatClientAgentOptions
            {
                Name = agentName,
                Description = agentDescription,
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
        long inputTokens = 0;
        long outputTokens = 0;
        long outputChars = 0;

        await foreach (var update in agent.RunStreamingAsync(messages, session, cancellationToken: cancellationToken))
        {
            var emittedText = false;

            if (update.Contents is { Count: > 0 })
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case UsageContent usage when usage.Details is not null:
                            inputTokens += usage.Details.InputTokenCount ?? 0;
                            outputTokens += usage.Details.OutputTokenCount ?? 0;
                            break;

                        case TextContent text when !string.IsNullOrEmpty(text.Text):
                            emittedText = true;
                            outputChars += text.Text.Length;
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
            {
                outputChars += update.Text.Length;
                yield return new AgentTextDelta(update.Text);
            }
        }

        if (inputTokens > 0 || outputTokens > 0)
        {
            yield return new AgentUsage(
                (int)Math.Min(inputTokens, int.MaxValue),
                (int)Math.Min(outputTokens, int.MaxValue),
                IsEstimate: false);
        }
        else
        {
            // Estimación aproximada: ~4 caracteres por token en entrada y salida.
            var inputChars = (request.SystemPrompt?.Length ?? 0) + messages.Sum(m => m.Text?.Length ?? 0);
            var estimatedInput = (int)Math.Min(int.MaxValue, (inputChars + 3) / 4);
            var estimatedOutput = (int)Math.Min(int.MaxValue, (outputChars + 3) / 4);
            yield return new AgentUsage(estimatedInput, estimatedOutput, IsEstimate: true);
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

    /// <summary>
    /// Hace una llamada corta al modelo con los ajustes dados. Sirve para comprobar
    /// la URL, la API key y el modelo antes de chatear.
    /// </summary>
    public async Task TestConnectionAsync(AppSettings settings)
    {
        var chatClient = CreateChatClient(settings);

        try
        {
            await chatClient.GetResponseAsync(
                [new AiChatMessage(ChatRole.User, "Responde solo: ok")],
                new ChatOptions { MaxOutputTokens = 16 }).ConfigureAwait(false);
        }
        catch (ClientResultException ex) when (ex.Status is 401 or 403)
        {
            throw new InvalidOperationException(
                $"La API key no es válida o no tiene permiso (HTTP {ex.Status}). Revisa la key en Ajustes.", ex);
        }
        catch (ClientResultException ex) when (ex.Status == 404)
        {
            throw new InvalidOperationException(
                "No se encontró el modelo o la ruta de la API (HTTP 404). Revisa el modelo y la URL base.", ex);
        }
        catch (ClientResultException ex) when (ex.Status == 429)
        {
            throw new InvalidOperationException(
                "El proveedor limitó las peticiones o no tiene saldo (HTTP 429). Inténtalo más tarde.", ex);
        }
        catch (ClientResultException ex)
        {
            throw new InvalidOperationException(
                $"El proveedor devolvió un error (HTTP {ex.Status}). {ex.Message}", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                "No se pudo conectar con la URL base. Revisa la URL y tu conexión.", ex);
        }
    }

    /// <summary>Valida los ajustes y crea el cliente de chat. Lanza un mensaje claro si falta algo.</summary>
    private static IChatClient CreateChatClient(AppSettings settings)
    {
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

        return client.GetChatClient(model).AsIChatClient();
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
