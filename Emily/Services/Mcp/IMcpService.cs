using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Emily.Models;
using Microsoft.Extensions.AI;

namespace Emily.Services.Mcp;

public interface IMcpService : IAsyncDisposable
{
    string ConfigPath { get; }
    int ConfiguredServerCount { get; }
    IReadOnlyList<string> Warnings { get; }
    IReadOnlyList<AITool> GetTools();
    IReadOnlyList<McpToolInfo> GetToolInfos();
    IReadOnlyList<McpServerStatus> GetServerStatuses();

    /// <summary>Se dispara cuando termina una recarga (manual o automática).</summary>
    event Action? StateChanged;

    /// <summary>
    /// Se invoca antes de ejecutar una herramienta MCP que no tenga AutoApprove.
    /// Recibe (servidor, herramienta, argumentos en JSON) y devuelve true para permitir.
    /// Si es null, las herramientas se ejecutan sin preguntar.
    /// </summary>
    Func<string, string, string, Task<bool>>? ToolApprovalHandler { get; set; }

    Task RefreshAsync(Project? project, CancellationToken cancellationToken = default);

    IReadOnlyDictionary<string, McpServerConfig> GetServerConfigs();
    Task SaveServerAsync(string name, McpServerConfig server, Project? project, CancellationToken cancellationToken = default);
    Task RemoveServerAsync(string name, Project? project, CancellationToken cancellationToken = default);
    Task SetServerEnabledAsync(string name, bool enabled, Project? project, CancellationToken cancellationToken = default);
}
