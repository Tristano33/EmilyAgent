using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Emily.Services.Mcp;

/// <summary>Renombra una herramienta MCP con el prefijo del servidor para evitar colisiones.</summary>
internal sealed class PrefixedAIFunction : DelegatingAIFunction
{
    private readonly string _name;
    private readonly string _serverName;

    public PrefixedAIFunction(AIFunction inner, string name, string serverName)
        : base(inner)
    {
        _name = name;
        _serverName = serverName;
    }

    public override string Name => _name;

    public override string Description
    {
        get
        {
            var description = base.Description;
            return string.IsNullOrWhiteSpace(description)
                ? $"[MCP {_serverName}]"
                : $"[MCP {_serverName}] {description}";
        }
    }
}

/// <summary>Pide confirmación al usuario antes de ejecutar una herramienta MCP.</summary>
internal sealed class ApprovalAIFunction : DelegatingAIFunction
{
    private readonly string _serverName;
    private readonly string _toolName;
    private readonly Func<Func<string, string, string, Task<bool>>?> _handlerProvider;
    private readonly bool _autoApprove;

    public ApprovalAIFunction(
        AIFunction inner,
        string serverName,
        string toolName,
        Func<Func<string, string, string, Task<bool>>?> handlerProvider,
        bool autoApprove)
        : base(inner)
    {
        _serverName = serverName;
        _toolName = toolName;
        _handlerProvider = handlerProvider;
        _autoApprove = autoApprove;
    }

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var handler = _handlerProvider();
        if (handler is not null && !_autoApprove)
        {
            var payload = new Dictionary<string, object?>();
            foreach (var pair in arguments)
                payload[pair.Key] = pair.Value;

            var json = JsonSerializer.Serialize(payload);
            var approved = await handler(_serverName, _toolName, json).ConfigureAwait(false);
            if (!approved)
            {
                return $"El usuario denegó la ejecución de la herramienta MCP {_serverName}:{_toolName}. No se ejecutó.";
            }
        }

        return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
    }
}
