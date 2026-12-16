using System.Collections.Generic;
using System.Threading;
using Emily.Models;

namespace Emily.Services.Security;

public sealed record SecurityScanSnapshot(bool HasScanned, IReadOnlyList<SecurityFinding> Findings);

public interface ISecurityScanner
{
    IReadOnlyList<SecurityFinding> Scan(Project project, CancellationToken cancellationToken = default);
    SecurityScanSnapshot GetCached(string projectId);
}
