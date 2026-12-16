using System.Collections.Generic;

namespace Emily.Models;

/// <summary>Configuración de servidores MCP en &lt;config&gt;/mcp.json.</summary>
public sealed class McpConfigFile
{
    public Dictionary<string, McpServerConfig> McpServers { get; set; } = new();
}

/// <summary>
/// Servidor MCP. Admite transporte local por stdio (command/args/env) y transporte
/// HTTP/SSE (url/headers). El campo <see cref="Transport"/> puede ser
/// "stdio", "http" o "sse".
/// </summary>
public sealed class McpServerConfig
{
    public string Transport { get; set; } = "stdio";
    public string Command { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new();
    public string Url { get; set; } = "";
    public Dictionary<string, string> Headers { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public bool AutoApprove { get; set; }
}

/// <summary>Estado de conexión de un servidor MCP tras la última recarga.</summary>
public sealed record McpServerStatus(
    string Name,
    string Transport,
    bool Enabled,
    bool Connected,
    int ToolCount,
    string Error = "")
{
    public string StatusLabel => !Enabled
        ? "desactivado"
        : Connected
            ? (ToolCount == 1 ? "conectado · 1 herramienta" : $"conectado · {ToolCount} herramientas")
            : "error";
    public string StatusBrush => !Enabled ? "#8B94A8" : Connected ? "#3FB950" : "#F85149";
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
}
