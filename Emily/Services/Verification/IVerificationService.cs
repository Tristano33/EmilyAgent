using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Emily.Models;

namespace Emily.Services.Verification;

public interface IVerificationService
{
    /// <summary>Devuelve los últimos resultados cacheados o, si no hay, los checks detectados en estado pendiente.</summary>
    IReadOnlyList<VerificationCheck> GetChecks(Project project);

    /// <summary>Ejecuta las verificaciones detectadas (opcionalmente filtradas por nombre) y guarda el resultado.</summary>
    Task<IReadOnlyList<VerificationCheck>> RunAsync(
        Project project,
        string? filter = null,
        CancellationToken cancellationToken = default);
}
