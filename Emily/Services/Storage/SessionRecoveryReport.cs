using System.Collections.Generic;
using System.Linq;

namespace Emily.Services.Storage;

/// <summary>Resultado de inspeccionar y reparar la caché y los journals de un proyecto.</summary>
public sealed class SessionRecoveryReport
{
    public string ProjectId { get; set; } = "";
    public bool WasRepaired { get; set; }
    public bool CacheWasCorrupt { get; set; }
    public bool BackupUsed { get; set; }
    public int RemovedJournalLines { get; set; }
    public List<string> RecoveredSessionIds { get; set; } = [];
    public List<string> CorruptedSessionIds { get; set; } = [];
    public List<string> Notes { get; set; } = [];

    public bool HasIssues =>
        WasRepaired || CacheWasCorrupt || BackupUsed || RemovedJournalLines > 0 ||
        RecoveredSessionIds.Count > 0 || CorruptedSessionIds.Count > 0 || Notes.Count > 0;

    public string Summary
    {
        get
        {
            if (!HasIssues)
                return "Las sesiones están sanas.";

            var parts = new List<string>();
            if (RecoveredSessionIds.Count > 0)
                parts.Add($"{RecoveredSessionIds.Count} sesión(es) reconstruida(s) desde journal");
            if (CorruptedSessionIds.Count > 0)
                parts.Add($"{CorruptedSessionIds.Count} sesión(es) con daño detectado");
            if (RemovedJournalLines > 0)
                parts.Add($"{RemovedJournalLines} línea(s) dañada(s) eliminada(s)");
            if (BackupUsed)
                parts.Add("se usó la copia de seguridad");
            if (parts.Count == 0 && WasRepaired)
                parts.Add("caché reparada");
            return parts.Count == 0 ? string.Join(" · ", Notes) : string.Join(" · ", parts);
        }
    }
}
