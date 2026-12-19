using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Emily.Models;
using Emily.Services.Processes;
using Emily.Services.Projects;
using Emily.Services.Storage;

namespace Emily.Services.Verification;

/// <summary>
/// Detecta y ejecuta verificaciones reales del proyecto (Pint, PHPStan, artisan test,
/// scripts y auditoría de npm/Bun y tareas de Deno). Los resultados se guardan en la caché de estado del proyecto.
/// </summary>
public sealed class VerificationService : IVerificationService
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan AuditTimeout = TimeSpan.FromSeconds(45);
    private static readonly string[] JavaScriptCheckScripts = ["lint", "typecheck", "build"];

    private sealed record CheckDefinition(
        string Name,
        string? StaticResult = null,
        string? FileName = null,
        string[]? Arguments = null,
        TimeSpan? Timeout = null)
    {
        public bool IsRunnable => !string.IsNullOrWhiteSpace(FileName);
    }

    private readonly IProjectStateStore _stateStore;

    public VerificationService(IProjectStateStore? stateStore = null)
    {
        _stateStore = stateStore ?? new JsonProjectStateStore();
    }

    public IReadOnlyList<VerificationCheck> GetChecks(Project project)
    {
        var definitions = DetectDefinitions(project);
        var cached = _stateStore.Load(project.Id).Verifications;
        if (definitions.Count == 0)
            return cached.ToList();

        var checks = new List<VerificationCheck>(definitions.Count);
        foreach (var definition in definitions)
        {
            if (!definition.IsRunnable)
            {
                // Las detecciones estáticas se recalculan siempre para no quedarse
                // con un «no disponible» viejo cuando el entorno cambia.
                checks.Add(new VerificationCheck(definition.Name, definition.StaticResult ?? "no disponible", true, false));
                continue;
            }

            var previous = cached.FirstOrDefault(c =>
                string.Equals(c.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
            checks.Add(previous ?? new VerificationCheck(definition.Name, "pendiente", false, true));
        }

        if (!SameChecks(cached, checks))
            _stateStore.Update(project.Id, state => state.Verifications = checks.ToList());

        return checks;
    }

    private static bool SameChecks(IReadOnlyList<VerificationCheck> a, IReadOnlyList<VerificationCheck> b)
    {
        if (a.Count != b.Count)
            return false;

        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal) ||
                !string.Equals(a[i].Result, b[i].Result, StringComparison.Ordinal) ||
                a[i].HasWarning != b[i].HasWarning ||
                a[i].IsPending != b[i].IsPending)
            {
                return false;
            }
        }

        return true;
    }

    public async Task<IReadOnlyList<VerificationCheck>> RunAsync(
        Project project,
        string? filter = null,
        CancellationToken cancellationToken = default)
    {
        var definitions = DetectDefinitions(project);
        var selected = string.IsNullOrWhiteSpace(filter)
            ? definitions
            : definitions.Where(d => d.Name.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

        if (selected.Count == 0)
            return GetChecks(project);

        var existing = GetChecks(project).ToList();
        var results = new List<VerificationCheck>();

        foreach (var definition in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await RunDefinitionAsync(project, definition, cancellationToken).ConfigureAwait(false));
        }

        var merged = existing.ToList();
        foreach (var result in results)
        {
            var index = merged.FindIndex(c => string.Equals(c.Name, result.Name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                merged[index] = result;
            else
                merged.Add(result);
        }

        _stateStore.Update(project.Id, state => state.Verifications = merged.ToList());
        return merged;
    }

    public async Task<RefactorBaseline> CaptureBaselineAsync(
        Project project,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        var checks = await RunAsync(project, null, cancellationToken).ConfigureAwait(false);
        var baseline = new RefactorBaseline
        {
            SessionId = sessionId ?? "",
            CapturedAt = DateTimeOffset.Now,
            Checks = checks.Select(c => new VerificationCheck(c.Name, c.Result, c.HasWarning, c.IsPending)).ToList()
        };

        _stateStore.Update(project.Id, state => state.RefactorBaseline = baseline);
        return baseline;
    }

    public RefactorBaseline? GetBaseline(Project project) => _stateStore.Load(project.Id).RefactorBaseline;

    public BaselineComparison? CompareWithBaseline(Project project)
    {
        var state = _stateStore.Load(project.Id);
        var baseline = state.RefactorBaseline;
        if (baseline is null || baseline.Checks.Count == 0)
            return null;

        var current = state.Verifications;
        var regressions = new List<string>();
        var improvements = new List<string>();
        var stillFailing = new List<string>();

        foreach (var before in baseline.Checks)
        {
            var now = current.FirstOrDefault(c =>
                string.Equals(c.Name, before.Name, StringComparison.OrdinalIgnoreCase));
            if (now is null || now.IsPending)
                continue;

            var wasPassing = IsPassing(before);
            var isPassing = IsPassing(now);
            if (wasPassing && !isPassing)
                regressions.Add($"{before.Name}: «{before.Result}» → «{now.Result}»");
            else if (!wasPassing && isPassing)
                improvements.Add($"{before.Name}: «{before.Result}» → «{now.Result}»");
            else if (!wasPassing && !isPassing && !string.Equals(before.Result, now.Result, StringComparison.Ordinal))
                stillFailing.Add($"{before.Name}: «{now.Result}»");
        }

        return new BaselineComparison(baseline.CapturedAt, regressions, improvements, stillFailing);
    }

    public void ClearBaseline(Project project)
    {
        _stateStore.Update(project.Id, state => state.RefactorBaseline = null);
    }

    private static bool IsPassing(VerificationCheck check) =>
        !check.HasWarning && !check.IsPending &&
        check.Result.StartsWith("✓", StringComparison.Ordinal);

    private static List<CheckDefinition> DetectDefinitions(Project project)
    {
        var definitions = new List<CheckDefinition>();
        var root = Platform.PathResolver.ResolveProjectPath(project.Path);

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            definitions.Add(new CheckDefinition("Proyecto local", "carpeta no disponible"));
            return definitions;
        }

        var hasComposer = File.Exists(Path.Combine(root, "composer.json"));
        var hasArtisan = File.Exists(Path.Combine(root, "artisan"));
        var hasPhp = ProcessRunner.CommandExists("php");

        if (hasComposer || hasArtisan)
        {
            if (!hasPhp)
            {
                definitions.Add(new CheckDefinition("PHP", "php no disponible"));
            }
            else
            {
                var phpChecks = 0;

                if (File.Exists(Path.Combine(root, "vendor", "bin", "pint")))
                {
                    definitions.Add(new CheckDefinition(
                        "Laravel Pint",
                        FileName: "php",
                        Arguments: ["vendor/bin/pint", "--test"],
                        Timeout: DefaultTimeout));
                    phpChecks++;
                }

                if (File.Exists(Path.Combine(root, "vendor", "bin", "phpstan")))
                {
                    definitions.Add(new CheckDefinition(
                        "PHPStan",
                        FileName: "php",
                        Arguments: ["vendor/bin/phpstan", "analyse", "--no-progress"],
                        Timeout: DefaultTimeout));
                    phpChecks++;
                }

                if (hasArtisan)
                {
                    definitions.Add(new CheckDefinition(
                        "Tests · artisan test",
                        FileName: "php",
                        Arguments: ["artisan", "test"],
                        Timeout: DefaultTimeout));
                    phpChecks++;
                }

                if (phpChecks == 0)
                {
                    definitions.Add(new CheckDefinition(
                        "PHP",
                        "sin verificaciones instaladas (vendor/bin/pint, phpstan o artisan)"));
                }
            }

            if (hasComposer && ProcessRunner.CommandExists("composer"))
            {
                definitions.Add(new CheckDefinition(
                    "Composer audit",
                    FileName: "composer",
                    Arguments: ["audit", "--format=plain", "--no-interaction"],
                    Timeout: AuditTimeout));
            }
        }

        var jsToolchain = JavaScriptToolchainDetector.Detect(root);
        if (jsToolchain is not null)
        {
            if (!jsToolchain.IsInstalled)
            {
                definitions.Add(new CheckDefinition(
                    jsToolchain.RuntimeLabel,
                    $"{jsToolchain.Executable} no disponible"));
            }
            else if (jsToolchain.Manager == JavaScriptPackageManager.Deno)
            {
                var tasks = ReadDenoTasks(root);
                var addedTask = false;
                foreach (var script in JavaScriptCheckScripts)
                {
                    if (!tasks.Contains(script))
                        continue;
                    definitions.Add(new CheckDefinition(
                        $"deno task {script}",
                        FileName: "deno",
                        Arguments: ["task", script],
                        Timeout: DefaultTimeout));
                    addedTask = true;
                }
                if (!addedTask)
                {
                    definitions.Add(new CheckDefinition(
                        "Deno",
                        "sin tareas lint, typecheck o build en deno.json"));
                }
            }
            else
            {
                var packageJsonPath = Path.Combine(root, "package.json");
                var scripts = File.Exists(packageJsonPath)
                    ? ReadPackageScripts(packageJsonPath)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var executable = jsToolchain.Executable;

                foreach (var script in JavaScriptCheckScripts)
                {
                    if (!scripts.Contains(script))
                        continue;
                    definitions.Add(new CheckDefinition(
                        $"{executable} run {script}",
                        FileName: executable,
                        Arguments: ["run", script],
                        Timeout: DefaultTimeout));
                }

                definitions.Add(jsToolchain.Manager == JavaScriptPackageManager.Bun
                    ? new CheckDefinition("bun audit", FileName: executable, Arguments: ["audit"], Timeout: AuditTimeout)
                    : new CheckDefinition("npm audit", FileName: executable, Arguments: ["audit", "--audit-level=high"], Timeout: AuditTimeout));
            }
        }

        return definitions;
    }

    private static HashSet<string> ReadDenoTasks(string root)
    {
        var tasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(root, "deno.json");
        if (!File.Exists(path))
            path = Path.Combine(root, "deno.jsonc");
        if (!File.Exists(path))
            return tasks;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("tasks", out var tasksElement) &&
                tasksElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in tasksElement.EnumerateObject())
                    tasks.Add(property.Name);
            }
        }
        catch
        {
            // deno.json corrupto: no se detectan tareas.
        }

        return tasks;
    }

    private static HashSet<string> ReadPackageScripts(string packageJsonPath)
    {
        var scripts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (doc.RootElement.TryGetProperty("scripts", out var scriptsElement) &&
                scriptsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in scriptsElement.EnumerateObject())
                    scripts.Add(property.Name);
            }
        }
        catch
        {
            // package.json corrupto: no se detectan scripts.
        }

        return scripts;
    }

    private static async Task<VerificationCheck> RunDefinitionAsync(
        Project project,
        CheckDefinition definition,
        CancellationToken cancellationToken)
    {
        if (!definition.IsRunnable)
            return new VerificationCheck(definition.Name, definition.StaticResult ?? "no disponible", true, false);

        var root = Platform.PathResolver.ResolveProjectPath(project.Path);
        var result = await ProcessRunner.RunAsync(
            definition.FileName!,
            definition.Arguments ?? [],
            root,
            definition.Timeout ?? DefaultTimeout,
            cancellationToken).ConfigureAwait(false);

        if (result.TimedOut)
            return new VerificationCheck(definition.Name, "! tiempo agotado", true, false);

        if (result.Success)
        {
            var summary = LastMeaningfulLine(result.CombinedOutput);
            if (summary.Length == 0)
                summary = "correcto";
            return new VerificationCheck(definition.Name, "✓ " + Truncate(summary, 90), false, false);
        }

        var failure = LastMeaningfulLine(result.CombinedOutput);
        if (failure.Length == 0)
            failure = result.ExitCode >= 0 ? $"código de salida {result.ExitCode}" : "no se pudo ejecutar";
        return new VerificationCheck(definition.Name, "✗ " + Truncate(failure, 90), true, false);
    }

    private static string LastMeaningfulLine(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return "";

        var lines = output
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (lines[i].Length > 0)
                return lines[i];
        }

        return "";
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)].TrimEnd() + "…";
}
