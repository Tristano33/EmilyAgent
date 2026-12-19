using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Emily.Models;
using Emily.Services.Processes;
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
    private const int MaxSnippetChars = 180;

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
        string[]? Extensions = null,
        string[]? SkipPathPrefixes = null,
        string Remediation = "");

    private static readonly string[] NotConfigOrTests = ["config/", "tests/", "database/"];

    private static readonly Regex ControllerMethodRegex = new(
        @"^\s*(?:public\s+)?function\s+([A-Za-z_]\w*)\s*\(([^)]*)\)", RegexOptions.Compiled);

    private static readonly Regex AuthorizeRegex = new(
        @"(?i)(?:->|::)\s*(?:authorize|can|cannot|denies|allows)\s*\(|\bGate::\s*(?:authorize|allows|denies|check)\s*\(|\bPolicy\b", RegexOptions.Compiled);

    private static readonly Regex InlineValidateRegex = new(
        @"(?i)(?:\$request|request\(\))\s*->\s*validate\s*\(|\bValidator::\s*make\s*\(", RegexOptions.Compiled);

    private static readonly Regex FormRequestParamRegex = new(
        @"(?:^|[,\s])([\\A-Za-z_][\\A-Za-z0-9_]*Request)\s+\$", RegexOptions.Compiled);

    private static readonly Regex ModelParamRegex = new(
        @"(?:^|[,\s])([A-Z][A-Za-z0-9_\\]*)\s+\$(?!request\b)([A-Za-z_]\w*)", RegexOptions.Compiled);

    private static readonly Regex EnvSecretRegex = new(
        @"(?i)^\s*(?:export\s+)?([A-Z][A-Z0-9_]*(?:KEY|SECRET|PASSWORD|PASS|TOKEN|CREDENTIAL)[A-Z0-9_]*)\s*=\s*(.+?)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex GitSecretRegex = new(
        @"(?i)^\+\s*(?:export\s+)?['""]?[A-Z0-9_]*(?:KEY|SECRET|PASSWORD|TOKEN|CREDENTIAL)[A-Z0-9_]*['""]?\s*(?:=|=>)\s*['""]?([^\s'""#;,]{3,})",
        RegexOptions.Compiled);

    private static readonly Regex PhpArraySecretRegex = new(
        @"(?i)['""]([A-Z0-9_]*(?:KEY|SECRET|PASSWORD|TOKEN|CREDENTIAL)[A-Z0-9_]*)['""]\s*=>\s*(?:env\s*\([^)]*\)|['""]([^'""]{3,})['""])",
        RegexOptions.Compiled);

    private static readonly string[] PlaceholderFragments =
    [
        "changeme", "change-me", "your-", "your_", "example", "placeholder",
        "redacted", "todo", "dummy", "sample", "fake", "****", "xxxx", "<"
    ];

    private static readonly string[] NonSecretValues =
    [
        "null", "true", "false", "none", "empty", "localhost", "127.0.0.1", "root",
        "mysql", "pgsql", "sqlite", "redis", "file", "local", "production", "testing"
    ];

    private static readonly Rule[] Rules =
    [
        new(
            "sql-raw-interpolation",
            "ALTA",
            "SQL raw con interpolación de variables",
            new Regex(@"(?i)\b(?:DB::raw|whereRaw|selectRaw|orderByRaw|havingRaw|fromRaw)\s*\(\s*[""'][^""']*\$", RegexOptions.Compiled),
            [".php"],
            null,
            "Usa bindings (?) o Query Builder/Eloquent con parámetros enlazados en lugar de interpolar variables."),
        new(
            "sql-raw-concat",
            "ALTA",
            "SQL raw con concatenación de variables",
            new Regex(@"(?i)\b(?:DB::raw|whereRaw|selectRaw|orderByRaw|havingRaw|fromRaw)\s*\([^\n;]*\.", RegexOptions.Compiled),
            [".php"],
            null,
            "Evita concatenar en SQL raw; usa `where('columna', $valor)` o placeholders con bindings."),
        new(
            "v-html",
            "ALTA",
            "XSS potencial por v-html",
            new Regex(@"(?i)\bv-html\s*=", RegexOptions.Compiled),
            [".vue", ".html", ".php"],
            null,
            "No uses v-html con datos del usuario; renderiza con interpolación {{ }} o sanea en servidor con HTMLPurifier."),
        new(
            "blade-unescaped",
            "ALTA",
            "Salida sin escapar en Blade ({!! !!})",
            new Regex(@"\{!![\s\S]*?!!\}", RegexOptions.Compiled),
            [".php"],
            null,
            "Usa `{{ }}` para escapar. Si necesitas HTML, pásalo por HTMLPurifier antes."),
        new(
            "mass-assignment-guarded",
            "MEDIA",
            "Mass assignment: modelo con $guarded vacío",
            new Regex(@"(?i)\bprotected\s+\$guarded\s*=\s*\[\s*\]\s*;", RegexOptions.Compiled),
            [".php"],
            null,
            "Define `$fillable` con la lista blanca de columnas asignables."),
        new(
            "mass-assignment-fillable",
            "MEDIA",
            "Mass assignment: $fillable vacío",
            new Regex(@"(?i)\b(?:protected\s+)?\$fillable\s*=\s*\[\s*\]\s*;", RegexOptions.Compiled),
            [".php"],
            null,
            "Añade a `$fillable` solo los campos que se pueden asignar masivamente."),
        new(
            "mass-assignment-all",
            "ALTA",
            "Asignación masiva con request()->all()",
            new Regex(@"(?i)->(?:create|update|fill|forceFill)\s*\(\s*(?:\$request->all\s*\(\)|request\(\)->all\s*\(\)|request\(\)->input\s*\(\))", RegexOptions.Compiled),
            [".php"],
            ["tests/"],
            "Usa `$request->validated()` de un Form Request o un array explícito de campos permitidos."),
        new(
            "without-middleware",
            "MEDIA",
            "Middleware deshabilitado (withoutMiddleware)",
            new Regex(@"(?i)->withoutMiddleware\s*\(", RegexOptions.Compiled),
            [".php"],
            ["tests/"],
            "Revisa si es imprescindible; en rutas o controladores mantén auth, CSRF y throttling activos."),
        new(
            "csrf-disabled",
            "ALTA",
            "Excepciones de CSRF con comodín (*)",
            new Regex(@"(?i)\$except\s*=\s*\[\s*['""]\*['""]", RegexOptions.Compiled),
            [".php"],
            ["tests/"],
            "No excluyas `*` en VerifyCsrfToken; usa excepciones concretas o desactiva CSRF solo en rutas de API con token."),
        new(
            "env-outside-config",
            "MEDIA",
            "env() usado fuera de config/",
            new Regex(@"(?<!\w)env\s*\(", RegexOptions.Compiled),
            [".php"],
            ["config/", "tests/", "database/"],
            "Lee la configuración con `config('clave')` y define el valor en `config/*.php` usando env()."),
        new(
            "hardcoded-secret",
            "ALTA",
            "Secreto o clave hardcodeada",
            new Regex(@"(?i)(?:\b(?:password|passwd|secret|api[_-]?key|access[_-]?token|private[_-]?key)\b\s*(?:=|=>|:)\s*['""][^'""\s]{8,}['""])|(?:\bsk-[A-Za-z0-9]{20,})|(?:-----BEGIN [A-Z ]*PRIVATE KEY-----)", RegexOptions.Compiled),
            [".php", ".js", ".ts", ".vue", ".json"],
            NotConfigOrTests,
            "Mueve el secreto a `.env` (fuera de Git) y léelo con `env()` dentro de `config/`; rota la clave si ya se filtró."),
        new(
            "unsafe-upload",
            "MEDIA",
            "Nombre original de archivo subido usado para guardar",
            new Regex(@"(?i)(?:storeAs|move)\s*\([^)\n]*getClientOriginalName\s*\(", RegexOptions.Compiled),
            [".php"],
            ["tests/"],
            "Genera un nombre aleatorio con `store()`/`hashName()` y valida tipo y tamaño con reglas `mimes`, `max`."),
        new(
            "superglobal-input",
            "MEDIA",
            "Lectura directa de superglobales ($_GET, $_POST, $_REQUEST, $_COOKIE)",
            new Regex(@"\$(?:_GET|_POST|_REQUEST|_COOKIE)\b", RegexOptions.Compiled),
            [".php"],
            ["tests/", "resources/views/"],
            "Usa el objeto Request de Laravel (`$request->validated()`) en lugar de superglobales."),
        new(
            "eval",
            "ALTA",
            "Uso de eval con posible datos dinámicos",
            new Regex(@"(?i)\beval\s*\(", RegexOptions.Compiled),
            [".php"],
            null,
            "Elimina eval; usa callables, estrategias o expresiones permitidas explícitamente."),
        new(
            "unserialize",
            "MEDIA",
            "Uso de unserialize con datos no confiables",
            new Regex(@"(?i)\bunserialize\s*\(", RegexOptions.Compiled),
            [".php"],
            null,
            "Usa JSON (`json_decode`) o `unserialize($data, ['allowed_classes' => [...]])` con lista blanca.")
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

                var relative = Platform.PathResolver.ToRelative(root, file).Replace('\\', '/');
                var extension = Path.GetExtension(file);

                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (line.Length == 0)
                        continue;

                    var trimmed = line.TrimStart();
                    if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                        trimmed.StartsWith("*", StringComparison.Ordinal) ||
                        trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                        trimmed.StartsWith("<!--", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    foreach (var rule in Rules)
                    {
                        if (rule.Extensions is not null &&
                            !rule.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (rule.SkipPathPrefixes is not null &&
                            rule.SkipPathPrefixes.Any(prefix =>
                                relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        if (!rule.Pattern.IsMatch(line))
                            continue;

                        findings.Add(CreateFinding(rule, $"{relative}:{i + 1}", trimmed));
                        if (findings.Count >= MaxFindings)
                            break;
                    }

                    if (findings.Count >= MaxFindings)
                        break;
                }

                if (findings.Count < MaxFindings && extension.Equals(".php", StringComparison.OrdinalIgnoreCase))
                    ScanControllerFile(root, relative, lines, findings);
            }

            if (findings.Count < MaxFindings)
                ScanSensitiveFiles(root, findings, cancellationToken);

            if (findings.Count < MaxFindings)
                ScanGitHistory(root, findings, cancellationToken);
        }

        var ordered = OrderAndDedupe(findings);

        _stateStore.Update(project.Id, state =>
        {
            state.HasSecurityScan = true;
            state.SecurityFindings = ordered.ToList();
        });

        return ordered;
    }

    public IReadOnlyList<SecurityFinding> ScanFiles(
        Project project,
        IEnumerable<string> relativePaths,
        CancellationToken cancellationToken = default)
    {
        var root = Platform.PathResolver.ResolveProjectPath(project.Path);
        var touched = relativePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => NormalizeRelativePath(p))
            .Where(p => p.Length > 0 && !p.Contains("..", StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var state = _stateStore.Load(project.Id);
        if (!state.HasSecurityScan)
            return Scan(project, cancellationToken);

        if (touched.Count == 0 || string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return state.SecurityFindings.ToList();

        var touchedSet = new HashSet<string>(touched, StringComparer.OrdinalIgnoreCase);
        var merged = state.SecurityFindings
            .Where(f => !touchedSet.Contains(LocationFile(f.Location)))
            .ToList();

        foreach (var relative in touched)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
                continue;

            var extension = Path.GetExtension(full);
            string[] lines;
            try
            {
                var info = new FileInfo(full);
                if (info.Length == 0 || info.Length > MaxFileBytes)
                    continue;
                lines = File.ReadAllLines(full);
            }
            catch
            {
                continue;
            }

            if (ScannedExtensions.Contains(extension))
            {
                ScanLines(root, relative, extension, lines, merged);
            }

            if (IsSensitiveFile(relative))
                ScanSensitiveContent(relative, lines, merged, isConfigPhp: extension.Equals(".php", StringComparison.OrdinalIgnoreCase));
        }

        var ordered = OrderAndDedupe(merged);
        _stateStore.Update(project.Id, old =>
        {
            old.HasSecurityScan = true;
            old.SecurityFindings = ordered.ToList();
        });
        return ordered;
    }

    private static string NormalizeRelativePath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized.TrimStart('/');
    }

    private static void ScanLines(string root, string relative, string extension, string[] lines, List<SecurityFinding> findings)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
                continue;

            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("*", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                trimmed.StartsWith("<!--", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var rule in Rules)
            {
                if (rule.Extensions is not null &&
                    !rule.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (rule.SkipPathPrefixes is not null &&
                    rule.SkipPathPrefixes.Any(prefix =>
                        relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!rule.Pattern.IsMatch(line))
                    continue;

                findings.Add(CreateFinding(rule, $"{relative}:{i + 1}", trimmed));
                if (findings.Count >= MaxFindings)
                    return;
            }
        }

        if (extension.Equals(".php", StringComparison.OrdinalIgnoreCase))
            ScanControllerFile(root, relative, lines, findings);
    }

    private static void ScanControllerFile(string root, string relative, string[] lines, List<SecurityFinding> findings)
    {
        if (!relative.StartsWith("app/Http/Controllers/", StringComparison.OrdinalIgnoreCase))
            return;

        var methods = new List<(string Name, string Params, int StartLine)>();
        for (var i = 0; i < lines.Length; i++)
        {
            var match = ControllerMethodRegex.Match(lines[i]);
            if (!match.Success)
                continue;
            var isPublic = lines[i].Contains("public ", StringComparison.Ordinal) ||
                           !(lines[i].Contains("protected ", StringComparison.Ordinal) ||
                             lines[i].Contains("private ", StringComparison.Ordinal));
            if (!isPublic)
                continue;
            methods.Add((match.Groups[1].Value, match.Groups[2].Value, i + 1));
        }

        for (var m = 0; m < methods.Count; m++)
        {
            var method = methods[m];
            if (findings.Count >= MaxFindings)
                return;
            if (method.Name is not ("store" or "update" or "destroy"))
                continue;

            var endLine = m + 1 < methods.Count ? methods[m + 1].StartLine - 1 : lines.Length;
            var body = string.Join("\n", lines.Skip(method.StartLine - 1).Take(Math.Max(1, endLine - method.StartLine + 1)));
            var location = $"{relative}:{method.StartLine}";
            var signature = lines[method.StartLine - 1].Trim();

            var requestMatch = FormRequestParamRegex.Match(method.Params);
            string? requestClassName = requestMatch.Success ? requestMatch.Groups[1].Value : null;
            var hasControllerAuthorize = AuthorizeRegex.IsMatch(body);

            if (!hasControllerAuthorize)
            {
                if (requestClassName is not null && FormRequestAuthorizes(root, requestClassName))
                {
                    // La autorización está en el Form Request.
                }
                else if (requestClassName is not null)
                {
                    findings.Add(CreateCustomFinding(
                        "MEDIA",
                        "Form Request sin autorización explícita (posible IDOR)",
                        location,
                        signature,
                        $"Añade `authorize()` al Form Request `{requestClassName}` con la Policy/Gate correspondiente, o autoriza en el controlador con `$this->authorize(...)`."));
                }
                else
                {
                    var hasModelBinding = ModelParamRegex.IsMatch(method.Params);
                    findings.Add(CreateCustomFinding(
                        "MEDIA",
                        hasModelBinding
                            ? "Route model binding sin autorización explícita (posible IDOR)"
                            : "Acción sin autorización explícita (posible IDOR)",
                        location,
                        signature,
                        "Autoriza la acción con `$this->authorize('update', $modelo)`, una Policy o un Form Request con `authorize()`. No confíes solo en el middleware auth."));
                }
            }

            if (InlineValidateRegex.IsMatch(body))
            {
                findings.Add(CreateCustomFinding(
                    "BAJA",
                    "Validación inline en controlador (sin Form Request)",
                    location,
                    signature,
                    "Extrae las reglas a un Form Request (`php artisan make:request`) para reutilizar validación y autorización."));
            }
        }
    }

    private static bool FormRequestAuthorizes(string root, string requestClassName)
    {
        var className = requestClassName.Split('\\').Last();
        if (className.Length == 0)
            return false;

        var requestsDir = Path.Combine(root, "app", "Http", "Requests");
        if (!Directory.Exists(requestsDir))
            return false;

        string? file;
        try
        {
            file = Directory.EnumerateFiles(requestsDir, className + ".php", SearchOption.AllDirectories).FirstOrDefault();
        }
        catch
        {
            return false;
        }
        if (file is null)
            return false;

        string content;
        try { content = File.ReadAllText(file); }
        catch { return false; }

        var authorize = Regex.Match(content,
            @"function\s+authorize\s*\([^)]*\)(?:\s*:\s*[^\{\r\n]+)?\s*\{([\s\S]*?)\}",
            RegexOptions.Compiled);
        if (!authorize.Success)
            return false;

        var body = authorize.Groups[1].Value.Trim();
        var normalized = Regex.Replace(body, @"\s+", " ");
        if (normalized.StartsWith("//", StringComparison.Ordinal) || normalized.StartsWith("/*", StringComparison.Ordinal))
            return false;
        return !normalized.StartsWith("return true;", StringComparison.OrdinalIgnoreCase);
    }

    private static void ScanSensitiveFiles(string root, List<SecurityFinding> findings, CancellationToken cancellationToken)
    {
        var envFiles = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(root))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
                {
                    envFiles.Add(file);
                }
            }
        }
        catch
        {
            // Raíz ilegible: se omite.
        }

        foreach (var file in envFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (findings.Count >= MaxFindings)
                return;
            var name = Path.GetFileName(file);
            if (!TryReadLines(file, out var lines))
                continue;
            ScanEnvContent(name, lines, findings);
        }

        var configDir = Path.Combine(root, "config");
        if (Directory.Exists(configDir))
        {
            IEnumerable<string> configFiles;
            try { configFiles = Directory.EnumerateFiles(configDir, "*.php").ToList(); }
            catch { configFiles = []; }

            foreach (var file in configFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (findings.Count >= MaxFindings)
                    return;
                if (!TryReadLines(file, out var lines))
                    continue;
                ScanSensitiveContent("config/" + Path.GetFileName(file), lines, findings, isConfigPhp: true);
            }
        }

        var envPath = Path.Combine(root, ".env");
        var gitDir = Path.Combine(root, ".git");
        if (File.Exists(envPath) && Directory.Exists(gitDir) && findings.Count < MaxFindings)
        {
            var gitignore = Path.Combine(root, ".gitignore");
            var ignored = false;
            if (File.Exists(gitignore) && TryReadLines(gitignore, out var ignoreLines))
            {
                ignored = ignoreLines.Any(l =>
                {
                    var t = l.Trim();
                    return t is ".env" or "/.env" or ".env*" or "*.env" or "/.env*";
                });
            }

            if (!ignored)
            {
                findings.Add(CreateCustomFinding(
                    "ALTA",
                    "Archivo .env sin ignorar en .gitignore",
                    ".gitignore:0",
                    ".env presente en la raíz y no incluido en .gitignore",
                    "Añade `.env` a .gitignore y verifica con `git status` que no está versionado."));
            }
            else if (ProcessRunner.CommandExists("git"))
            {
                try
                {
                    var tracked = ProcessRunner.RunAsync(
                        "git",
                        ["ls-files", "--error-unmatch", "--", ".env"],
                        root,
                        TimeSpan.FromSeconds(8),
                        cancellationToken).GetAwaiter().GetResult();
                    if (tracked.Success && !string.IsNullOrWhiteSpace(tracked.StdOut))
                    {
                        findings.Add(CreateCustomFinding(
                            "ALTA",
                            "Archivo .env versionado en Git",
                            ".env:0",
                            ".env está en el índice de Git",
                            "Deja de rastrear .env (`git rm --cached .env`), rota todas las credenciales expuestas y limpia el historial si ya se publicó."));
                    }
                }
                catch
                {
                    // Comprobación Git opcional.
                }
            }
        }
    }

    private static void ScanGitHistory(string root, List<SecurityFinding> findings, CancellationToken cancellationToken)
    {
        var gitDir = Path.Combine(root, ".git");
        if (!Directory.Exists(gitDir) || !ProcessRunner.CommandExists("git"))
            return;

        ProcessResult result;
        try
        {
            result = ProcessRunner.RunAsync(
                "git",
                [
                    "-c", "core.quotepath=false",
                    "log", "--all", "-p", "--no-color", "--max-count=30", "-i",
                    "-G", "(KEY|SECRET|PASSWORD|TOKEN|CREDENTIAL)[A-Z0-9_]*[[:space:]]*=",
                    "--", ".env", ".env.*", "(glob)config/*.php"
                ],
                root,
                TimeSpan.FromSeconds(15),
                cancellationToken).GetAwaiter().GetResult();
        }
        catch
        {
            return;
        }

        if (!result.Success || string.IsNullOrWhiteSpace(result.StdOut))
            return;

        const int maxGitFindings = 10;
        var added = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string commit = "";
        string file = "";

        foreach (var raw in result.StdOut.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("commit ", StringComparison.Ordinal))
            {
                commit = line[7..].Trim();
                if (commit.Length > 7)
                    commit = commit[..7];
                file = "";
                continue;
            }
            if (line.StartsWith("+++ b/", StringComparison.Ordinal))
            {
                file = line[6..].Trim();
                continue;
            }
            if (!line.StartsWith('+') || line.StartsWith("+++", StringComparison.Ordinal) || file.Length == 0)
                continue;
            if (line.Length > 1000)
                continue;

            var match = GitSecretRegex.Match(line);
            if (!match.Success)
                continue;
            var value = match.Groups[1].Value;
            if (IsPlaceholderValue(value))
                continue;

            var key = line[1..].Trim();
            var eq = key.IndexOf('=');
            if (eq > 0)
                key = key[..eq].Trim();
            if (key.Length > 80)
                key = key[..80];

            var dedupeKey = $"{file}|{key}";
            if (!seen.Add(dedupeKey))
                continue;

            findings.Add(CreateCustomFinding(
                "ALTA",
                "Secreto en historial de Git",
                $"git:{commit} {file}",
                $"{key}= ••••",
                "Rota la credencial, retírala del historial (git filter-repo o BFG) y guarda solo variables de entorno no versionadas."));
            added++;
            if (added >= maxGitFindings || findings.Count >= MaxFindings)
                return;
        }
    }

    private static bool IsSensitiveFile(string relative)
    {
        var normalized = relative.Replace('\\', '/');
        if (normalized.Contains('/'))
        {
            return normalized.StartsWith("config/", StringComparison.OrdinalIgnoreCase) &&
                   normalized.EndsWith(".php", StringComparison.OrdinalIgnoreCase) &&
                   normalized.Count(c => c == '/') == 1;
        }

        var name = Path.GetFileName(normalized);
        return name.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase);
    }

    private static void ScanSensitiveContent(string relative, string[] lines, List<SecurityFinding> findings, bool isConfigPhp)
    {
        if (isConfigPhp)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                if (findings.Count >= MaxFindings)
                    return;
                foreach (Match match in PhpArraySecretRegex.Matches(lines[i]))
                {
                    var key = match.Groups[1].Value;
                    var value = match.Groups[2].Value;
                    if (value.Length == 0 || IsPlaceholderValue(value))
                        continue;
                    findings.Add(CreateCustomFinding(
                        "ALTA",
                        "Secreto hardcodeado en configuración",
                        $"{relative}:{i + 1}",
                        $"{key} => '••••'",
                        "Usa `env('VARIABLE')` en config/*.php y guarda el valor real en .env (no versionado)."));
                }
            }
            return;
        }

        ScanEnvContent(relative, lines, findings);
    }

    private static void ScanEnvContent(string name, string[] lines, List<SecurityFinding> findings)
    {
        var isExample = name.Contains(".example", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains(".sample", StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Length; i++)
        {
            if (findings.Count >= MaxFindings)
                return;
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            var match = EnvSecretRegex.Match(lines[i]);
            if (!match.Success)
                continue;
            var key = match.Groups[1].Value;
            var value = match.Groups[2].Value.Trim().Trim('"', '\'');
            if (IsPlaceholderValue(value))
                continue;

            findings.Add(CreateCustomFinding(
                isExample ? "BAJA" : "ALTA",
                isExample ? "Valor con aspecto de secreto en archivo de ejemplo" : "Secreto en archivo .env",
                $"{name}:{i + 1}",
                $"{key}=••••",
                isExample
                    ? "Sustituye el valor por un placeholder vacío o ficticio claramente inválido."
                    : "No versiones .env; rota el secreto si pudo exponerse y usa gestor de secretos/variables de entorno."));
        }
    }

    private static bool IsPlaceholderValue(string value)
    {
        var v = value.Trim().Trim('"', '\'').Trim();
        if (v.Length < 3)
            return true;
        if (v.StartsWith('$') || v.Contains("${", StringComparison.Ordinal) || v.Contains("::", StringComparison.Ordinal))
            return true;

        var lower = v.ToLowerInvariant();
        if (NonSecretValues.Contains(lower))
            return true;
        if (PlaceholderFragments.Any(fragment => lower.Contains(fragment, StringComparison.Ordinal)))
            return true;
        if (v.All(c => !char.IsLetterOrDigit(c)))
            return true;
        return false;
    }

    private static bool TryReadLines(string file, out string[] lines)
    {
        lines = [];
        try
        {
            var info = new FileInfo(file);
            if (info.Length == 0 || info.Length > MaxFileBytes)
                return false;
            lines = File.ReadAllLines(file);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string LocationFile(string location)
    {
        if (location.StartsWith("git:", StringComparison.OrdinalIgnoreCase))
            return location;
        var index = location.LastIndexOf(':');
        if (index > 0 && int.TryParse(location[(index + 1)..], out _))
            return location[..index];
        return location;
    }

    private static List<SecurityFinding> OrderAndDedupe(List<SecurityFinding> findings)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return findings
            .Where(f => seen.Add(f.Title + "|" + f.Location))
            .OrderBy(f => SeverityRank(f.Severity))
            .ThenBy(f => f.Location, StringComparer.Ordinal)
            .Take(MaxFindings)
            .ToList();
    }

    private static SecurityFinding CreateCustomFinding(
        string severity,
        string title,
        string location,
        string lineText,
        string remediation)
    {
        var (bg, cardBackground, cardBorder) = severity switch
        {
            "ALTA" => ("#B62B25", "#1E1416", "#4A2424"),
            "MEDIA" => ("#9A7418", "#1D1A12", "#4A3D1D"),
            _ => ("#2F6FA8", "#111A24", "#24405A")
        };

        var snippet = lineText.Trim();
        if (snippet.Length > MaxSnippetChars)
            snippet = snippet[..(MaxSnippetChars - 1)].TrimEnd() + "…";

        return new SecurityFinding(
            severity,
            title,
            location,
            bg,
            cardBackground,
            cardBorder,
            snippet,
            remediation);
    }

    private static void AppendSecurityMemory(ProjectStateCache state, SecurityDashboardReport report)
    {
        var alta = report.Vulnerabilities.Count(v => string.Equals(v.Severity, "ALTA", StringComparison.OrdinalIgnoreCase));
        var media = report.Vulnerabilities.Count(v => string.Equals(v.Severity, "MEDIA", StringComparison.OrdinalIgnoreCase));
        var baja = report.Vulnerabilities.Count - alta - media;
        var text = $"Informe de seguridad «{report.Title}»: {report.Vulnerabilities.Count} hallazgos ({alta} ALTA, {media} MEDIA, {baja} BAJA).";
        state.ProjectMemory ??= [];
        var existing = state.ProjectMemory.FirstOrDefault(m => string.Equals(m.Text, text, StringComparison.Ordinal));
        if (existing is not null)
        {
            state.ProjectMemory.Remove(existing);
            existing.CreatedAt = DateTimeOffset.Now;
            state.ProjectMemory.Insert(0, existing);
            return;
        }
        state.ProjectMemory.Insert(0, new ProjectMemoryEntry
        {
            Kind = "Seguridad",
            Text = text,
            SessionId = null,
            CreatedAt = DateTimeOffset.Now
        });
        if (state.ProjectMemory.Count > 40)
            state.ProjectMemory.RemoveRange(40, state.ProjectMemory.Count - 40);
    }

    public SecurityScanSnapshot GetCached(string projectId)
    {
        var state = _stateStore.Load(projectId);
        return state.HasSecurityScan
            ? new SecurityScanSnapshot(true, state.SecurityFindings.ToList())
            : new SecurityScanSnapshot(false, []);
    }

    public SecurityDashboardReport? GetPublishedReport(string projectId)
    {
        return _stateStore.Load(projectId).SecurityReport;
    }

    public SecurityDashboardReport PublishReport(
        string projectId,
        string title,
        string summary,
        IReadOnlyList<SecurityReportVulnerability> vulnerabilities)
    {
        var previous = _stateStore.Load(projectId).SecurityReport;
        if (previous is not null)
        {
            foreach (var vulnerability in vulnerabilities)
            {
                var old = previous.Vulnerabilities.FirstOrDefault(v =>
                    string.Equals(v.Title, vulnerability.Title, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(v.Location, vulnerability.Location, StringComparison.OrdinalIgnoreCase));
                if (old is null)
                    continue;

                vulnerability.Importance = old.Importance;
                vulnerability.DeveloperComment = old.DeveloperComment;
            }
        }

        var report = new SecurityDashboardReport
        {
            Title = title,
            Summary = summary,
            Source = "IA",
            PublishedAt = DateTimeOffset.Now,
            Vulnerabilities = vulnerabilities.ToList()
        };

        _stateStore.Update(projectId, state =>
        {
            state.SecurityReport = report;
            AppendSecurityMemory(state, report);
        });
        return report;
    }

    public void SavePublishedReport(string projectId, SecurityDashboardReport report)
    {
        _stateStore.Update(projectId, state => state.SecurityReport = report);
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

                if (file.EndsWith(".blade.php", StringComparison.OrdinalIgnoreCase))
                {
                    // Las vistas Blade también se escanean como PHP.
                }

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

    private static SecurityFinding CreateFinding(Rule rule, string location, string lineText)
    {
        var (severity, background, cardBackground, cardBorder) = rule.Severity switch
        {
            "ALTA" => ("ALTA", "#B62B25", "#1E1416", "#4A2424"),
            "MEDIA" => ("MEDIA", "#9A7418", "#1D1A12", "#4A3D1D"),
            _ => ("BAJA", "#2F6FA8", "#111A24", "#24405A")
        };

        var snippet = lineText.Trim();
        if (snippet.Length > MaxSnippetChars)
            snippet = snippet[..(MaxSnippetChars - 1)].TrimEnd() + "…";

        return new SecurityFinding(
            severity,
            rule.Title,
            location,
            background,
            cardBackground,
            cardBorder,
            snippet,
            rule.Remediation);
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "ALTA" => 0,
        "MEDIA" => 1,
        _ => 2
    };
}
