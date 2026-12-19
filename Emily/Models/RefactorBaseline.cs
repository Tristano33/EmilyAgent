using System;
using System.Collections.Generic;
using System.Linq;

namespace Emily.Models;

/// <summary>Línea base de verificaciones capturada al empezar una sesión de Refactor.</summary>
public sealed class RefactorBaseline
{
    public string SessionId { get; set; } = "";
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.Now;
    public List<VerificationCheck> Checks { get; set; } = [];
}

/// <summary>Resultado de comparar las verificaciones actuales con la línea base.</summary>
public sealed record BaselineComparison(
    DateTimeOffset CapturedAt,
    IReadOnlyList<string> Regressions,
    IReadOnlyList<string> Improvements,
    IReadOnlyList<string> StillFailing)
{
    public bool HasRegressions => Regressions.Count > 0;

    public string Format(string prefix = "")
    {
        if (Regressions.Count == 0 && Improvements.Count == 0 && StillFailing.Count == 0)
            return $"{prefix}Sin cambios respecto a la línea base.";

        var lines = new List<string>();
        if (Regressions.Count > 0)
            lines.Add($"Regresiones respecto a la línea base ({Regressions.Count}): " + string.Join("; ", Regressions));
        if (Improvements.Count > 0)
            lines.Add($"Mejoras respecto a la línea base ({Improvements.Count}): " + string.Join("; ", Improvements));
        if (StillFailing.Count > 0)
            lines.Add($"Siguen fallando como en la línea base ({StillFailing.Count}): " + string.Join("; ", StillFailing));
        return prefix + string.Join("\n" + prefix, lines);
    }
}

/// <summary>Entrada de memoria compartida entre sesiones de un mismo proyecto.</summary>
public sealed class ProjectMemoryEntry
{
    public string Kind { get; set; } = "Nota";
    public string Text { get; set; } = "";
    public string? SessionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}
