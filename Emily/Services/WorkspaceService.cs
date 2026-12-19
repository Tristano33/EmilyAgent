using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Emily.Models;
using Emily.Services.Platform;
using Emily.Services.Projects;
using Emily.Services.Storage;

namespace Emily.Services;

public sealed class WorkspaceService : IWorkspaceService
{
    private readonly List<Project> _projects;
    private readonly ISessionStore _sessionStore;
    private readonly IProjectRegistry _projectRegistry;
    private readonly IProjectStateStore _projectStateStore;
    private readonly List<ProjectRecord> _customRecords = [];
    private readonly Dictionary<string, CachedSession> _sessionMeta = new();
    private readonly string _baseDirectory;
    private int _sessionCounter;

    public WorkspaceService(
        ISessionStore? sessionStore = null,
        IProjectRegistry? projectRegistry = null,
        IProjectStateStore? projectStateStore = null)
    {
        _sessionStore = sessionStore ?? new JsonSessionStore();
        var defaultBaseDirectory = (_sessionStore as JsonSessionStore)?.BaseDirectory;
        var baseDirectory = defaultBaseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Emily");

        _projectRegistry = projectRegistry ?? new JsonProjectRegistry(baseDirectory);
        _projectStateStore = projectStateStore ?? new JsonProjectStateStore(baseDirectory);
        _baseDirectory = baseDirectory;

        _projects = [];

        // Proyectos reales abiertos por el usuario (persistidos en projects.json).
        foreach (var record in _projectRegistry.Load())
        {
            try
            {
                var resolvedPath = PathResolver.ResolveProjectPath(record.Path);
                var cached = _projectStateStore.Load(record.Id);

                if (Directory.Exists(resolvedPath))
                {
                    var project = ProjectScanner.Scan(resolvedPath, record.Id, record.Name);
                    if (_projects.Any(p => p.Id == project.Id))
                        continue;

                    _projects.Add(project);
                    SaveSnapshot(project);
                }
                else if (!string.IsNullOrWhiteSpace(cached.ProjectName) &&
                         !string.IsNullOrWhiteSpace(cached.ProjectPath))
                {
                    // La carpeta no está disponible ahora mismo: se conserva el estado cacheado.
                    var project = new Project
                    {
                        Id = record.Id,
                        Name = cached.ProjectName,
                        Path = cached.ProjectPath,
                        Stack = cached.Stack.ToList(),
                        Info = cached.Info,
                        Sessions = []
                    };
                    if (_projects.Any(p => p.Id == project.Id))
                        continue;

                    _projects.Add(project);
                }
                else
                {
                    continue;
                }

                _customRecords.Add(new ProjectRecord
                {
                    Id = record.Id,
                    Name = record.Name,
                    Path = record.Path,
                    AddedAt = record.AddedAt
                });
            }
            catch
            {
                // Registro inválido o carpeta inaccesible: se omite sin romper el arranque.
            }
        }

        var maxSessionNumber = 0;
        foreach (var project in _projects)
        {
            Hydrate(project);

            foreach (var session in project.Sessions)
            {
                var number = ParseSessionNumber(session.Id);
                if (number > maxSessionNumber)
                    maxSessionNumber = number;
            }
        }

        _sessionCounter = maxSessionNumber;
    }

    public IReadOnlyList<AgentMode> GetAgentModes() =>
    [
        new AgentMode(AgentModeKind.Development, "Desarrollo", "Features Laravel, Inertia, Vue y Livewire"),
        new AgentMode(AgentModeKind.Refactor, "Refactor", "Clean code, patrones y tests"),
        new AgentMode(AgentModeKind.Sanitization, "Sanitización", "OWASP, XSS, SQLi y validación")
    ];

    public IReadOnlyList<Project> GetProjects() => _projects;

