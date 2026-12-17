using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Emily.Services.Projects;

/// <summary>
/// Mapa compacto del proyecto Laravel: rutas, controladores, modelos, requests, policies,
/// migraciones, vistas Vue/Blade y convenciones detectadas. Se inyecta en el prompt y en la
/// herramienta <c>mapa_proyecto</c>.
/// </summary>
public static class ProjectMap
{
    private const int MaxPerSection = 40;
    private const int MaxTotalChars = 7_000;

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

                if (!recursive && name.StartsWith('.') )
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
