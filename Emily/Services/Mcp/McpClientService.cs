using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Emily.Models;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Emily.Services.Mcp;

/// <summary>
/// Carga servidores MCP desde &lt;config&gt;/mcp.json (stdio local, HTTP o SSE) y
/// expone sus herramientas como AITool. Vigila el archivo para recargar solo,
/// aplica un tiempo límite por servidor y prefija los nombres de herramienta
/// con el nombre del servidor para evitar colisiones.
/// Los errores de un servidor no bloquean al resto ni a la aplicación.
/// </summary>
public sealed class McpClientService : IMcpService
{
    private static readonly TimeSpan ServerConnectTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ReloadDebounce = TimeSpan.FromMilliseconds(450);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly HashSet<string> ReservedToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "leer_archivo", "listar_archivos", "buscar_patron", "proponer_cambio",
        "ejecutar_comando", "ejecutar_verificacion", "analizar_seguridad"
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly List<McpClient> _clients = [];
    private readonly List<AITool> _tools = [];
    private readonly List<McpToolInfo> _toolInfos = [];
    private readonly List<McpServerStatus> _serverStatuses = [];
    private readonly List<string> _warnings = [];
    private int _configuredServerCount;

    private readonly FileSystemWatcher? _watcher;
    private readonly Timer? _reloadTimer;
    private string _lastLoadedJson = "";
    private string _lastWrittenJson = "";
    private Project? _lastProject;
    private volatile Func<string, string, string, Task<bool>>? _toolApprovalHandler;

    public string ConfigPath { get; }
    public event Action? StateChanged;

    public Func<string, string, string, Task<bool>>? ToolApprovalHandler
    {
        get => _toolApprovalHandler;
        set => _toolApprovalHandler = value;
    }

