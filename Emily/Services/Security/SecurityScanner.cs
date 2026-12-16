using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Emily.Models;
using Emily.Services.Storage;

namespace Emily.Services.Security;

/// <summary>
/// Escáner heurístico OWASP para proyectos Laravel/Inertia Vue/Livewire.
/// Los hallazgos se guardan en la caché de estado del proyecto.
/// </summary>
public sealed class SecurityScanner : ISecurityScanner
{
    private const int MaxFiles = 2000;
    private const int MaxFileBytes = 512_000;
    private const int MaxFindings = 100;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".idea", ".vscode", ".next", ".nuxt",
        "vendor", "node_modules", "storage", "dist", "build", "coverage"
    };

    private static readonly HashSet<string> ScannedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".php", ".vue", ".js", ".ts", ".jsx", ".tsx"
    };

    private sealed record Rule(
        string Id,
        string Severity,
        string Title,
        Regex Pattern,
        string[]? Extensions = null);

    private static readonly Rule[] Rules =
    [
        new(
            "sql-raw-interpolation",
            "ALTA",
            "SQL raw con interpolación de variables",
            new Regex(@"(?i)\b(?:DB::raw|whereRaw|selectRaw|orderByRaw|havingRaw|fromRaw)\s*\(\s*[""'][^""']*\$", RegexOptions.Compiled),
            [".php"]),
        new(
            "v-html",
            "ALTA",
            "XSS potencial por v-html",
            new Regex(@"(?i)\bv-html\s*=", RegexOptions.Compiled),
            [".vue", ".html", ".php"]),
        new(
            "blade-unescaped",
            "ALTA",
            "Salida sin escapar en Blade ({!! !!})",
            new Regex(@"\{!![\s\S]*?!!\}", RegexOptions.Compiled),
            [".php"]),
        new(
            "mass-assignment-guarded",
            "MEDIA",
            "Mass assignment: modelo con $guarded vacío",
            new Regex(@"(?i)\bprotected\s+\$guarded\s*=\s*\[\s*\]\s*;", RegexOptions.Compiled),
            [".php"]),
        new(
            "mass-assignment-fillable",
            "MEDIA",
            "Mass assignment: $fillable vacío",
            new Regex(@"(?i)\b(?:protected\s+)?\$fillable\s*=\s*\[\s*\]\s*;", RegexOptions.Compiled),
            [".php"]),
        new(
            "without-middleware",
            "MEDIA",
            "Middleware deshabilitado (withoutMiddleware)",
            new Regex(@"(?i)->withoutMiddleware\s*\(", RegexOptions.Compiled),
            [".php"]),
        new(
            "eval",
            "ALTA",
            "Uso de eval con posible datos dinámicos",
            new Regex(@"(?i)\beval\s*\(", RegexOptions.Compiled),
            [".php"]),
        new(
            "unserialize",
            "MEDIA",
            "Uso de unserialize con datos no confiables",
            new Regex(@"(?i)\bunserialize\s*\(", RegexOptions.Compiled),
            [".php"])
    ];

    private readonly IProjectStateStore _stateStore;

    public SecurityScanner(IProjectStateStore? stateStore = null)
    {
        _stateStore = stateStore ?? new JsonProjectStateStore();
    }

    public IReadOnlyList<SecurityFinding> Scan(Project project, CancellationToken cancellationToken = default)
    {
        var root = Platform.PathResolver.ResolveProjectPath(project.Path);
        var findings = new List<SecurityFinding>();

        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
        {
            foreach (var file in EnumerateFiles(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (findings.Count >= MaxFindings)
                    break;

                string[] lines;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length == 0 || info.Length > MaxFileBytes)
                        continue;

                    lines = File.ReadAllLines(file);
                }
                catch
                {
                    continue;
                }

                var relative = Platform.PathResolver.ToRelative(root, file);
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (line.Length == 0)
                        continue;

                    foreach (var rule in Rules)
                    {
                        if (rule.Extensions is not null &&
                            !rule.Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!rule.Pattern.IsMatch(line))
                            continue;

                        findings.Add(CreateFinding(rule, $"{relative}:{i + 1}"));
                        if (findings.Count >= MaxFindings)
                            break;
                    }

                    if (findings.Count >= MaxFindings)
                        break;
                }
            }
        }

        var ordered = findings
            .OrderBy(f => SeverityRank(f.Severity))
            .ThenBy(f => f.Location, StringComparer.Ordinal)
            .ToList();

        _stateStore.Update(project.Id, state =>
        {
            state.HasSecurityScan = true;
            state.SecurityFindings = ordered.ToList();
        });

        return ordered;
    }

    public SecurityScanSnapshot GetCached(string projectId)
    {
        var state = _stateStore.Load(projectId);
        return state.HasSecurityScan
            ? new SecurityScanSnapshot(true, state.SecurityFindings.ToList())
            : new SecurityScanSnapshot(false, []);
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var visited = 0;

        while (pending.Count > 0 && visited < MaxFiles)
        {
            var directory = pending.Pop();
            IEnumerable<string> files;
            IEnumerable<string> subdirectories;

            try
            {
                files = Directory.EnumerateFiles(directory);
                subdirectories = Directory.EnumerateDirectories(directory);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if (visited >= MaxFiles)
                    yield break;

                var extension = Path.GetExtension(file);
                if (!ScannedExtensions.Contains(extension))
                    continue;

                visited++;
                yield return file;
            }

            foreach (var subdirectory in subdirectories)
            {
                var name = Path.GetFileName(subdirectory);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.'))
                    continue;
                if (SkippedDirectories.Contains(name))
                    continue;

                var relative = Platform.PathResolver.ToRelative(root, subdirectory).Replace('\\', '/');
                if (relative.Equals("bootstrap/cache", StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals("public/build", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                pending.Push(subdirectory);
            }
        }
    }

    private static SecurityFinding CreateFinding(Rule rule, string location)
    {
        var (severity, background, cardBackground, cardBorder) = rule.Severity switch
        {
            "ALTA" => ("ALTA", "#B62B25", "#1E1416", "#4A2424"),
            "MEDIA" => ("MEDIA", "#9A7418", "#1D1A12", "#4A3D1D"),
            _ => ("BAJA", "#2F6FA8", "#111A24", "#24405A")
        };

        return new SecurityFinding(
            severity,
            rule.Title,
            location,
            background,
            cardBackground,
            cardBorder);
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "ALTA" => 0,
        "MEDIA" => 1,
        _ => 2
    };
}