    public Project AddProject(string path)
    {
        var resolved = PathResolver.ResolveProjectPath(path);
        if (!Directory.Exists(resolved))
            throw new InvalidOperationException($"La carpeta del proyecto no existe: {path}");

        var existing = _projects.FirstOrDefault(p =>
            string.Equals(PathResolver.ResolveProjectPath(p.Path), resolved, StringComparison.Ordinal));
        if (existing is not null)
            return existing;

        var trimmed = resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var folderName = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(folderName))
            folderName = "proyecto";

        var baseId = ProjectScanner.Slugify(folderName);
        var id = baseId;
        var suffix = 2;
        while (_projects.Any(p => p.Id == id))
            id = $"{baseId}-{suffix++}";

        var project = ProjectScanner.Scan(resolved, id, folderName);
        _projects.Insert(0, project);

        _customRecords.Add(new ProjectRecord
        {
            Id = project.Id,
            Name = project.Name,
            Path = project.Path,
            AddedAt = DateTimeOffset.Now
        });
        _projectRegistry.Save(_customRecords);

        Hydrate(project);
        SaveSnapshot(project);
        return project;
    }

    public Session CreateSession(string projectId, AgentModeKind mode)
    {
        var project = FindProject(projectId);

        _sessionCounter++;
        var now = DateTimeOffset.Now;
        var session = new Session
        {
            Id = $"ses_{_sessionCounter:000}",
            ProjectId = projectId,
            Title = "Nueva sesión",
            Mode = mode,
            UpdatedLabel = "ahora",
            Summary = "sin mensajes"
        };

        project.Sessions.Insert(0, session);
        _sessionMeta[Key(projectId, session.Id)] = new CachedSession
        {
            Id = session.Id,
            Title = session.Title,
            Mode = session.Mode,
            UpdatedLabel = session.UpdatedLabel,
            Summary = session.Summary,
            MessageCount = 0,
            CreatedAt = now,
            UpdatedAt = now,
            JournalFile = $"journal/{session.Id}.jsonl"
        };

        SaveProjectCache(project);
        return session;
    }

    public IReadOnlyList<ChatMessage> LoadMessages(string projectId, string sessionId) =>
        _sessionStore.LoadMessages(projectId, sessionId);

    public ChatMessage AppendMessage(
        string projectId,
        string sessionId,
        ChatMessageRole role,
        string text,
        IReadOnlyList<ToolExchange>? toolCalls = null)
    {
        var project = FindProject(projectId);
        var session = FindSession(project, sessionId);
        var message = new ChatMessage
        {
            Role = role,
            Text = text,
            CreatedAt = DateTimeOffset.Now,
            ToolCalls = toolCalls?.ToList() ?? []
        };

        _sessionStore.AppendMessage(projectId, sessionId, message);

        var meta = GetOrCreateMeta(project, session);
        meta.MessageCount++;
        meta.UpdatedAt = message.CreatedAt;

        session.UpdatedLabel = "ahora";
        session.Summary = meta.MessageCount == 1 ? "1 mensaje" : $"{meta.MessageCount} mensajes";

        if (role == ChatMessageRole.User && IsDefaultTitle(session.Title))
            session.Title = BuildTitle(text);

        TryCompactSession(project.Id, session.Id, meta, force: false);
        if (meta.Checkpoint is not null)
            session.Summary += " · resumen";

        SaveProjectCache(project);
        return message;
    }

    public SessionCheckpoint? GetSessionCheckpoint(string projectId, string sessionId)
    {
        var project = FindProject(projectId);
        var session = FindSession(project, sessionId);
        return GetOrCreateMeta(project, session).Checkpoint;
    }

    public IReadOnlyList<ChatMessage> LoadContextMessages(string projectId, string sessionId)
    {
        var messages = _sessionStore.LoadMessages(projectId, sessionId);
        if (messages.Count == 0)
            return messages;

        var checkpoint = GetSessionCheckpoint(projectId, sessionId);
        var offset = Math.Clamp(checkpoint?.LastMessageOffset ?? 0, 0, messages.Count);
        var active = messages.Skip(offset).ToList();

        if (active.Count > SessionCompactor.MaxContextMessages)
            active = active.Skip(active.Count - SessionCompactor.MaxContextMessages).ToList();

        var totalChars = active.Sum(m => m.Text?.Length ?? 0);
        while (active.Count > 2 && totalChars > SessionCompactor.MaxContextChars)
        {
            totalChars -= active[0].Text?.Length ?? 0;
            active.RemoveAt(0);
        }

        return active;
    }

    public void FlushSession(string projectId, string sessionId)
    {
        try
        {
            var project = FindProject(projectId);
            var session = FindSession(project, sessionId);
            var meta = GetOrCreateMeta(project, session);

            if (TryCompactSession(projectId, sessionId, meta, force: true))
            {
                session.UpdatedLabel = "ahora";
                if (!session.Summary.Contains("resumen", StringComparison.OrdinalIgnoreCase))
                    session.Summary += " · resumen";
                SaveProjectCache(project);
            }
        }
        catch
        {
            // El cierre o cambio de sesión no debe fallar por la compactación.
        }
    }

    private bool TryCompactSession(string projectId, string sessionId, CachedSession meta, bool force)
    {
        if (!force && !ShouldCompactSession(projectId, sessionId, meta))
            return false;

        try
        {
            var messages = _sessionStore.LoadMessages(projectId, sessionId);
            if (messages.Count == 0)
                return false;

            var next = SessionCompactor.BuildCheckpoint(meta.Checkpoint, messages);
            if (next is null)
                return false;

            meta.Checkpoint = next;

            // La memoria del proyecto conserva un resumen condensado de la sesión para futuras sesiones.
            try
            {
                var lines = (next.Summary ?? "")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(line => line.Length > 0)
                    .ToList();
                if (lines.Count > 0)
                {
                    var condensed = string.Join(" · ", lines);
                    AppendProjectMemory(projectId, "Sesión", condensed, sessionId);
                }
            }
            catch
            {
                // La memoria del proyecto es best-effort.
            }

            return true;
        }
        catch
        {
            // La compactación es best-effort: si falla, la sesión sigue funcionando con el journal.
            return false;
        }
    }

    private bool ShouldCompactSession(string projectId, string sessionId, CachedSession meta)
    {
        try
        {
            var messages = _sessionStore.LoadMessages(projectId, sessionId);
            return SessionCompactor.ShouldCompact(messages, meta.Checkpoint);
        }
        catch
        {
            return false;
        }
    }

    public void UpdateSessionMode(string projectId, string sessionId, AgentModeKind mode)
    {
        var project = FindProject(projectId);
        var session = FindSession(project, sessionId);

        session.Mode = mode;
        var meta = GetOrCreateMeta(project, session);
        meta.Mode = mode;
        SaveProjectCache(project);
    }

    public IReadOnlyList<SessionAttachment> GetSessionAttachments(string projectId, string sessionId)
    {
        var project = FindProject(projectId);
        var session = FindSession(project, sessionId);
        return GetOrCreateMeta(project, session).Attachments.ToList();
    }

    public void SaveSessionAttachments(
        string projectId,
        string sessionId,
        IReadOnlyList<SessionAttachment> attachments)
    {
        var project = FindProject(projectId);
        var session = FindSession(project, sessionId);
        var meta = GetOrCreateMeta(project, session);
        meta.Attachments = attachments?.ToList() ?? [];
        SaveProjectCache(project);
    }

    public void RenameProject(string projectId, string name)
    {
        var project = FindProject(projectId);
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0)
            throw new InvalidOperationException("El nombre del proyecto no puede estar vacío.");
        if (trimmed.Length > 80)
            trimmed = trimmed[..80].TrimEnd();

        project.Name = trimmed;

        var record = _customRecords.FirstOrDefault(r => string.Equals(r.Id, project.Id, StringComparison.Ordinal));
        if (record is not null)
        {
            record.Name = trimmed;
        }
        else
        {
            _customRecords.Add(new ProjectRecord
            {
                Id = project.Id,
                Name = trimmed,
                Path = project.Path,
                AddedAt = DateTimeOffset.Now
            });
        }

        _projectRegistry.Save(_customRecords);
        _projectStateStore.Update(project.Id, state => state.ProjectName = trimmed);
    }

    public void RemoveProject(string projectId)
    {
        var project = FindProject(projectId);
        _projects.Remove(project);
        _customRecords.RemoveAll(r => string.Equals(r.Id, project.Id, StringComparison.Ordinal));
        _projectRegistry.Save(_customRecords);

        foreach (var key in _sessionMeta.Keys
                     .Where(k => k.StartsWith(project.Id + "/", StringComparison.Ordinal))
                     .ToList())
        {
            _sessionMeta.Remove(key);
        }

        DeleteProjectData(project.Id);
    }

    public void RenameSession(string projectId, string sessionId, string title)
    {
        var project = FindProject(projectId);
        var session = FindSession(project, sessionId);
        var trimmed = (title ?? "").Trim();
        if (trimmed.Length == 0)
            throw new InvalidOperationException("El título de la sesión no puede estar vacío.");
        if (trimmed.Length > 80)
            trimmed = trimmed[..80].TrimEnd();

        session.Title = trimmed;
        var meta = GetOrCreateMeta(project, session);
        meta.Title = trimmed;
        meta.UpdatedAt = DateTimeOffset.Now;
        SaveProjectCache(project);
    }

    public void DeleteSession(string projectId, string sessionId)
    {
        var project = FindProject(projectId);
        var session = FindSession(project, sessionId);

        project.Sessions.Remove(session);
        _sessionMeta.Remove(Key(projectId, sessionId));
        SaveProjectCache(project);

        try
        {
            _sessionStore.DeleteMessageJournal(projectId, sessionId);
        }
        catch
        {
            // El journal se puede quedar en disco sin afectar al resto.
        }
    }

    public SessionRecoveryReport RepairSessions(string projectId)
    {
        var project = FindProject(projectId);
        var report = _sessionStore.RepairProject(projectId);

        // Recargar las sesiones reparadas y limpiar metadatos antiguos del proyecto.
        foreach (var session in project.Sessions)
            _sessionMeta.Remove(Key(projectId, session.Id));

        Hydrate(project);
        return report;
    }

    public ProjectStateCache LoadProjectState(string projectId) =>
        _projectStateStore.Load(projectId);

    public void SaveProjectState(ProjectStateCache state) =>
        _projectStateStore.Save(state);

    public ProjectStateCache UpdateProjectState(string projectId, Action<ProjectStateCache> mutate) =>
        _projectStateStore.Update(projectId, mutate);

    public IReadOnlyList<ProjectMemoryEntry> LoadProjectMemory(string projectId) =>
        _projectStateStore.Load(projectId).ProjectMemory?.ToList() ?? [];

    public ProjectMemoryEntry? AppendProjectMemory(
        string projectId,
        string kind,
        string text,
        string? sessionId = null)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
            return null;
        if (trimmed.Length > 600)
            trimmed = trimmed[..599].TrimEnd() + "…";

        kind = string.IsNullOrWhiteSpace(kind) ? "Nota" : kind.Trim();
        ProjectMemoryEntry? result = null;

        _projectStateStore.Update(projectId, state =>
        {
            state.ProjectMemory ??= [];
            var existing = state.ProjectMemory.FirstOrDefault(m =>
                string.Equals(m.Text, trimmed, StringComparison.Ordinal));
            if (existing is not null)
            {
                state.ProjectMemory.Remove(existing);
                existing.Kind = kind;
                existing.SessionId = sessionId;
                existing.CreatedAt = DateTimeOffset.Now;
                state.ProjectMemory.Insert(0, existing);
                result = existing;
                return;
            }

            result = new ProjectMemoryEntry
            {
                Kind = kind,
                Text = trimmed,
                SessionId = sessionId,
                CreatedAt = DateTimeOffset.Now
            };
            state.ProjectMemory.Insert(0, result);
            if (state.ProjectMemory.Count > 40)
                state.ProjectMemory.RemoveRange(40, state.ProjectMemory.Count - 40);
        });

        return result;
    }

    private void SaveSnapshot(Project project)
    {
        _projectStateStore.Update(project.Id, state =>
        {
            state.ProjectName = project.Name;
            state.ProjectPath = project.Path;
            state.Stack = project.Stack.ToList();
            state.Info = project.Info;
        });
    }

    private void Hydrate(Project project)
    {
        // Repara de forma transparente caché corrupta, journals con líneas dañadas y sesiones huérfanas.
        _sessionStore.RepairProject(project.Id);
        var cache = _sessionStore.LoadProject(project.Id);

        if (cache is { Sessions.Count: > 0 })
        {
            project.Sessions.Clear();

            foreach (var cached in cache.Sessions)
            {
                if (string.IsNullOrWhiteSpace(cached.Id))
                    continue;

                var session = new Session
                {
                    Id = cached.Id,
                    ProjectId = project.Id,
                    Title = string.IsNullOrWhiteSpace(cached.Title) ? "Nueva sesión" : cached.Title,
                    Mode = cached.Mode,
                    UpdatedLabel = string.IsNullOrWhiteSpace(cached.UpdatedLabel) ? "ahora" : cached.UpdatedLabel,
                    Summary = cached.Summary ?? "",
                    IsCorrupted = cached.IsCorrupted,
                    RecoveryNote = cached.RecoveryNote ?? ""
                };

                project.Sessions.Add(session);
                var meta = CloneMeta(cached);
                // Integridad: un checkpoint con checksum inválido se descarta y se reconstruye del journal.
                if (meta.Checkpoint is not null && !SessionCompactor.IsValid(meta.Checkpoint))
                    meta.Checkpoint = null;
                _sessionMeta[Key(project.Id, session.Id)] = meta;
            }

            if (project.Sessions.Count > 0)
                return;
        }

        var now = DateTimeOffset.Now;
        foreach (var session in project.Sessions)
        {
            _sessionMeta[Key(project.Id, session.Id)] = new CachedSession
            {
                Id = session.Id,
                Title = session.Title,
                Mode = session.Mode,
                UpdatedLabel = session.UpdatedLabel,
                Summary = session.Summary,
                MessageCount = 0,
                CreatedAt = now,
                UpdatedAt = now,
                JournalFile = $"journal/{session.Id}.jsonl"
            };
        }

        SaveProjectCache(project);
    }

    private void SaveProjectCache(Project project)
    {
        var cache = new SessionCacheFile
        {
            SchemaVersion = 1,
            ProjectId = project.Id,
            ProjectPath = project.Path,
            UpdatedAt = DateTimeOffset.Now,
            ActiveSessionId = project.Sessions.FirstOrDefault()?.Id,
            Sessions = project.Sessions.Select(session => ToCachedMeta(project, session)).ToList()
        };

        _sessionStore.SaveProject(cache);
    }

    private CachedSession ToCachedMeta(Project project, Session session)
    {
        var meta = GetOrCreateMeta(project, session);
        meta.Id = session.Id;
        meta.Title = session.Title;
        meta.Mode = session.Mode;
        meta.UpdatedLabel = session.UpdatedLabel;
        meta.Summary = session.Summary;

        if (string.IsNullOrWhiteSpace(meta.JournalFile))
            meta.JournalFile = $"journal/{session.Id}.jsonl";

        return meta;
    }

    private CachedSession GetOrCreateMeta(Project project, Session session)
    {
        var key = Key(project.Id, session.Id);
        if (_sessionMeta.TryGetValue(key, out var meta))
            return meta;

        meta = new CachedSession
        {
            Id = session.Id,
            Title = session.Title,
            Mode = session.Mode,
            UpdatedLabel = session.UpdatedLabel,
            Summary = session.Summary,
            MessageCount = 0,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
            JournalFile = $"journal/{session.Id}.jsonl"
        };
        _sessionMeta[key] = meta;
        return meta;
    }

    private Project FindProject(string projectId) =>
        _projects.FirstOrDefault(p => p.Id == projectId)
        ?? throw new InvalidOperationException($"No existe el proyecto '{projectId}'.");

    private static Session FindSession(Project project, string sessionId) =>
        project.Sessions.FirstOrDefault(s => s.Id == sessionId)
        ?? throw new InvalidOperationException($"No existe la sesión '{sessionId}' en el proyecto '{project.Id}'.");

    private static string Key(string projectId, string sessionId) => $"{projectId}/{sessionId}";

    private void DeleteProjectData(string projectId)
    {
        try
        {
            var projectsRoot = Path.GetFullPath(Path.Combine(_baseDirectory, "projects"));
            var directory = Path.GetFullPath(Path.Combine(projectsRoot, Sanitize(projectId)));
            var rootWithSeparator = projectsRoot.EndsWith(Path.DirectorySeparatorChar)
                ? projectsRoot
                : projectsRoot + Path.DirectorySeparatorChar;

            // Solo se borra caché local dentro de <config>/projects; nunca la carpeta del proyecto.
            if (!directory.StartsWith(rootWithSeparator, StringComparison.Ordinal))
                return;

            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Si la caché local no se puede borrar, el proyecto igual se quitó del listado.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // El journal se puede quedar en disco sin afectar al resto.
        }
    }

    private static string Sanitize(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private static int ParseSessionNumber(string id)
    {
        if (!id.StartsWith("ses_", StringComparison.OrdinalIgnoreCase))
            return 0;

        return int.TryParse(id[4..], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;
    }

    private static bool IsDefaultTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ||
        string.Equals(title.Trim(), "Nueva sesión", StringComparison.OrdinalIgnoreCase);

    private static string BuildTitle(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var flat = string.Join(" ", words);
        if (flat.Length == 0)
            return "Nueva sesión";

        const int maxLength = 48;
        return flat.Length <= maxLength ? flat : flat[..(maxLength - 1)].TrimEnd() + "…";
    }

    private static CachedSession CloneMeta(CachedSession cached) => new()
    {
        Id = cached.Id,
        Title = cached.Title,
        Mode = cached.Mode,
        UpdatedLabel = cached.UpdatedLabel,
        Summary = cached.Summary,
        MessageCount = cached.MessageCount,
        CreatedAt = cached.CreatedAt,
        UpdatedAt = cached.UpdatedAt,
        JournalFile = cached.JournalFile,
        IsCorrupted = cached.IsCorrupted,
        RecoveryNote = cached.RecoveryNote ?? "",
        Attachments = cached.Attachments?.ToList() ?? [],
        Checkpoint = cached.Checkpoint is null
            ? null
            : new SessionCheckpoint
            {
                Turn = cached.Checkpoint.Turn,
                Summary = cached.Checkpoint.Summary,
                Decisions = cached.Checkpoint.Decisions.ToList(),
                TouchedFiles = cached.Checkpoint.TouchedFiles.ToList(),
                PendingTasks = cached.Checkpoint.PendingTasks.ToList(),
                LastMessageOffset = cached.Checkpoint.LastMessageOffset,
                Sha256 = cached.Checkpoint.Sha256,
                CreatedAt = cached.Checkpoint.CreatedAt
            }
    };
}
