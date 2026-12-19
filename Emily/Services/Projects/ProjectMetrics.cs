using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Emily.Services.Projects;

/// <summary>
/// Calcula métricas ligeras del proyecto (tamaño, complejidad estimada, métodos largos,
/// acoplamiento por imports y duplicación de cuerpos de funciones) para el prompt de Refactor
/// y la herramienta metricas_proyecto.
/// </summary>
public static class ProjectMetrics
{
    private const int MaxFiles = 3000;
    private const int LongMethodLines = 60;
    private const int HighComplexity = 10;
    private const int MinDuplicateLines = 6;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".idea", ".vscode", ".next", ".nuxt",
        "vendor", "node_modules", "storage", "dist", "build", "coverage",
        "public", "bootstrap", "tests", "database"
    };

    private static readonly string[] PhpExtensions = [".php"];
    private static readonly string[] JsExtensions = [".js", ".ts", ".jsx", ".tsx", ".vue"];

    private static readonly Regex MethodRegex = new(
        @"^\s*(?:(?:public|protected|private|static|final|abstract|readonly)\s+)*function\s+&?\s*([A-Za-z_]\w*)\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex UseImportRegex = new(
        @"^\s*use\s+[A-Za-z_\\][A-Za-z0-9_\\]*",
        RegexOptions.Compiled);

    private static readonly Regex ComplexityRegex = new(
        @"\b(?:if|elseif|else|for|foreach|while|case|catch)\b|&&|\|\||\?(?![.?])",
        RegexOptions.Compiled);

    private sealed record MethodInfo(
        string File,
        string Name,
        int StartLine,
        int Lines,
        int Complexity,
        string NormalizedBody);

    public static string Build(string projectPath, int maxChars = 4000)
    {
        try
        {
            var root = Platform.PathResolver.ResolveProjectPath(projectPath);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return "";

            var files = EnumerateSourceFiles(root).Take(MaxFiles).ToList();
            if (files.Count == 0)
                return "Métricas del proyecto\nSin archivos PHP/JS/Vue analizables en app, routes o resources.";

            var phpFiles = files.Where(f => PhpExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToList();
            var jsFiles = files.Where(f => JsExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToList();

            var totalLines = 0;
            var methods = new List<MethodInfo>();
            var importsByFile = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var largestFiles = new List<(string Path, int Lines)>();

            foreach (var file in phpFiles)
            {
                var relative = Relative(root, file);
                string[] lines;
                try { lines = File.ReadAllLines(file); }
                catch { continue; }

                totalLines += lines.Length;
                largestFiles.Add((relative, lines.Length));
                var imports = lines.Count(l => UseImportRegex.IsMatch(l));
                if (imports > 0)
                    importsByFile[relative] = imports;

                methods.AddRange(ExtractMethods(relative, lines));
            }

            var jsStats = new List<(string Path, int Lines)>();
            foreach (var file in jsFiles)
            {
                string[] lines;
                try { lines = File.ReadAllLines(file); }
                catch { continue; }
                totalLines += lines.Length;
                var relative = Relative(root, file);
                jsStats.Add((relative, lines.Length));
                largestFiles.Add((relative, lines.Length));
            }

            var sb = new StringBuilder();
            sb.AppendLine("Métricas del proyecto (estimación estática)");
            sb.AppendLine($"Archivos: {phpFiles.Count} PHP, {jsFiles.Count} JS/Vue · {totalLines} líneas en total");
            if (largestFiles.Count > 0)
            {
                sb.AppendLine("Mayores: " + string.Join(", ", largestFiles
                    .OrderByDescending(f => f.Lines)
                    .Take(4)
                    .Select(f => $"{f.Path} ({f.Lines})")));
            }

            if (methods.Count > 0)
            {
                var averageLines = methods.Average(m => m.Lines);
                var averageComplexity = methods.Average(m => m.Complexity);
                var longMethods = methods.Where(m => m.Lines > LongMethodLines).ToList();
                var complexMethods = methods.Where(m => m.Complexity >= HighComplexity)
                    .OrderByDescending(m => m.Complexity).Take(5).ToList();
                var mostComplex = methods.OrderByDescending(m => m.Complexity).First();

                sb.AppendLine($"Funciones/métodos PHP: {methods.Count} · longitud media {averageLines:0.0} líneas · " +
                              $"complejidad ciclomática estimada media {averageComplexity:0.0}, máxima {mostComplex.Complexity} " +
                              $"en {mostComplex.File}:{mostComplex.StartLine} ({mostComplex.Name})");
                sb.AppendLine($"Métodos largos (>{LongMethodLines} líneas): {longMethods.Count}" +
                              (longMethods.Count > 0
                                  ? " · " + string.Join(", ", longMethods.OrderByDescending(m => m.Lines).Take(4)
                                      .Select(m => $"{m.File}:{m.StartLine} {m.Name} ({m.Lines})"))
                                  : ""));
                sb.AppendLine($"Alta complejidad (>={HighComplexity}): {complexMethods.Count}" +
                              (complexMethods.Count > 0
                                  ? " · " + string.Join(", ", complexMethods.Select(m => $"{m.File}:{m.StartLine} {m.Name} ({m.Complexity})"))
                                  : ""));

                AppendDuplication(sb, methods);
            }

            if (importsByFile.Count > 0)
            {
                var totalImports = importsByFile.Values.Sum();
                var topImports = importsByFile.OrderByDescending(p => p.Value).Take(3).ToList();
                var coupled = importsByFile.Count(p => p.Value > 10);
                sb.AppendLine($"Acoplamiento: {totalImports} imports `use` en {importsByFile.Count} archivos PHP " +
                              $"(media {(double)totalImports / importsByFile.Count:0.0}; máx {topImports[0].Value} en {topImports[0].Key})" +
                              (coupled > 0 ? $" · {coupled} archivos con más de 10 imports" : ""));
            }

            if (jsStats.Count > 0)
            {
                sb.AppendLine($"JS/Vue: {jsStats.Count} archivos · mayores: " + string.Join(", ", jsStats
                    .OrderByDescending(f => f.Lines).Take(3).Select(f => $"{f.Path} ({f.Lines})")));
            }

            var text = sb.ToString().Trim();
            if (text.Length > maxChars)
                text = text[..(maxChars - 1)].TrimEnd() + "…";
            return text;
        }
        catch
        {
            return "";
        }
    }

    private static void AppendDuplication(StringBuilder sb, List<MethodInfo> methods)
    {
        var groups = methods
            .Where(m => m.NormalizedBody.Length > 0)
            .GroupBy(m => m.NormalizedBody, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .OrderByDescending(g => g.Key.Length * g.Count())
            .Take(3)
            .ToList();

        if (groups.Count == 0)
        {
            sb.AppendLine("Duplicación: no se detectaron cuerpos de función idénticos (>= " + MinDuplicateLines + " líneas).");
            return;
        }

        var duplicatedLines = 0;
        var examples = new List<string>();
        foreach (var group in groups)
        {
            var items = group.ToList();
            duplicatedLines += items[0].Lines * (items.Count - 1);
            examples.Add(string.Join(" ≈ ", items.Take(3).Select(m => $"{m.File}:{m.StartLine} {m.Name}")) +
                         (items.Count > 3 ? $" (+{items.Count - 3})" : ""));
        }

        sb.AppendLine($"Duplicación: {groups.Count} grupos de funciones con cuerpo idéntico (~{duplicatedLines} líneas duplicadas) · " +
                      string.Join("; ", examples));
    }

    private static IEnumerable<MethodInfo> ExtractMethods(string relativePath, string[] lines)
    {
        var results = new List<MethodInfo>();
        var depth = 0;
        MethodInfo? current = null;
        var startDepth = 0;
        var body = new List<string>();
        var bodyRaw = new List<string>();
        var complexity = 0;
        var seenOpening = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (current is null)
            {
                var match = MethodRegex.Match(line);
                if (match.Success)
                {
                    current = new MethodInfo(relativePath, match.Groups[1].Value, i + 1, 0, 0, "");
                    startDepth = depth;
                    body.Clear();
                    bodyRaw.Clear();
                    complexity = 0;
                    seenOpening = false;
                }
            }
            else
            {
                if (IsTrivialBodyLine(line))
                {
                    // Se ignoran llaves, comentarios y líneas vacías para la firma de duplicación.
                }
                else
                {
                    var normalized = Regex.Replace(line.Trim(), @"\s+", " ");
                    body.Add(normalized);
                }

                bodyRaw.Add(line);
                if (!line.TrimStart().StartsWith("//", StringComparison.Ordinal) &&
                    !line.TrimStart().StartsWith("*", StringComparison.Ordinal))
                {
                    var sanitized = StripStringsAndComment(line);
                    complexity += ComplexityRegex.Matches(sanitized).Count;
                }
            }

            var delta = CountBraces(line);
            var before = depth;
            depth += delta;

            if (current is not null)
            {
                if (!seenOpening && delta > 0 && depth > startDepth)
                    seenOpening = true;

                if (seenOpening && depth <= startDepth)
                {
                    var normalizedBody = body.Count >= MinDuplicateLines ? string.Join("\n", body) : "";
                    results.Add(new MethodInfo(
                        current.File,
                        current.Name,
                        current.StartLine,
                        Math.Max(1, bodyRaw.Count),
                        Math.Max(1, complexity),
                        normalizedBody));
                    current = null;
                    body.Clear();
                    bodyRaw.Clear();
                }
            }
            else
            {
                _ = before;
            }
        }

        return results;
    }

    private static bool IsTrivialBodyLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed is "{" or "}" or "};")
            return true;
        if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith("*", StringComparison.Ordinal) ||
            trimmed.StartsWith("/*", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    private static string StripStringsAndComment(string line)
    {
        var sb = new StringBuilder(line.Length);
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < line.Length)
                {
                    i++;
                    continue;
                }
                if (c == quote)
                    quote = '\0';
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                sb.Append(' ');
                continue;
            }
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '/')
                break;
            if (c == '#')
                break;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static int CountBraces(string line)
    {
        var sanitized = StripStringsAndComment(line);
        var count = 0;
        foreach (var c in sanitized)
        {
            if (c == '{') count++;
            else if (c == '}') count--;
        }
        return count;
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        var starts = new List<string>();
        foreach (var sub in new[] { "app", "routes", Path.Combine("resources", "js"), Path.Combine("resources", "ts") })
        {
            var path = Path.Combine(root, sub);
            if (Directory.Exists(path))
                starts.Add(path);
        }
        if (starts.Count == 0)
            starts.Add(root);

        var visited = 0;
        var pending = new Stack<string>();
        foreach (var start in starts)
            pending.Push(start);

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
                if (!PhpExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase) &&
                    !JsExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (file.EndsWith(".blade.php", StringComparison.OrdinalIgnoreCase))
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
                pending.Push(subdirectory);
            }
        }
    }

    private static string Relative(string root, string file) =>
        Platform.PathResolver.ToRelative(root, file).Replace('\\', '/');
}
