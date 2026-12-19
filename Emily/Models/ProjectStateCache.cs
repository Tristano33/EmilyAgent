using System;
using System.Collections.Generic;

namespace Emily.Models;

/// <summary>
/// Estado persistido por proyecto en &lt;config&gt;/projects/&lt;id&gt;/state.cache.json.
/// Guarda la instantánea escaneada, la sesión activa y los últimos resultados de
/// verificaciones y análisis de seguridad para restaurarlos al reabrir la app.
/// </summary>
public sealed class ProjectStateCache
{
    public int SchemaVersion { get; set; } = 1;
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string ProjectPath { get; set; } = "";
    public List<string> Stack { get; set; } = [];
    public ProjectInfo Info { get; set; } = new("—", "—", "—", "—", "—");
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastOpenedAt { get; set; }
    public string? ActiveSessionId { get; set; }
    public string? ActiveInspectionTab { get; set; }
    public List<VerificationCheck> Verifications { get; set; } = [];
    public List<SecurityFinding> SecurityFindings { get; set; } = [];
    public bool HasSecurityScan { get; set; }
    public SecurityDashboardReport? SecurityReport { get; set; }
    public RefactorBaseline? RefactorBaseline { get; set; }
    public List<ProjectMemoryEntry> ProjectMemory { get; set; } = [];
    public Dictionary<string, long> SessionTokensUsed { get; set; } = new();
}
