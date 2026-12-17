using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Emily.Models;
using Emily.Services.Platform;

namespace Emily.Services.Changes;

/// <summary>
/// Gestiona propuestas de cambio con caché independiente por sesión en
/// &lt;config&gt;/projects/&lt;id&gt;/sessions/&lt;sessionId&gt;/changes.json,
/// con copias de seguridad en backups/ y aplicación/reversión atómicas.
/// </summary>
public sealed class JsonChangeProposalService : IChangeProposalService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _projectsRoot;
    private readonly object _sync = new();

    public JsonChangeProposalService(string? baseDirectory = null)
    {
        var root = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Emily");
        _projectsRoot = Path.Combine(root, "projects");
    }

    public string ChangesFilePath(string projectId, string? sessionId = null) =>
        Path.Combine(SessionDirectory(projectId, sessionId), "changes.json");

    public string BackupsDirectory(string projectId, string? sessionId = null) =>
        Path.Combine(SessionDirectory(projectId, sessionId), "backups");

    public ChangeProposal Propose(
        string projectId,
        string projectPath,
        string filePath,
        string proposedContent,
        string? note = null,
        string? sessionId = null)
    {
        var proposals = ProposeBatch(
            projectId,
            projectPath,
            [new ChangeProposalDraft(filePath, proposedContent ?? "", note)],
            sessionId: sessionId);
        return proposals[0];
    }

    public IReadOnlyList<ChangeProposal> ProposeBatch(
        string projectId,
        string projectPath,
        IReadOnlyList<ChangeProposalDraft> files,
        string? groupTitle = null,
        string? sessionId = null)
    {
        lock (_sync)
        {
            if (files is null || files.Count == 0)
                throw new InvalidOperationException("No hay archivos que proponer.");

            var normalizedSessionId = (sessionId ?? "").Trim();

            var root = PathResolver.ResolveProjectPath(projectPath);
            if (!Directory.Exists(root))
                throw new InvalidOperationException($"La carpeta del proyecto no existe: {projectPath}");

            var isBatch = files.Count > 1;
            var groupId = isBatch ? "grp_" + Guid.NewGuid().ToString("N")[..8] : "";
            var title = isBatch ? (groupTitle ?? "").Trim() : "";
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var built = new List<ChangeProposal>(files.Count);

            foreach (var draft in files)
            {
                var filePath = draft.FilePath ?? "";
                if (!PathResolver.TryResolveUnderRoot(root, filePath, out var fullPath))
                    throw new InvalidOperationException($"Ruta de archivo no válida dentro del proyecto: {filePath}");

                if (Directory.Exists(fullPath))
                    throw new InvalidOperationException("La ruta indicada es una carpeta, no un archivo.");

                if (!seenPaths.Add(fullPath))
                    throw new InvalidOperationException($"Archivo duplicado en la propuesta: {filePath}");

                var existedBefore = File.Exists(fullPath);
                var originalContent = existedBefore ? File.ReadAllText(fullPath) : "";
                var isDeletion = draft.IsDeletion;
                var proposedContent = isDeletion ? "" : draft.Content ?? "";

                if (isDeletion)
                {
                    if (!existedBefore)
                        throw new InvalidOperationException($"No se puede borrar un archivo que no existe: {filePath}");
                }
                else if (existedBefore && string.Equals(originalContent, proposedContent, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(isBatch
                        ? $"El contenido propuesto es idéntico al archivo actual: {filePath}"
                        : "El contenido propuesto es idéntico al archivo actual.");
                }

                var relativePath = PathResolver.ToRelative(root, fullPath);
                var diff = LineDiff.Compute(existedBefore ? originalContent : "", proposedContent);

                built.Add(new ChangeProposal
                {
                    Id = "chg_" + Guid.NewGuid().ToString("N")[..8],
                    ProjectId = projectId,
                    SessionId = normalizedSessionId,
                    FilePath = relativePath,
                    Note = (draft.Note ?? "").Trim(),
                    GroupId = groupId,
                    GroupTitle = title,
                    Status = ChangeProposalStatus.Pending,
                    ExistedBefore = existedBefore,
                    IsDeletion = isDeletion,
                    OriginalContent = originalContent,
                    ProposedContent = proposedContent,
                    OriginalHash = existedBefore ? ComputeHash(originalContent) : "",
                    AddedLines = diff.Added,
                    RemovedLines = diff.Removed,
                    CreatedAt = DateTimeOffset.Now
                });
            }

            var proposals = LoadUnsafe(projectId, normalizedSessionId);
            proposals.InsertRange(0, built);
            SaveUnsafe(projectId, normalizedSessionId, proposals);
            return built;
        }
    }

    public IReadOnlyList<ChangeProposal> GetProposals(string projectId, string? sessionId = null)
    {
        lock (_sync)
        {
            return LoadUnsafe(projectId, sessionId);
        }
    }

    public ChangeProposal Apply(string projectId, string projectPath, string proposalId, string? sessionId = null)
    {
        lock (_sync)
        {
            var effectiveSession = ResolveSessionForProposal(projectId, proposalId, sessionId);
            var proposals = LoadUnsafe(projectId, effectiveSession);
            var proposal = Find(proposals, proposalId);
            if (proposal.Status != ChangeProposalStatus.Pending)
                throw new InvalidOperationException("El cambio ya no está pendiente de aplicar.");

            var root = ResolveExistingProject(projectPath);
            if (!PathResolver.TryResolveUnderRoot(root, proposal.FilePath, out var fullPath))
                throw new InvalidOperationException($"Ruta de archivo no válida dentro del proyecto: {proposal.FilePath}");

            if (proposal.ExistedBefore)
            {
                if (!File.Exists(fullPath))
                    throw new InvalidOperationException("El archivo original ya no existe; descarta el cambio y vuelve a proponerlo.");

                var current = File.ReadAllText(fullPath);
                if (!string.Equals(ComputeHash(current), proposal.OriginalHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("El archivo cambió desde que se propuso el cambio. Descártalo y vuelve a proponerlo.");
            }
            else if (File.Exists(fullPath))
            {
                throw new InvalidOperationException("El archivo ya existe; el cambio era para crear un archivo nuevo.");
            }

            string? backupFileName = null;
            if (proposal.ExistedBefore)
            {
                var backupsDirectory = BackupsDirectory(projectId, effectiveSession);
                Directory.CreateDirectory(backupsDirectory);
                backupFileName = $"{Sanitize(proposal.Id)}_{Path.GetFileName(fullPath)}.bak";
                File.WriteAllText(Path.Combine(backupsDirectory, backupFileName), proposal.OriginalContent, Utf8NoBom);
            }

            if (proposal.IsDeletion)
                File.Delete(fullPath);
            else
                WriteAtomic(fullPath, proposal.ProposedContent);

            proposal.Status = ChangeProposalStatus.Applied;
            proposal.AppliedAt = DateTimeOffset.Now;
            proposal.BackupFile = backupFileName;
            SaveUnsafe(projectId, effectiveSession, proposals);
            return proposal;
        }
    }

    public ChangeProposal Discard(string projectId, string proposalId, string? sessionId = null)
    {
        lock (_sync)
        {
            var effectiveSession = ResolveSessionForProposal(projectId, proposalId, sessionId);
            var proposals = LoadUnsafe(projectId, effectiveSession);
            var proposal = Find(proposals, proposalId);
            if (proposal.Status != ChangeProposalStatus.Pending)
                throw new InvalidOperationException("Solo se pueden descartar cambios pendientes.");

            proposal.Status = ChangeProposalStatus.Discarded;
            SaveUnsafe(projectId, effectiveSession, proposals);
            return proposal;
        }
    }

    public ChangeProposal Revert(string projectId, string projectPath, string proposalId, string? sessionId = null)
    {
        lock (_sync)
        {
            var effectiveSession = ResolveSessionForProposal(projectId, proposalId, sessionId);
            var proposals = LoadUnsafe(projectId, effectiveSession);
            var proposal = Find(proposals, proposalId);
            if (proposal.Status != ChangeProposalStatus.Applied)
                throw new InvalidOperationException("Solo se pueden revertir cambios aplicados.");

            var root = ResolveExistingProject(projectPath);
            if (!PathResolver.TryResolveUnderRoot(root, proposal.FilePath, out var fullPath))
                throw new InvalidOperationException($"Ruta de archivo no válida dentro del proyecto: {proposal.FilePath}");

            if (File.Exists(fullPath))
            {
                var current = File.ReadAllText(fullPath);
                var proposedHash = ComputeHash(proposal.ProposedContent);
                if (!string.Equals(ComputeHash(current), proposedHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("El archivo cambió después de aplicar el cambio; no se revierte automáticamente.");
            }
            else if (proposal.ExistedBefore && !proposal.IsDeletion)
            {
                throw new InvalidOperationException("El archivo aplicado ya no existe; no se puede revertir automáticamente.");
            }

            if (proposal.ExistedBefore)
            {
                var restoreContent = proposal.OriginalContent;
                if (!string.IsNullOrWhiteSpace(proposal.BackupFile))
                {
                    var backupPath = Path.Combine(BackupsDirectory(projectId, effectiveSession), proposal.BackupFile);
                    if (File.Exists(backupPath))
                        restoreContent = File.ReadAllText(backupPath);
                }

                WriteAtomic(fullPath, restoreContent);
            }
            else if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            proposal.Status = ChangeProposalStatus.Reverted;
            SaveUnsafe(projectId, effectiveSession, proposals);
            return proposal;
        }
    }

    /// <summary>
    /// Migra las propuestas guardadas en el archivo antiguo del proyecto
    /// (&lt;project&gt;/changes.json) a la caché de su sesión.
    /// </summary>
    public void MigrateLegacy(string projectId, string? defaultSessionId)
    {
        lock (_sync)
        {
            var projectDir = ProjectDirectory(projectId);
            var legacyPath = Path.Combine(projectDir, "changes.json");
            if (!File.Exists(legacyPath))
                return;

            var legacy = TryLoadFile(legacyPath);
            if (legacy is null || legacy.Count == 0)
                return;

            var legacyBackups = Path.Combine(projectDir, "backups");
            var migrated = 0;
            var assigned = 0;

            foreach (var proposal in legacy)
            {
                if (string.IsNullOrWhiteSpace(proposal.SessionId))
                {
                    if (string.IsNullOrWhiteSpace(defaultSessionId))
                        continue;

                    proposal.SessionId = defaultSessionId.Trim();
                    assigned++;
                }

                var sid = proposal.SessionId.Trim();
                var sessionProposals = LoadUnsafe(projectId, sid);
                if (!sessionProposals.Any(p => string.Equals(p.Id, proposal.Id, StringComparison.Ordinal)))
                {
                    sessionProposals.Insert(0, proposal);
                    migrated++;
                }

                // Mover la copia de seguridad antigua a la carpeta de backups de la sesión.
                if (!string.IsNullOrWhiteSpace(proposal.BackupFile))
                {
                    var source = Path.Combine(legacyBackups, proposal.BackupFile);
                    if (File.Exists(source))
                    {
                        var destinationDir = BackupsDirectory(projectId, sid);
                        Directory.CreateDirectory(destinationDir);
                        var destination = Path.Combine(destinationDir, proposal.BackupFile);
                        if (!File.Exists(destination))
                            File.Copy(source, destination, overwrite: true);
                    }
                }

                SaveUnsafe(projectId, sid, sessionProposals);
            }

            if (legacy.Any(p => string.IsNullOrWhiteSpace(p.SessionId)))
                return;

            // Todas las propuestas antiguas ya viven en su sesión: se archiva el archivo legado.
            try
            {
                File.Move(legacyPath, legacyPath + ".migrated", overwrite: true);
                var legacyBackup = Path.Combine(projectDir, "changes.bak.json");
                if (File.Exists(legacyBackup))
                    File.Move(legacyBackup, legacyBackup + ".migrated", overwrite: true);
                if (Directory.Exists(legacyBackups))
                    Directory.Delete(legacyBackups, recursive: true);
            }
            catch
            {
                // Si archivar falla, las propuestas ya están copiadas en sus sesiones y el legado se ignorará.
            }

            _ = migrated;
            _ = assigned;
        }
    }

    public string BuildDiff(ChangeProposal proposal) =>
        LineDiff.ToUnifiedText(
            proposal.FilePath,
            proposal.ExistedBefore ? proposal.OriginalContent : "",
            proposal.ProposedContent,
            proposal.ExistedBefore);

    private string ResolveSessionForProposal(string projectId, string proposalId, string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
            return sessionId.Trim();

        // Compatibilidad: buscar en la caché antigua y, si no está, en las sesiones del proyecto.
        if (LoadUnsafe(projectId, null).Any(p => string.Equals(p.Id, proposalId, StringComparison.Ordinal)))
            return "";

        var sessionsDir = Path.Combine(ProjectDirectory(projectId), "sessions");
        if (Directory.Exists(sessionsDir))
        {
            foreach (var directory in Directory.EnumerateDirectories(sessionsDir))
            {
                var candidate = Path.GetFileName(directory);
                var path = Path.Combine(directory, "changes.json");
                if (!File.Exists(path))
                    continue;

                var list = TryLoadFile(path);
                if (list is not null && list.Any(p => string.Equals(p.Id, proposalId, StringComparison.Ordinal)))
                    return candidate;
            }
        }

        return "";
    }

    private static ChangeProposal Find(IReadOnlyList<ChangeProposal> proposals, string proposalId) =>
        proposals.FirstOrDefault(p => string.Equals(p.Id, proposalId, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"No existe el cambio '{proposalId}'.");

    private static string ResolveExistingProject(string projectPath)
    {
        var root = PathResolver.ResolveProjectPath(projectPath);
        if (!Directory.Exists(root))
            throw new InvalidOperationException($"La carpeta del proyecto no existe: {projectPath}");
        return root;
    }

    private List<ChangeProposal> LoadUnsafe(string projectId, string? sessionId)
    {
        var session = (sessionId ?? "").Trim();
        var loaded = TryLoadFile(ChangesFilePath(projectId, session))
            ?? TryLoadFile(BackupPath(projectId, session));
        return loaded ?? [];
    }

    private void SaveUnsafe(string projectId, string? sessionId, List<ChangeProposal> proposals)
    {
        var session = (sessionId ?? "").Trim();
        var path = ChangesFilePath(projectId, session);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(proposals, JsonOptions), Utf8NoBom);

        var backupPath = BackupPath(projectId, session);
        if (File.Exists(path))
            File.Copy(path, backupPath, overwrite: true);

        File.Move(tempPath, path, overwrite: true);

        if (!File.Exists(backupPath))
            File.Copy(path, backupPath, overwrite: true);
    }

    private string BackupPath(string projectId, string? sessionId) =>
        Path.Combine(SessionDirectory(projectId, sessionId), "changes.bak.json");

    private List<ChangeProposal>? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            return JsonSerializer.Deserialize<List<ChangeProposal>>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAtomic(string fullPath, string content)
    {
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = fullPath + ".emily.tmp";
        File.WriteAllText(tempPath, content, Utf8NoBom);
        File.Move(tempPath, fullPath, overwrite: true);
    }

    private static string ComputeHash(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private string ProjectDirectory(string projectId) =>
        Path.Combine(_projectsRoot, Sanitize(projectId));

    private string SessionDirectory(string projectId, string? sessionId)
    {
        var session = (sessionId ?? "").Trim();
        return session.Length == 0
            ? ProjectDirectory(projectId)
            : Path.Combine(ProjectDirectory(projectId), "sessions", Sanitize(session));
    }

    private static string Sanitize(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
}
