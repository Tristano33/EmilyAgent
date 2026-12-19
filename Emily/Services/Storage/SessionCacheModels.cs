using System;
using System.Collections.Generic;
using Emily.Models;

namespace Emily.Services.Storage;

public sealed class SessionCacheFile
{
    public int SchemaVersion { get; set; } = 1;
    public string ProjectId { get; set; } = "";
    public string ProjectPath { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public string? ActiveSessionId { get; set; }
    public List<CachedSession> Sessions { get; set; } = [];
}

public sealed class CachedSession
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public AgentModeKind Mode { get; set; } = AgentModeKind.Development;
    public string UpdatedLabel { get; set; } = "ahora";
    public string Summary { get; set; } = "";
    public int MessageCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public string JournalFile { get; set; } = "";
    public bool IsCorrupted { get; set; }
    public string RecoveryNote { get; set; } = "";
    public List<SessionAttachment> Attachments { get; set; } = [];
    public SessionCheckpoint? Checkpoint { get; set; }
}

/// <summary>
/// Resumen incremental de los turnos ya compactados de una sesión.
/// El contexto activo = este checkpoint + los mensajes del journal posteriores a LastMessageOffset.
/// </summary>
public sealed class SessionCheckpoint
{
    public int Turn { get; set; }
    public string Summary { get; set; } = "";
    public List<string> Decisions { get; set; } = [];
    public List<string> TouchedFiles { get; set; } = [];
    public List<string> PendingTasks { get; set; } = [];
    public int LastMessageOffset { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed class JournalEntry
{
    public ChatMessageRole Role { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public List<ToolExchange> ToolCalls { get; set; } = [];
}
