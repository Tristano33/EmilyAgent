using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Emily.Services.Projects;

/// <summary>
/// Mapa compacto del proyecto Laravel: reglas por versión, rutas, controladores, modelos con
/// relaciones, requests, policies, migraciones, vistas Vue/Blade y convenciones detectadas.
/// Se inyecta en el prompt y en la herramienta <c>mapa_proyecto</c>.
/// </summary>
public static class ProjectMap
{
    private const int MaxPerSection = 40;
    private const int MaxTotalChars = 9_000;

    private static readonly Regex RelationRegex = new(
        @"\$this->(?<type>belongsTo|hasOne|hasMany|belongsToMany|hasOneThrough|hasManyThrough|morphTo|morphOne|morphMany|morphToMany|morphedByMany)\s*\(\s*(?:(?<target>[A-Za-z_\\][A-Za-z0-9_\\]*)::class|['""](?<quoted>[A-Za-z_\\][A-Za-z0-9_\\]*)['""])",
        RegexOptions.Compiled);

    private static readonly Regex RouteRegex = new(
        @"Route::(?<verb>get|post|put|patch|delete|options|any|resource|apiResource)\s*\(\s*['""](?<uri>[^'""]*)['""]\s*,\s*(?:\[\s*)?(?<ctrl>[A-Za-z_\\][A-Za-z0-9_\\]*)::class(?:\s*,\s*['""](?<action>[^'""]+)['""])?",
        RegexOptions.Compiled);

