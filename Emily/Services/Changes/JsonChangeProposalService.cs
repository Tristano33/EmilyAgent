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
/// Gestiona propuestas de cambio por proyecto en &lt;config&gt;/projects/&lt;id&gt;/changes.json,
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

    public string ChangesFilePath(string projectId) =>
        Path.Combine(ProjectDirectory(projectId), "changes.json");

    public string BackupsDirectory(string projectId) =>
        Path.Combine(ProjectDirectory(projectId), "backups");

    public ChangeProposal Propose(
        string projectId,
        string projectPath,
        string filePath,
        string proposedContent,
        string? note = null)
    {
        var proposals = ProposeBatch(
            projectId,
            projectPath,
            [new ChangeProposalDraft(filePath, proposedContent ?? "", note)]);
        return proposals[0];
    }

    public IReadOnlyList<ChangeProposal> ProposeBatch(
        string projectId,
        string projectPath,
        IReadOnlyList<ChangeProposalDraft> files,
        string? groupTitle = null)
    {
        lock (_sync)
        {
            if (files is null || files.Count == 0)
                throw new InvalidOperationException("No hay archivos que proponer.");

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

                var proposedContent = draft.Content ?? "";
                var existedBefore = File.Exists(fullPath);
                var originalContent = existedBefore ? File.ReadAllText(fullPath) : "";

                if (existedBefore && string.Equals(originalContent, proposedContent, StringComparison.Ordinal))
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
                    FilePath = relativePath,
                    Note = (draft.Note ?? "").Trim(),
                    GroupId = groupId,
                    GroupTitle = title,
                    Status = ChangeProposalStatus.Pending,
                    ExistedBefore = existedBefore,
                    OriginalContent = originalContent,
                    ProposedContent = proposedContent,
                    OriginalHash = existedBefore ? ComputeHash(originalContent) : "",
                    AddedLines = diff.Added,
                    RemovedLines = diff.Removed,
                    CreatedAt = DateTimeOffset.Now
                });
            }

            var proposals = LoadUnsafe(projectId);
            proposals.InsertRange(0, built);
            SaveUnsafe(projectId, proposals);
            return built;
        }
    }

    public IReadOnlyList<ChangeProposal> GetProposals(string projectId)
    {
        lock (_sync)
        {
            return LoadUnsafe(projectId);
        }
    }

    public ChangeProposal Apply(string projectId, string projectPath, string proposalId)
    {
        lock (_sync)
        {
            var proposals = LoadUnsafe(projectId);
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
                var backupsDirectory = BackupsDirectory(projectId);
                Directory.CreateDirectory(backupsDirectory);
                backupFileName = $"{Sanitize(proposal.Id)}_{Path.GetFileName(fullPath)}.bak";
                File.WriteAllText(Path.Combine(backupsDirectory, backupFileName), proposal.OriginalContent, Utf8NoBom);
            }

            WriteAtomic(fullPath, proposal.ProposedContent);

            proposal.Status = ChangeProposalStatus.Applied;
            proposal.AppliedAt = DateTimeOffset.Now;
            proposal.BackupFile = backupFileName;
            SaveUnsafe(projectId, proposals);
            return proposal;
        }
    }

    public ChangeProposal Discard(string projectId, string proposalId)
    {
        lock (_sync)
        {
            var proposals = LoadUnsafe(projectId);
            var proposal = Find(proposals, proposalId);
            if (proposal.Status != ChangeProposalStatus.Pending)
                throw new InvalidOperationException("Solo se pueden descartar cambios pendientes.");

            proposal.Status = ChangeProposalStatus.Discarded;
            SaveUnsafe(projectId, proposals);
            return proposal;
        }
    }

    public ChangeProposal Revert(string projectId, string projectPath, string proposalId)
    {
        lock (_sync)
        {
            var proposals = LoadUnsafe(projectId);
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
            else if (proposal.ExistedBefore)
            {
                throw new InvalidOperationException("El archivo aplicado ya no existe; no se puede revertir automáticamente.");
            }

            if (proposal.ExistedBefore)
            {
                var restoreContent = proposal.OriginalContent;
                if (!string.IsNullOrWhiteSpace(proposal.BackupFile))
                {
                    var backupPath = Path.Combine(BackupsDirectory(projectId), proposal.BackupFile);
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
            SaveUnsafe(projectId, proposals);
            return proposal;
        }
    }

    public string BuildDiff(ChangeProposal proposal) =>
        LineDiff.ToUnifiedText(
            proposal.FilePath,
            proposal.ExistedBefore ? proposal.OriginalContent : "",
            proposal.ProposedContent,
            proposal.ExistedBefore);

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

    private List<ChangeProposal> LoadUnsafe(string projectId)
    {
        var path = ChangesFilePath(projectId);
        var loaded = TryLoadFile(path) ?? TryLoadFile(BackupPath(projectId));
        return loaded ?? [];
    }

    private void SaveUnsafe(string projectId, List<ChangeProposal> proposals)
    {
        var path = ChangesFilePath(projectId);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(proposals, JsonOptions), Utf8NoBom);

        var backupPath = BackupPath(projectId);
        if (File.Exists(path))
            File.Copy(path, backupPath, overwrite: true);

        File.Move(tempPath, path, overwrite: true);

        if (!File.Exists(backupPath))
            File.Copy(path, backupPath, overwrite: true);
    }

    private string BackupPath(string projectId) =>
        Path.Combine(ProjectDirectory(projectId), "changes.bak.json");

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

    private static string Sanitize(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
}
