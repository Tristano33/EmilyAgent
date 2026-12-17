using System;

namespace Emily.Models;

public enum ChangeProposalStatus
{
    Pending,
    Applied,
    Discarded,
    Reverted
}

/// <summary>Archivo que la IA quiere crear o modificar dentro de una propuesta de cambio.</summary>
public sealed record ChangeProposalDraft(string FilePath, string Content, string? Note = null, bool IsDeletion = false);

/// <summary>
/// Cambio propuesto por el agente sobre un archivo del proyecto. No se escribe en disco
/// hasta que el usuario lo aprueba desde el panel de cambios.
/// </summary>
public sealed class ChangeProposal
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string Note { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string GroupTitle { get; set; } = "";
    public ChangeProposalStatus Status { get; set; } = ChangeProposalStatus.Pending;
    public bool ExistedBefore { get; set; }
    public bool IsDeletion { get; set; }
    public string OriginalContent { get; set; } = "";
    public string ProposedContent { get; set; } = "";
    public string OriginalHash { get; set; } = "";
    public int AddedLines { get; set; }
    public int RemovedLines { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? AppliedAt { get; set; }
    public string? BackupFile { get; set; }
}
