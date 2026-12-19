using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Emily.Models;

/// <summary>
/// Informe de seguridad publicado por la IA para un proyecto.
/// Se guarda en state.cache.json y se muestra en la pestaña «Informe IA» del dashboard.
/// </summary>
public sealed class SecurityDashboardReport
{
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Source { get; set; } = "IA";
    public DateTimeOffset PublishedAt { get; set; } = DateTimeOffset.Now;
    public List<SecurityReportVulnerability> Vulnerabilities { get; set; } = [];
}

/// <summary>Vulnerabilidad incluida en el informe de seguridad de la IA.</summary>
public sealed record SecurityReportVulnerability(
    string Severity,
    string Title,
    string Location,
    string Description = "",
    string Evidence = "",
    string Remediation = "")
{
    /// <summary>Decisión del desarrollador: "Importante", "No importante" o vacío si aún no decidió.</summary>
    public string Importance { get; set; } = "";

    /// <summary>Comentario del desarrollador que se añade al prompt cuando pide arreglar la vulnerabilidad.</summary>
    public string DeveloperComment { get; set; } = "";

    [JsonIgnore]
    public string SeverityBackground => Severity switch
    {
        "ALTA" => "#B62B25",
        "MEDIA" => "#9A7418",
        _ => "#2F6FA8"
    };

    [JsonIgnore]
    public string CardBackground => Severity switch
    {
        "ALTA" => "#1E1416",
        "MEDIA" => "#1D1A12",
        _ => "#111A24"
    };

    [JsonIgnore]
    public string CardBorder => Severity switch
    {
        "ALTA" => "#4A2424",
        "MEDIA" => "#4A3D1D",
        _ => "#24405A"
    };

    [JsonIgnore]
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    [JsonIgnore]
    public bool HasEvidence => !string.IsNullOrWhiteSpace(Evidence);

    [JsonIgnore]
    public bool HasRemediation => !string.IsNullOrWhiteSpace(Remediation);
}
