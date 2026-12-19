using System.Collections.Generic;
using System.Threading;
using Emily.Models;

namespace Emily.Services.Security;

public sealed record SecurityScanSnapshot(bool HasScanned, IReadOnlyList<SecurityFinding> Findings);

public interface ISecurityScanner
{
    IReadOnlyList<SecurityFinding> Scan(Project project, CancellationToken cancellationToken = default);
    /// <summary>Re-escanea solo las rutas indicadas y actualiza sus hallazgos en caché.</summary>
    IReadOnlyList<SecurityFinding> ScanFiles(Project project, IEnumerable<string> relativePaths, CancellationToken cancellationToken = default);
    SecurityScanSnapshot GetCached(string projectId);
    SecurityDashboardReport? GetPublishedReport(string projectId);
    SecurityDashboardReport PublishReport(
        string projectId,
        string title,
        string summary,
        IReadOnlyList<SecurityReportVulnerability> vulnerabilities);
    void SavePublishedReport(string projectId, SecurityDashboardReport report);
}
