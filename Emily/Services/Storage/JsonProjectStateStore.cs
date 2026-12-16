using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Emily.Models;

namespace Emily.Services.Storage;

/// <summary>
/// Caché de estado por proyecto con escritura atómica y copia de seguridad.
/// Estructura: &lt;root&gt;/projects/&lt;projectId&gt;/state.cache.json (+ .bak.json)
/// </summary>
public sealed class JsonProjectStateStore : IProjectStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.Ordinal);

    private readonly string _projectsRoot;

    public string BaseDirectory { get; }

    public JsonProjectStateStore(string? baseDirectory = null)
    {
        BaseDirectory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Emily");
        _projectsRoot = Path.Combine(BaseDirectory, "projects");
    }

    public string StateFilePath(string projectId) =>
        Path.Combine(ProjectDirectory(projectId), "state.cache.json");

    private string BackupPath(string projectId) =>
        Path.Combine(ProjectDirectory(projectId), "state.cache.bak.json");

    public ProjectStateCache Load(string projectId)
    {
        var path = StateFilePath(projectId);
        lock (LockFor(path))
        {
            var fromMain = TryLoadFile(path);
            if (fromMain is not null)
            {
                fromMain.ProjectId = Sanitize(projectId);
                return fromMain;
            }

            var fromBackup = TryLoadFile(BackupPath(projectId));
            if (fromBackup is not null)
            {
                fromBackup.ProjectId = Sanitize(projectId);
                return fromBackup;
            }

            return new ProjectStateCache { ProjectId = Sanitize(projectId) };
        }
    }

    public void Save(ProjectStateCache state)
    {
        if (string.IsNullOrWhiteSpace(state.ProjectId))
            return;

        state.ProjectId = Sanitize(state.ProjectId);
        var path = StateFilePath(state.ProjectId);
        lock (LockFor(path))
        {
            SaveCore(state, path);
        }
    }

    public ProjectStateCache Update(string projectId, Action<ProjectStateCache> mutate)
    {
        var path = StateFilePath(projectId);
        lock (LockFor(path))
        {
            var state = TryLoadFile(path) ?? TryLoadFile(BackupPath(projectId)) ?? new ProjectStateCache();
            state.ProjectId = Sanitize(projectId);
            mutate(state);
            state.UpdatedAt = DateTimeOffset.Now;
            SaveCore(state, path);
            return state;
        }
    }

    private void SaveCore(ProjectStateCache state, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            state.UpdatedAt = DateTimeOffset.Now;

            var tempPath = path + ".tmp";
            var json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(tempPath, json);

            var backupPath = BackupPath(state.ProjectId);
            if (File.Exists(path))
                File.Copy(path, backupPath, overwrite: true);

            File.Move(tempPath, path, overwrite: true);

            if (!File.Exists(backupPath))
                File.Copy(path, backupPath, overwrite: true);
        }
        catch
        {
            // Si la caché no se puede escribir, la app sigue funcionando en memoria.
        }
    }

    private ProjectStateCache? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            return JsonSerializer.Deserialize<ProjectStateCache>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static object LockFor(string path) => PathLocks.GetOrAdd(path, _ => new object());

    private string ProjectDirectory(string projectId) =>
        Path.Combine(_projectsRoot, Sanitize(projectId));

    private static string Sanitize(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
}