    private static readonly Regex PublicMethodRegex = new(
        @"public\s+(?:static\s+)?function\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(",
        RegexOptions.Compiled);

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".idea", ".vscode", "node_modules", "vendor", "storage",
        "dist", "build", "coverage", "public", "bootstrap"
    };

    public static string Build(string projectPath)
    {
        var root = Platform.PathResolver.ResolveProjectPath(projectPath);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return "";

        var sb = new StringBuilder();
        sb.AppendLine("Mapa detectado del proyecto (rutas relativas a la raíz):");

        var version = DetectLaravelVersion(root);
        AppendLaravelRules(sb, version);

        var any = false;

        any |= AppendFiles(sb, root, "Rutas", "routes", [".php"], recursive: false);
        any |= AppendCountedFiles(sb, root, "Controladores", "app/Http/Controllers", [".php"], recursive: true);
        any |= AppendFiles(sb, root, "Modelos", "app/Models", [".php"], recursive: false);
        any |= AppendCountedFiles(sb, root, "Form Requests", "app/Http/Requests", [".php"], recursive: true);
        any |= AppendFiles(sb, root, "Policies", "app/Policies", [".php"], recursive: false);
        any |= AppendCountedFiles(sb, root, "Migraciones", "database/migrations", [".php"], recursive: false);
        any |= AppendCountedFiles(sb, root, "Vistas Blade", "resources/views", [".blade.php", ".php"], recursive: true);
        any |= AppendCountedFiles(sb, root, "Páginas Vue (Inertia)", "resources/js/Pages", [".vue"], recursive: true);
        any |= AppendCountedFiles(sb, root, "Componentes Vue", "resources/js/Components", [".vue"], recursive: true);
        any |= AppendCountedFiles(sb, root, "Livewire", "app/Livewire", [".php"], recursive: true);
        any |= AppendCountedFiles(sb, root, "Tests", "tests", [".php"], recursive: true);

        any |= AppendModelRelations(sb, root);
        any |= AppendRouteDetails(sb, root);
        any |= AppendControllerActions(sb, root);

        sb.AppendLine();
        sb.AppendLine("Convenciones detectadas:");
        AppendConvention(sb, root, "Form Requests", "app/Http/Requests");
        AppendConvention(sb, root, "Actions", "app/Actions");
        AppendConvention(sb, root, "Services", "app/Services");
        AppendConvention(sb, root, "DTOs", "app/DTOs");
        AppendConvention(sb, root, "Repositories", "app/Repositories");
        AppendConvention(sb, root, "Policies", "app/Policies");
        AppendConvention(sb, root, "Livewire", "app/Livewire");
        AppendConvention(sb, root, "Páginas Inertia Vue", "resources/js/Pages");
        AppendConvention(sb, root, "Componentes Vue", "resources/js/Components");
        if (Directory.Exists(Path.Combine(root, "resources", "views")))
            sb.AppendLine("- Vistas Blade: sí");

        if (File.Exists(Path.Combine(root, "tests", "Pest.php")))
            sb.AppendLine("- Framework de tests: Pest");
        else if (File.Exists(Path.Combine(root, "phpunit.xml")) || File.Exists(Path.Combine(root, "phpunit.xml.dist")))
            sb.AppendLine("- Framework de tests: PHPUnit");

        AppendComposerDependencies(sb, root);

        if (!any)
            sb.AppendLine("- Sin estructura Laravel reconocible en esta carpeta.");

        var text = sb.ToString().Trim();
        return text.Length <= MaxTotalChars ? text : text[..(MaxTotalChars - 1)].TrimEnd() + "…";
    }

    private static (string? Version, int? Major) DetectLaravelVersion(string root)
    {
        // 1) Versión instalada real en composer.lock.
        var lockPath = Path.Combine(root, "composer.lock");
        if (File.Exists(lockPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(lockPath));
                if (doc.RootElement.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Array)
                {
                    foreach (var package in packages.EnumerateArray())
                    {
                        if (!package.TryGetProperty("name", out var name) || name.GetString() != "laravel/framework")
                            continue;
                        if (package.TryGetProperty("version", out var versionElement))
                        {
                            var raw = versionElement.GetString() ?? "";
                            var normalized = raw.TrimStart('v', 'V');
                            var major = ParseMajor(normalized);
                            if (!string.IsNullOrWhiteSpace(normalized))
                                return (normalized, major);
                        }
                    }
                }
            }
            catch
            {
                // composer.lock ilegible: se intenta con composer.json.
            }
        }

        // 2) Restricción declarada en composer.json.
        var composerPath = Path.Combine(root, "composer.json");
        if (File.Exists(composerPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(composerPath));
                if (doc.RootElement.TryGetProperty("require", out var require) &&
                    require.ValueKind == JsonValueKind.Object &&
                    require.TryGetProperty("laravel/framework", out var constraint) &&
                    constraint.ValueKind == JsonValueKind.String)
                {
                    var raw = constraint.GetString() ?? "";
                    var major = ParseMajor(raw);
                    return (raw, major);
                }
            }
            catch
            {
                // composer.json ilegible.
            }
        }

        if (File.Exists(Path.Combine(root, "artisan")))
            return ("desconocida", null);

        return (null, null);
    }

    private static int? ParseMajor(string value)
    {
        var match = Regex.Match(value, @"(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out var major) ? major : null;
    }

    private static void AppendLaravelRules(StringBuilder sb, (string? Version, int? Major) version)
    {
        if (version.Version is null)
            return;

        sb.AppendLine();
        sb.AppendLine($"### Reglas por versión de Laravel (detectada: {version.Version})");

        switch (version.Major)
        {
            case >= 12:
                sb.AppendLine("- Estructura: bootstrap/app.php con withRouting / withMiddleware / withExceptions; no existen app/Http/Kernel.php ni app/Exceptions/Handler.php.");
                sb.AppendLine("- Proveedores: se registran en bootstrap/providers.php, no en config/app.php.");
                sb.AppendLine("- Rutas: web en routes/web.php; API en routes/api.php activada desde withRouting(api: ...); comandos/consola en routes/console.php.");
                sb.AppendLine("- Modelos: casts con método casts() y asignación masiva con $fillable; respeta el estilo del modelo existente.");
                break;
            case 11:
                sb.AppendLine("- Estructura: bootstrap/app.php con withRouting / withMiddleware / withExceptions; no existen app/Http/Kernel.php ni app/Exceptions/Handler.php.");
                sb.AppendLine("- Proveedores: se registran en bootstrap/providers.php, no en config/app.php.");
                sb.AppendLine("- Rutas: web en routes/web.php; API en routes/api.php activada desde withRouting(api: ...); consola en routes/console.php.");
                sb.AppendLine("- Modelos: casts con método casts() y asignación masiva con $fillable; respeta el estilo del modelo existente.");
                break;
            case 10:
                sb.AppendLine("- Estructura: app/Http/Kernel.php define middleware y grupos; app/Providers/RouteServiceProvider.php carga las rutas; app/Exceptions/Handler.php gestiona excepciones.");
                sb.AppendLine("- Proveedores: config/app.php (sección providers).");
                sb.AppendLine("- Rutas: web en routes/web.php; API con prefijo 'api' en RouteServiceProvider (routes/api.php).");
                sb.AppendLine("- Modelos: casts con propiedad $casts y asignación masiva con $fillable; evita sintaxis exclusiva de Laravel 11+.");
                break;
            case 9:
                sb.AppendLine("- Estructura: app/Http/Kernel.php, app/Providers/RouteServiceProvider.php y app/Exceptions/Handler.php.");
                sb.AppendLine("- Proveedores: config/app.php (sección providers).");
                sb.AppendLine("- Rutas: web en routes/web.php; API con prefijo 'api' en RouteServiceProvider (routes/api.php).");
                sb.AppendLine("- Modelos: casts con propiedad $casts; PHP 8.0+.");
                break;
            case 8:
                sb.AppendLine("- Estructura: app/Http/Kernel.php, app/Providers/RouteServiceProvider.php y app/Exceptions/Handler.php.");
                sb.AppendLine("- Proveedores: config/app.php (sección providers).");
                sb.AppendLine("- Modelos: viven en app/Models con namespace App\\Models; casts con $casts.");
                sb.AppendLine("- Rutas: web en routes/web.php; API con prefijo 'api' en RouteServiceProvider (routes/api.php).");
                break;
            default:
                sb.AppendLine("- Estructura clásica: app/Http/Kernel.php, app/Providers/RouteServiceProvider.php y app/Exceptions/Handler.php.");
                sb.AppendLine("- Proveedores: config/app.php (sección providers).");
                sb.AppendLine("- Modelos anteriores a Laravel 8 suelen estar en app/ (namespace App), no en app/Models; casts con $casts o $dates.");
                sb.AppendLine("- Rutas: web en routes/web.php; API con prefijo 'api' en RouteServiceProvider (routes/api.php).");
                break;
        }
    }

    private static bool AppendModelRelations(StringBuilder sb, string root)
    {
        var modelsDir = Path.Combine(root, "app", "Models");
        if (!Directory.Exists(modelsDir))
            return false;

        var lines = new List<string>();
        foreach (var file in SafeEnumeratePhp(modelsDir))
        {
            var relative = Platform.PathResolver.ToRelative(root, file).Replace('\\', '/');
            if (HasSkippedSegment(relative))
                continue;

            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch
            {
                continue;
            }

            var relations = new List<string>();
            foreach (Match match in RelationRegex.Matches(text))
            {
                var type = match.Groups["type"].Value;
                var target = match.Groups["target"].Success ? match.Groups["target"].Value : match.Groups["quoted"].Value;
                target = target.Split('\\').LastOrDefault() ?? target;
                if (target.Length == 0)
                    continue;

                var label = $"{type} {target}";
                if (!relations.Contains(label, StringComparer.OrdinalIgnoreCase))
                    relations.Add(label);
            }

            if (relations.Count == 0)
                continue;

            var model = Path.GetFileNameWithoutExtension(file);
            lines.Add($"- {model}: {string.Join(", ", relations.Take(12))}");
        }

        if (lines.Count == 0)
            return false;

        sb.AppendLine();
        sb.AppendLine("### Relaciones entre modelos (declaradas con $this->...)");
        foreach (var line in lines.Take(50))
            sb.AppendLine(line);
        if (lines.Count > 50)
            sb.AppendLine($"- … y {lines.Count - 50} modelos más");
        return true;
    }

    private static bool AppendRouteDetails(StringBuilder sb, string root)
    {
        var routesDir = Path.Combine(root, "routes");
        if (!Directory.Exists(routesDir))
            return false;

        var lines = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(routesDir, "*.php", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string text;
                try
                {
                    text = File.ReadAllText(file);
                }
                catch
                {
                    continue;
                }

                var routeFile = Path.GetFileName(file);
                foreach (Match match in RouteRegex.Matches(text))
                {
                    var verb = match.Groups["verb"].Value.ToUpperInvariant();
                    var uri = "/" + match.Groups["uri"].Value.TrimStart('/');
                    var controller = match.Groups["ctrl"].Value.Split('\\').LastOrDefault() ?? match.Groups["ctrl"].Value;
                    var action = match.Groups["action"].Success ? match.Groups["action"].Value : "";
                    var target = string.IsNullOrWhiteSpace(action) ? controller : $"{controller}@{action}";
                    var line = verb is "RESOURCE" or "APIRESOURCE"
                        ? $"- {verb} {uri} → {target}"
                        : $"- {verb} {uri} → {target}";
                    if (!lines.Contains(line, StringComparer.Ordinal))
                        lines.Add(line);
                }
            }
        }
        catch
        {
            // Si alguna ruta no se puede leer, se devuelve lo detectado.
        }

        if (lines.Count == 0)
            return false;

        sb.AppendLine();
        sb.AppendLine("### Rutas detectadas (literales, sin resolver prefijos de grupo)");
        foreach (var line in lines.Take(80))
            sb.AppendLine(line);
        if (lines.Count > 80)
            sb.AppendLine($"- … y {lines.Count - 80} rutas más");
        return true;
    }

    private static bool AppendControllerActions(StringBuilder sb, string root)
    {
        var controllersDir = Path.Combine(root, "app", "Http", "Controllers");
        if (!Directory.Exists(controllersDir))
            return false;

        var lines = new List<string>();
        foreach (var file in SafeEnumeratePhp(controllersDir))
        {
            var relative = Platform.PathResolver.ToRelative(root, file).Replace('\\', '/');
            if (HasSkippedSegment(relative))
                continue;

            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch
            {
                continue;
            }

            var actions = new List<string>();
            foreach (Match match in PublicMethodRegex.Matches(text))
            {
                var name = match.Groups["name"].Value;
                if (name.StartsWith("__", StringComparison.Ordinal))
                    continue;
                if (!actions.Contains(name, StringComparer.Ordinal))
                    actions.Add(name);
            }

            if (actions.Count == 0)
                continue;

            var controller = Path.GetFileNameWithoutExtension(file);
            var suffix = actions.Count > 12 ? $" (+{actions.Count - 12})" : "";
            lines.Add($"- {controller}: {string.Join(", ", actions.Take(12))}{suffix}");
        }

        if (lines.Count == 0)
            return false;

        sb.AppendLine();
        sb.AppendLine("### Acciones públicas de controladores");
        foreach (var line in lines.Take(40))
            sb.AppendLine(line);
        if (lines.Count > 40)
            sb.AppendLine($"- … y {lines.Count - 40} controladores más");
        return true;
    }

    private static IEnumerable<string> SafeEnumeratePhp(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*.php", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static void AppendComposerDependencies(StringBuilder sb, string root)
    {
        var path = Path.Combine(root, "composer.json");
        if (!File.Exists(path))
            return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var packages = new List<string>();
            foreach (var section in new[] { "require", "require-dev" })
            {
                if (!doc.RootElement.TryGetProperty(section, out var deps) || deps.ValueKind != JsonValueKind.Object)
                    continue;

                foreach (var property in deps.EnumerateObject())
                {
                    if (property.Name.Equals("php", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (property.Value.ValueKind == JsonValueKind.String)
                        packages.Add($"{property.Name} {property.Value.GetString()}");
                }
            }

            if (packages.Count == 0)
                return;

            sb.AppendLine();
            sb.AppendLine("Dependencias declaradas (composer.json):");
            foreach (var package in packages.Take(25))
                sb.AppendLine($"- {package}");
            if (packages.Count > 25)
                sb.AppendLine($"- … y {packages.Count - 25} más");
        }
        catch
        {
            // composer.json ilegible: el resto del mapa sigue siendo válido.
        }
    }

    private static void AppendConvention(StringBuilder sb, string root, string label, string relativeDir)
    {
        var full = Path.Combine(root, relativeDir.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(full))
            return;

        var count = CountFiles(full, null);
        sb.AppendLine($"- {label}: sí ({count} archivo{(count == 1 ? "" : "s")})");
    }

    private static bool AppendFiles(
        StringBuilder sb,
        string root,
        string title,
        string relativeDir,
        string[] suffixes,
        bool recursive)
    {
        var files = ListFiles(root, relativeDir, suffixes, recursive);
        if (files.Count == 0)
            return false;

        AppendSection(sb, title, files, files.Count);
        return true;
    }

    private static bool AppendCountedFiles(
        StringBuilder sb,
        string root,
        string title,
        string relativeDir,
        string[] suffixes,
        bool recursive)
    {
        var files = ListFiles(root, relativeDir, suffixes, recursive);
        if (files.Count == 0)
            return false;

        AppendSection(sb, $"{title} ({files.Count})", files, files.Count);
        return true;
    }

    private static void AppendSection(StringBuilder sb, string title, IReadOnlyList<string> files, int total)
    {
        sb.AppendLine();
        sb.AppendLine($"### {title}");
        foreach (var file in files.Take(MaxPerSection))
            sb.AppendLine($"- {file}");
        if (total > MaxPerSection)
            sb.AppendLine($"- … y {total - MaxPerSection} más");
    }

    private static List<string> ListFiles(string root, string relativeDir, string[] suffixes, bool recursive)
    {
        var fullDir = Path.Combine(root, relativeDir.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(fullDir))
            return [];

        var results = new List<string>();
        try
        {
            var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            foreach (var file in Directory.EnumerateFiles(fullDir, "*", option))
            {
                var name = Path.GetFileName(file);
                if (!suffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (!recursive && name.StartsWith('.'))
                    continue;

                var relative = Platform.PathResolver.ToRelative(root, file).Replace('\\', '/');
                if (HasSkippedSegment(relative))
                    continue;

                results.Add(relative);
            }
        }
        catch
        {
            // Si una carpeta no se puede leer, se devuelve lo que haya.
        }

        return results
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool HasSkippedSegment(string relativePath)
    {
        return relativePath.Split('/').Any(segment => SkippedDirectories.Contains(segment));
    }

    private static int CountFiles(string directory, string? suffix)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Count(f => suffix is null || f.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return 0;
        }
    }
}
