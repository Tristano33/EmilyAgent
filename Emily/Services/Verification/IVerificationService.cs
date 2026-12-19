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

    /// <summary>Ejecuta todas las verificaciones y las guarda como línea base de Refactor.</summary>
    Task<RefactorBaseline> CaptureBaselineAsync(
        Project project,
        string? sessionId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Devuelve la línea base guardada del proyecto, o null si no existe.</summary>
    RefactorBaseline? GetBaseline(Project project);

    /// <summary>Compara los últimos resultados guardados con la línea base. Null si no hay línea base.</summary>
    BaselineComparison? CompareWithBaseline(Project project);

    /// <summary>Elimina la línea base guardada del proyecto.</summary>
    void ClearBaseline(Project project);
}
