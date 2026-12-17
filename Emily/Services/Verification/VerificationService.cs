using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Emily.Models;
using Emily.Services.Processes;
using Emily.Services.Storage;

namespace Emily.Services.Verification;

/// <summary>
/// Detecta y ejecuta verificaciones reales del proyecto (Pint, PHPStan, artisan test,
/// scripts npm y npm audit). Los resultados se guardan en la caché de estado del proyecto.
/// </summary>
public sealed class VerificationService : IVerificationService
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan AuditTimeout = TimeSpan.FromSeconds(45);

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
        var cached = _stateStore.Load(project.Id);
        if (cached.Verifications.Count > 0)
            return cached.Verifications.ToList();

        return DetectPending(project);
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

    private IReadOnlyList<VerificationCheck> DetectPending(Project project)
    {
        var definitions = DetectDefinitions(project);
        var checks = new List<VerificationCheck>();

        foreach (var definition in definitions)
        {
            if (definition.IsRunnable)
                checks.Add(new VerificationCheck(definition.Name, "pendiente", false, true));
            else
                checks.Add(new VerificationCheck(definition.Name, definition.StaticResult ?? "no disponible", true, false));
        }

        return checks;
    }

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

        var packageJsonPath = Path.Combine(root, "package.json");
        if (File.Exists(packageJsonPath))
        {
            var scripts = ReadPackageScripts(packageJsonPath);
            var hasNpm = ProcessRunner.CommandExists("npm");

            if (!hasNpm)
            {
                definitions.Add(new CheckDefinition("Node", "npm no disponible"));
            }
            else
            {
                var addedScript = false;

                if (scripts.Contains("lint"))
                {
                    definitions.Add(new CheckDefinition(
                        "npm run lint",
                        FileName: "npm",
                        Arguments: ["run", "lint"],
                        Timeout: DefaultTimeout));
                    addedScript = true;
                }

                if (scripts.Contains("typecheck"))
                {
                    definitions.Add(new CheckDefinition(
                        "npm run typecheck",
                        FileName: "npm",
                        Arguments: ["run", "typecheck"],
                        Timeout: DefaultTimeout));
                    addedScript = true;
                }

                if (scripts.Contains("build"))
                {
                    definitions.Add(new CheckDefinition(
                        "npm run build",
                        FileName: "npm",
                        Arguments: ["run", "build"],
                        Timeout: DefaultTimeout));
                    addedScript = true;
                }

                definitions.Add(new CheckDefinition(
                    "npm audit",
                    FileName: "npm",
                    Arguments: ["audit", "--audit-level=high"],
                    Timeout: AuditTimeout));

                if (!addedScript)
                {
                    // npm audit ya se añade siempre; no hace falta un aviso extra.
                }
            }
        }

        return definitions;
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