    public McpClientService(string? baseDirectory = null)
    {
        var root = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Emily");
        ConfigPath = Path.Combine(root, "mcp.json");
        EnsureConfigFile();

        try
        {
            var directory = Path.GetDirectoryName(ConfigPath);
            var fileName = Path.GetFileName(ConfigPath);
            if (!string.IsNullOrEmpty(directory) && !string.IsNullOrEmpty(fileName))
            {
                _watcher = new FileSystemWatcher(directory, fileName)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    EnableRaisingEvents = true
                };
                _watcher.Changed += OnConfigFileEvent;
                _watcher.Created += OnConfigFileEvent;
                _watcher.Renamed += OnConfigFileEvent;
                _watcher.Error += (_, _) => _reloadTimer?.Change(ReloadDebounce, Timeout.InfiniteTimeSpan);
                _reloadTimer = new Timer(_ => OnReloadTimer(), null, Timeout.Infinite, Timeout.Infinite);
            }
        }
        catch
        {
            // Si no se puede observar el archivo, la recarga manual sigue disponible.
        }
    }

    public int ConfiguredServerCount
    {
        get
        {
            lock (_sync)
                return _configuredServerCount;
        }
    }

    public IReadOnlyList<string> Warnings
    {
        get
        {
            lock (_sync)
                return _warnings.ToList();
        }
    }

    public IReadOnlyList<AITool> GetTools()
    {
        lock (_sync)
            return _tools.ToList();
    }

    public IReadOnlyList<McpToolInfo> GetToolInfos()
    {
        lock (_sync)
            return _toolInfos.ToList();
    }

    public IReadOnlyList<McpServerStatus> GetServerStatuses()
    {
        lock (_sync)
            return _serverStatuses.ToList();
    }

    public IReadOnlyDictionary<string, McpServerConfig> GetServerConfigs()
    {
        var config = LoadConfig(out _, out _);
        return config.McpServers ?? new Dictionary<string, McpServerConfig>();
    }

    public async Task RefreshAsync(Project? project, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RefreshCoreAsync(project, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged();
    }

    private async Task RefreshCoreAsync(Project? project, CancellationToken cancellationToken)
    {
        if (project is not null)
            _lastProject = project;

        await DisposeClientsAsync().ConfigureAwait(false);

        lock (_sync)
        {
            _tools.Clear();
            _toolInfos.Clear();
            _serverStatuses.Clear();
            _warnings.Clear();
            _configuredServerCount = 0;
        }

        EnsureConfigFile();
        var config = LoadConfig(out var json, out var configError);
        _lastLoadedJson = json ?? "";
        _lastWrittenJson = "";

        if (configError is not null)
        {
            lock (_sync)
                _warnings.Add(configError);
            return;
        }

        var projectPath = string.IsNullOrWhiteSpace(project?.Path)
            ? ""
            : Platform.PathResolver.ResolveProjectPath(project!.Path);

        var servers = config.McpServers ?? new Dictionary<string, McpServerConfig>();
        var usedToolNames = new HashSet<string>(ReservedToolNames, StringComparer.OrdinalIgnoreCase);

        foreach (var (name, server) in servers)
        {
            if (server is null)
                continue;

            var transport = NormalizeTransport(server.Transport, server.Command, server.Url);

            if (!server.Enabled)
            {
                lock (_sync)
                    _serverStatuses.Add(new McpServerStatus(name, transport, false, false, 0));
                continue;
            }

            lock (_sync)
                _configuredServerCount++;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ServerConnectTimeout);

            McpClient? client = null;
            try
            {
                var clientTransport = CreateTransport(server, transport, projectPath, name);
                client = await McpClient.CreateAsync(
                    clientTransport,
                    new McpClientOptions
                    {
                        InitializationTimeout = ServerConnectTimeout
                    },
                    cancellationToken: timeoutCts.Token).ConfigureAwait(false);

                lock (_sync)
                    _clients.Add(client);

                var serverTools = await client.ListToolsAsync(cancellationToken: timeoutCts.Token)
                    .ConfigureAwait(false);

                var count = 0;
                lock (_sync)
                {
                    foreach (var tool in serverTools)
                    {
                        var exposedName = BuildUniqueToolName(name, tool.Name, usedToolNames);
                        usedToolNames.Add(exposedName);

                        AIFunction exposed = new PrefixedAIFunction(tool, exposedName, name);
                        exposed = new ApprovalAIFunction(
                            exposed,
                            name,
                            tool.Name,
                            () => _toolApprovalHandler,
                            server.AutoApprove);

                        _tools.Add(exposed);

                        var description = string.IsNullOrWhiteSpace(tool.Description)
                            ? $"herramienta MCP de {name}"
                            : tool.Description!;
                        _toolInfos.Add(new McpToolInfo(exposedName, description, true, name));
                        count++;
                    }

                    _serverStatuses.Add(new McpServerStatus(name, transport, true, true, count));
                }
            }
            catch (Exception ex)
            {
                if (client is not null)
                {
                    lock (_sync)
                        _clients.Remove(client);
                    try
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // El servidor pudo cerrarse por sí mismo.
                    }
                }

                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;

                var message = ex is OperationCanceledException
                    ? $"tiempo de conexión agotado ({ServerConnectTimeout.TotalSeconds:0} s)"
                    : ex.Message;

                lock (_sync)
                {
                    _warnings.Add($"{name}: {message}");
                    _serverStatuses.Add(new McpServerStatus(name, transport, true, false, 0, message));
                    _toolInfos.Add(new McpToolInfo(name, $"Error: {message}", false, name));
                }
            }
        }
    }

    public async Task SaveServerAsync(
        string name,
        McpServerConfig server,
        Project? project,
        CancellationToken cancellationToken = default)
    {
        var serverName = (name ?? "").Trim();
        if (serverName.Length == 0)
            throw new InvalidOperationException("Indica un nombre para el servidor MCP.");

        if (serverName.Any(char.IsControl))
            throw new InvalidOperationException("El nombre del servidor contiene caracteres no válidos.");

        if (server is null)
            throw new InvalidOperationException("La configuración del servidor MCP es obligatoria.");

        var transport = NormalizeTransport(server.Transport, server.Command, server.Url);
        server.Transport = transport;

        if (transport == "stdio")
        {
            if (string.IsNullOrWhiteSpace(server.Command))
                throw new InvalidOperationException("Indica el comando a ejecutar (por ejemplo npx o node).");
        }
        else if (!IsValidHttpUrl(server.Url))
        {
            throw new InvalidOperationException("Indica una URL http:// o https:// válida para el servidor MCP.");
        }

        await UpdateConfigAsync(config =>
        {
            config.McpServers ??= new Dictionary<string, McpServerConfig>();
            config.McpServers[serverName] = server;
        }, cancellationToken).ConfigureAwait(false);

        await RefreshAsync(project ?? _lastProject, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveServerAsync(string name, Project? project, CancellationToken cancellationToken = default)
    {
        var serverName = (name ?? "").Trim();
        if (serverName.Length == 0)
            return;

        await UpdateConfigAsync(config =>
        {
            config.McpServers ??= new Dictionary<string, McpServerConfig>();
            config.McpServers.Remove(serverName);
        }, cancellationToken).ConfigureAwait(false);

        await RefreshAsync(project ?? _lastProject, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetServerEnabledAsync(
        string name,
        bool enabled,
        Project? project,
        CancellationToken cancellationToken = default)
    {
        var serverName = (name ?? "").Trim();
        if (serverName.Length == 0)
            return;

        await UpdateConfigAsync(config =>
        {
            if (config.McpServers is not null &&
                config.McpServers.TryGetValue(serverName, out var server) &&
                server is not null)
            {
                server.Enabled = enabled;
            }
        }, cancellationToken).ConfigureAwait(false);

        await RefreshAsync(project ?? _lastProject, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }

            _reloadTimer?.Dispose();
        }
        catch
        {
            // El observador ya pudo estar cerrado.
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeClientsAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UpdateConfigAsync(Action<McpConfigFile> mutate, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConfigFile();
            var config = LoadConfig(out _, out var error);
            if (error is not null)
                throw new InvalidOperationException(error);

            config.McpServers ??= new Dictionary<string, McpServerConfig>();
            mutate(config);

            var json = JsonSerializer.Serialize(config, JsonOptions);
            var directory = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var tempPath = ConfigPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, ConfigPath, overwrite: true);
            _lastWrittenJson = json;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DisposeClientsAsync()
    {
        List<McpClient> clients;
        lock (_sync)
        {
            clients = _clients.ToList();
            _clients.Clear();
        }

        foreach (var client in clients)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // El servidor pudo cerrarse por sí mismo.
            }
        }
    }

    private void OnConfigFileEvent(object sender, FileSystemEventArgs e)
    {
        _reloadTimer?.Change(ReloadDebounce, Timeout.InfiniteTimeSpan);
    }

    private void OnReloadTimer()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return;

            var json = File.ReadAllText(ConfigPath);
            if (string.Equals(json, _lastLoadedJson, StringComparison.Ordinal) ||
                string.Equals(json, _lastWrittenJson, StringComparison.Ordinal))
            {
                return;
            }

            _ = RefreshAsync(_lastProject);
        }
        catch
        {
            // El archivo puede estar a medio escribir; se ignora este intento.
        }
    }

    private void RaiseStateChanged()
    {
        var handlers = StateChanged;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch
            {
                // Un suscriptor no debe romper la recarga.
            }
        }
    }

    private void EnsureConfigFile()
    {
        try
        {
            if (File.Exists(ConfigPath))
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            var template = new McpConfigFile();
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(template, JsonOptions));
        }
        catch
        {
            // La app sigue funcionando sin MCP si no se puede crear el archivo.
        }
    }

    private McpConfigFile LoadConfig(out string? json, out string? error)
    {
        json = null;
        error = null;
        try
        {
            if (!File.Exists(ConfigPath))
                return new McpConfigFile();

            json = File.ReadAllText(ConfigPath);
            if (string.IsNullOrWhiteSpace(json))
                return new McpConfigFile();

            var config = JsonSerializer.Deserialize<McpConfigFile>(json, JsonOptions);
            return config ?? new McpConfigFile();
        }
        catch (Exception ex)
        {
            error = $"mcp.json inválido: {ex.Message}";
            return new McpConfigFile();
        }
    }

    private static IClientTransport CreateTransport(
        McpServerConfig server,
        string transport,
        string projectPath,
        string name)
    {
        if (transport is "http" or "sse")
        {
            var url = ReplacePlaceholders((server.Url ?? "").Trim(), projectPath);
            if (!IsValidHttpUrl(url))
                throw new InvalidOperationException("URL no válida; usa una URL http:// o https://.");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in server.Headers ?? new Dictionary<string, string>())
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                    continue;
                headers[pair.Key.Trim()] = ReplacePlaceholders(pair.Value ?? "", projectPath);
            }

            var httpOptions = new HttpClientTransportOptions
            {
                Endpoint = new Uri(url),
                Name = name,
                TransportMode = transport == "sse" ? HttpTransportMode.Sse : HttpTransportMode.StreamableHttp,
                ConnectionTimeout = ServerConnectTimeout,
                AdditionalHeaders = headers
            };

            return new HttpClientTransport(httpOptions);
        }

        if (string.IsNullOrWhiteSpace(server.Command))
            throw new InvalidOperationException("falta el campo 'command'");

        var command = ReplacePlaceholders(server.Command.Trim(), projectPath);
        if (!IsCommandAvailable(command))
            throw new InvalidOperationException($"comando no encontrado: {command}");

        var arguments = (server.Args ?? [])
            .Select(arg => ReplacePlaceholders(arg ?? "", projectPath))
            .ToList();

        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var pair in StdioClientTransportOptions.GetDefaultEnvironmentVariables())
            environment[pair.Key] = pair.Value;

        foreach (var pair in server.Env ?? new Dictionary<string, string>())
            environment[pair.Key] = ReplacePlaceholders(pair.Value ?? "", projectPath);

        var workingDirectory = !string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath)
            ? projectPath
            : null;

        var stdioOptions = new StdioClientTransportOptions
        {
            Name = name,
            Command = command,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = environment,
            ShutdownTimeout = TimeSpan.FromSeconds(3)
        };

        return new StdioClientTransport(stdioOptions);
    }

    private static bool IsValidHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static string NormalizeTransport(string? transport, string? command, string? url)
    {
        var value = (transport ?? "").Trim().ToLowerInvariant();
        if (value is "http" or "streamable-http" or "streamablehttp")
            return "http";
        if (value == "sse")
            return "sse";
        if (value is "stdio" or "local")
            return "stdio";

        if (value.Length == 0 && string.IsNullOrWhiteSpace(command) && !string.IsNullOrWhiteSpace(url))
            return "http";

        return "stdio";
    }

    private static string BuildUniqueToolName(string serverName, string toolName, HashSet<string> used)
    {
        var baseName = $"{SanitizeIdentifier(serverName)}__{SanitizeIdentifier(toolName)}";
        if (baseName.Length > 64)
            baseName = baseName[..64];

        var candidate = baseName;
        var suffix = 2;
        while (used.Contains(candidate))
        {
            var tail = $"_{suffix++}";
            candidate = baseName.Length + tail.Length > 64
                ? baseName[..(64 - tail.Length)] + tail
                : baseName + tail;
        }

        return candidate;
    }

    private static string SanitizeIdentifier(string? value)
    {
        var raw = (value ?? "").Trim();
        if (raw.Length == 0)
            return "mcp";

        var chars = raw.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        var result = new string(chars).Trim('_');
        return result.Length == 0 ? "mcp" : result;
    }

    private static string ReplacePlaceholders(string value, string projectPath) =>
        string.IsNullOrEmpty(projectPath)
            ? value.Replace("{projectPath}", "", StringComparison.Ordinal)
            : value.Replace("{projectPath}", projectPath, StringComparison.Ordinal);

    private static bool IsCommandAvailable(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;
        if (command.Contains('/') || command.Contains('\\'))
            return File.Exists(command);
        return Processes.ProcessRunner.CommandExists(command);
    }
}
