using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Emily.Models;

namespace Emily.Services.Storage;

/// <summary>
/// Caché de sesiones por proyecto con escritura atómica y journals JSONL por sesión.
/// Estructura: <root>/projects/<projectId>/sessions.cache.json + journal/<sessionId>.jsonl
/// </summary>
public sealed class JsonSessionStore : ISessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions JournalJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _projectsRoot;

    public string BaseDirectory { get; }

    public JsonSessionStore(string? baseDirectory = null)
    {
        BaseDirectory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Emily");
        _projectsRoot = Path.Combine(BaseDirectory, "projects");
    }

    public SessionCacheFile? LoadProject(string projectId)
    {
        var fromMain = TryLoadFile(CachePath(projectId));
        if (fromMain is not null)
            return fromMain;

        // Recuperación desde la copia de seguridad si la caché principal está corrupta.
        return TryLoadFile(BackupPath(projectId));
    }

    public void SaveProject(SessionCacheFile cache)
    {
        var directory = ProjectDirectory(cache.ProjectId);
        Directory.CreateDirectory(directory);
        cache.UpdatedAt = DateTimeOffset.Now;

        var path = CachePath(cache.ProjectId);
        var tempPath = path + ".tmp";
        var json = JsonSerializer.Serialize(cache, JsonOptions);
        File.WriteAllText(tempPath, json);

        var backupPath = BackupPath(cache.ProjectId);
        if (File.Exists(path))
            File.Copy(path, backupPath, overwrite: true);

        File.Move(tempPath, path, overwrite: true);

        // En el primer guardado aún no hay versión anterior: creamos la copia de seguridad.
        if (!File.Exists(backupPath))
            File.Copy(path, backupPath, overwrite: true);
    }

    public IReadOnlyList<ChatMessage> LoadMessages(string projectId, string sessionId)
    {
        var path = JournalPath(projectId, sessionId);
        var messages = new List<ChatMessage>();

        if (!File.Exists(path))
            return messages;

        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            try
            {
                var entry = JsonSerializer.Deserialize<JournalEntry>(line, JournalJsonOptions);
                if (entry is null)
                    continue;

                messages.Add(new ChatMessage
                {
                    Role = entry.Role,
                    Text = entry.Text,
                    CreatedAt = entry.CreatedAt,
                    ToolCalls = entry.ToolCalls ?? []
                });
            }
            catch
            {
                // Tolerancia a líneas corruptas/truncadas en el journal.
            }
        }

        return messages;
    }

    public void AppendMessage(string projectId, string sessionId, ChatMessage message)
    {
        Directory.CreateDirectory(Path.Combine(ProjectDirectory(projectId), "journal"));

        var path = JournalPath(projectId, sessionId);
        var entry = new JournalEntry
        {
            Role = message.Role,
            Text = message.Text,
            CreatedAt = message.CreatedAt,
            ToolCalls = message.ToolCalls ?? []
        };

        var line = JsonSerializer.Serialize(entry, JournalJsonOptions) + "\n";
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream);
        writer.Write(line);
        writer.Flush();
        stream.Flush(true);
    }

    private string ProjectDirectory(string projectId) =>
        Path.Combine(_projectsRoot, Sanitize(projectId));

    private string CachePath(string projectId) =>
        Path.Combine(ProjectDirectory(projectId), "sessions.cache.json");

    private string BackupPath(string projectId) =>
        Path.Combine(ProjectDirectory(projectId), "sessions.cache.bak.json");

    private string JournalPath(string projectId, string sessionId) =>
        Path.Combine(ProjectDirectory(projectId), "journal", Sanitize(sessionId) + ".jsonl");

    private static string Sanitize(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private static SessionCacheFile? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            return JsonSerializer.Deserialize<SessionCacheFile>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
