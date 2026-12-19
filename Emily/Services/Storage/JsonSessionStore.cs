using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
        // Solo se respalda una caché principal válida: una caché corrupta no debe pisar la copia buena.
        if (File.Exists(path) && TryLoadFile(path) is not null)
            File.Copy(path, backupPath, overwrite: true);

        File.Move(tempPath, path, overwrite: true);

        // En el primer guardado aún no hay versión anterior: creamos la copia de seguridad.
        if (!File.Exists(backupPath))
            File.Copy(path, backupPath, overwrite: true);
    }

    public IReadOnlyList<ChatMessage> LoadMessages(string projectId, string sessionId)
    {
        var path = JournalPath(projectId, sessionId);
        return InspectJournal(path).Messages;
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

    public void DeleteMessageJournal(string projectId, string sessionId)
    {
        var path = JournalPath(projectId, sessionId);
        if (File.Exists(path))
            File.Delete(path);

        var corruptBackup = path + ".corrupt.bak";
        if (File.Exists(corruptBackup))
            File.Delete(corruptBackup);
    }

    /// <summary>
    /// Inspecciona la caché, la copia de seguridad y los journals del proyecto.
    /// Repara la caché desde la copia válida o desde los journals, quita líneas dañadas
    /// (guardando antes una copia .corrupt.bak) y marca las sesiones afectadas sin bloquear el resto.
    /// </summary>
    public SessionRecoveryReport RepairProject(string projectId)
    {
        var report = new SessionRecoveryReport { ProjectId = projectId };

        var mainPath = CachePath(projectId);
        var backupPath = BackupPath(projectId);
        var mainExists = File.Exists(mainPath);
        var backupExists = File.Exists(backupPath);
        var main = TryLoadFile(mainPath);
        var backup = TryLoadFile(backupPath);

        report.CacheWasCorrupt = mainExists && main is null;
        if (report.CacheWasCorrupt)
            report.Notes.Add("La caché principal estaba dañada.");

        if (main is null && backup is not null)
        {
            report.BackupUsed = true;
            report.Notes.Add("Se usó la copia de seguridad de la caché.");
        }

        var cache = main ?? backup;
        if (cache is null)
        {
            if (mainExists || backupExists)
                report.Notes.Add("La caché y la copia de seguridad estaban dañadas; se reconstruyó desde los journals.");
            cache = new SessionCacheFile { ProjectId = projectId };
        }

        if (string.IsNullOrWhiteSpace(cache.ProjectId))
        {
            cache.ProjectId = projectId;
            report.WasRepaired = true;
        }

        var beforeSessions = cache.Sessions.Count;
        cache.Sessions.RemoveAll(s => string.IsNullOrWhiteSpace(s.Id));
        if (cache.Sessions.Count != beforeSessions)
            report.WasRepaired = true;

        cache.Sessions ??= [];

        // 1) Revisar cada journal: limpiar líneas corruptas y reconstruir sesiones huérfanas.
        var journalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var journalDir = Path.Combine(ProjectDirectory(projectId), "journal");
        if (Directory.Exists(journalDir))
        {
            foreach (var file in Directory.EnumerateFiles(journalDir, "*.jsonl").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var sessionId = Path.GetFileNameWithoutExtension(file);
                var inspected = InspectJournal(file);
                journalIds.Add(sessionId);

                if (inspected.InvalidLines > 0)
                {
                    try
                    {
                        var corruptBackup = file + ".corrupt.bak";
                        if (!File.Exists(corruptBackup))
                            File.Copy(file, corruptBackup, overwrite: true);

                        var temp = file + ".tmp";
                        File.WriteAllText(temp, string.Join("\n", inspected.ValidLines) + (inspected.ValidLines.Count > 0 ? "\n" : ""), Encoding.UTF8);
                        File.Move(temp, file, overwrite: true);
                    }
                    catch
                    {
                        // Si no se puede reescribir el journal, la lectura tolerante sigue funcionando.
                    }

                    report.RemovedJournalLines += inspected.InvalidLines;
                    report.WasRepaired = true;
                    AddDistinct(report.CorruptedSessionIds, sessionId);
                }

                var cached = cache.Sessions.FirstOrDefault(s =>
                    string.Equals(Sanitize(s.Id), Sanitize(sessionId), StringComparison.OrdinalIgnoreCase));

                if (cached is null)
                {
                    if (inspected.Messages.Count == 0 && inspected.InvalidLines == 0)
                        continue;

                    var now = DateTimeOffset.Now;
                    var first = inspected.Messages.FirstOrDefault();
                    var last = inspected.Messages.LastOrDefault();
                    var title = BuildRecoveredTitle(inspected.Messages);
                    var count = inspected.Messages.Count;
                    var checkpoint = SessionCompactor.BuildCheckpoint(null, inspected.Messages);

                    cached = new CachedSession
                    {
                        Id = sessionId,
                        Title = title,
                        Mode = AgentModeKind.Development,
                        UpdatedLabel = "recuperada",
                        Summary = count == 1 ? "1 mensaje" : $"{count} mensajes",
                        MessageCount = count,
                        CreatedAt = first?.CreatedAt ?? now,
                        UpdatedAt = last?.CreatedAt ?? now,
                        JournalFile = $"journal/{sessionId}.jsonl",
                        Checkpoint = checkpoint,
                        IsCorrupted = true,
                        RecoveryNote = "Sesión reconstruida desde el journal de mensajes."
                    };
                    cache.Sessions.Add(cached);
                    AddDistinct(report.RecoveredSessionIds, sessionId);
                    AddDistinct(report.CorruptedSessionIds, sessionId);
                    report.WasRepaired = true;
                    continue;
                }

                var metaChanged = false;
                if (cached.MessageCount != inspected.Messages.Count)
                {
                    cached.MessageCount = inspected.Messages.Count;
                    metaChanged = true;
                }

                if (inspected.InvalidLines > 0)
                {
                    cached.IsCorrupted = true;
                    cached.RecoveryNote = $"Se quitaron {inspected.InvalidLines} línea(s) dañadas del journal.";
                    metaChanged = true;
                }
                else if (cached.IsCorrupted && cached.RecoveryNote.StartsWith("Se quitaron", StringComparison.Ordinal))
                {
                    // El journal ya está limpio en un arranque posterior.
                    cached.IsCorrupted = false;
                    cached.RecoveryNote = "";
                    metaChanged = true;
                }

                if (cached.Checkpoint is not null && !SessionCompactor.IsValid(cached.Checkpoint))
                {
                    cached.Checkpoint = SessionCompactor.BuildCheckpoint(null, inspected.Messages);
                    cached.IsCorrupted = true;
                    cached.RecoveryNote = string.IsNullOrWhiteSpace(cached.RecoveryNote)
                        ? "El resumen de la sesión era inválido; se reconstruyó desde el journal."
                        : cached.RecoveryNote;
                    AddDistinct(report.CorruptedSessionIds, sessionId);
                    metaChanged = true;
                }

                if (metaChanged)
                {
                    report.WasRepaired = true;
                    if (cached.IsCorrupted)
                        AddDistinct(report.CorruptedSessionIds, sessionId);
                }
            }
        }

        // 2) Sesiones cuyo journal se perdió: se marcan dañadas, sin borrar la sesión.
        foreach (var cached in cache.Sessions)
        {
            var journalId = Sanitize(cached.Id);
            if (journalIds.Contains(cached.Id) || journalIds.Contains(journalId))
                continue;

            var path = Path.Combine(journalDir, journalId + ".jsonl");
            if (File.Exists(path) || cached.MessageCount <= 0)
                continue;

            if (!cached.IsCorrupted)
            {
                cached.IsCorrupted = true;
                cached.RecoveryNote = "No se encontró el journal de mensajes; quedan los metadatos de la sesión.";
                AddDistinct(report.CorruptedSessionIds, cached.Id);
                report.WasRepaired = true;
            }
        }

        // 3) Guardar solo si hubo cambios reales o la caché principal no es válida.
        var needsSave = report.WasRepaired || report.CacheWasCorrupt || report.BackupUsed ||
                        (main is null && cache.Sessions.Count > 0);
        if (needsSave)
        {
            try
            {
                SaveProject(cache);
                report.WasRepaired = true;
            }
            catch
            {
                report.Notes.Add("No se pudo guardar la caché reparada; los journals siguen disponibles.");
            }
        }

        // La caché en memoria solo se devuelve si se pudo reparar; el llamador puede recargar LoadProject.
        return report;
    }

    private static string BuildRecoveredTitle(IReadOnlyList<ChatMessage> messages)
    {
        var user = messages.FirstOrDefault(m => m.Role == ChatMessageRole.User && !string.IsNullOrWhiteSpace(m.Text));
        if (user is null)
            return "Sesión recuperada";

        var text = (user.Text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length == 0)
            return "Sesión recuperada";

        return text.Length <= 48 ? text : text[..47].TrimEnd() + "…";
    }

    private static void AddDistinct(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase))
            list.Add(value);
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

            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
                return null;

            var cache = JsonSerializer.Deserialize<SessionCacheFile>(text, JsonOptions);
            if (cache is not null)
                cache.Sessions ??= [];
            return cache;
        }
        catch
        {
            return null;
        }
    }

    private static JournalInspection InspectJournal(string path)
    {
        var result = new JournalInspection();
        if (!File.Exists(path))
            return result;

        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    var entry = JsonSerializer.Deserialize<JournalEntry>(line, JournalJsonOptions);
                    if (entry is null)
                    {
                        result.InvalidLines++;
                        continue;
                    }

                    result.Messages.Add(new ChatMessage
                    {
                        Role = entry.Role,
                        Text = entry.Text,
                        CreatedAt = entry.CreatedAt,
                        ToolCalls = entry.ToolCalls ?? []
                    });
                    result.ValidLines.Add(line);
                }
                catch
                {
                    // Línea corrupta/truncada: se cuenta y se omite.
                    result.InvalidLines++;
                }
            }
        }
        catch
        {
            result.InvalidLines++;
        }

        return result;
    }

    private sealed class JournalInspection
    {
        public List<ChatMessage> Messages { get; } = [];
        public List<string> ValidLines { get; } = [];
        public int InvalidLines { get; set; }
    }
}
