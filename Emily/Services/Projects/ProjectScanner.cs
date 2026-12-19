using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Emily.Models;
using Emily.Services.Processes;

namespace Emily.Services.Projects;

/// <summary>Detecta stack, versiones y rama de un proyecto Laravel/Inertia/Vue/Livewire en disco.</summary>
public static class ProjectScanner
{
    public static Project Scan(string path, string? forcedId = null, string? forcedName = null)
    {
        var fullPath = Platform.PathResolver.ResolveProjectPath(path);
        if (!Directory.Exists(fullPath))
            throw new InvalidOperationException($"La carpeta del proyecto no existe: {path}");

        var trimmedPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var folderName = Path.GetFileName(trimmedPath);
        var name = string.IsNullOrWhiteSpace(forcedName)
            ? (string.IsNullOrWhiteSpace(folderName) ? "proyecto" : folderName)
            : forcedName!;
        var id = string.IsNullOrWhiteSpace(forcedId) ? Slugify(name) : forcedId!;

        string? laravelVersion = null;
        string? phpVersion = null;
        string? inertiaServerVersion = null;
        string? livewireVersion = null;

        var composerPath = Path.Combine(trimmedPath, "composer.json");
        if (File.Exists(composerPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(composerPath));
                var root = doc.RootElement;
                laravelVersion = ExtractVersion(GetSection(root, "require", "laravel/framework"));
                phpVersion = ExtractVersion(GetSection(root, "require", "php"));
                inertiaServerVersion = ExtractVersion(GetSection(root, "require", "inertiajs/inertia-laravel"));
                livewireVersion = ExtractVersion(GetSection(root, "require", "livewire/livewire"));
            }
            catch
            {
                // composer.json corrupto: se ignora.
            }
        }

        // Las versiones reales instaladas mandan sobre las restricciones de composer.json.
        var installed = ReadInstalledComposerVersions(trimmedPath);
        if (installed.TryGetValue("laravel/framework", out var installedLaravel))
            laravelVersion = installedLaravel;
        if (installed.TryGetValue("inertiajs/inertia-laravel", out var installedInertia))
            inertiaServerVersion = installedInertia;
        if (installed.TryGetValue("livewire/livewire", out var installedLivewire))
            livewireVersion = installedLivewire;

        var installedPhp = ReadInstalledPhpVersion();
        if (!string.IsNullOrWhiteSpace(installedPhp))
            phpVersion = installedPhp;

        string? vueVersion = null;
        string? inertiaClientVersion = null;
        string? livewireClientVersion = null;
        var packagePath = Path.Combine(trimmedPath, "package.json");
        if (File.Exists(packagePath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(packagePath));
                var root = doc.RootElement;
                vueVersion = ExtractVersion(GetSection(root, "dependencies", "vue"))
                    ?? ExtractVersion(GetSection(root, "devDependencies", "vue"));
                inertiaClientVersion = ExtractVersion(GetSection(root, "dependencies", "@inertiajs/vue3"))
                    ?? ExtractVersion(GetSection(root, "dependencies", "@inertiajs/vue"));
                livewireClientVersion = ExtractVersion(GetSection(root, "dependencies", "livewire"))
                    ?? ExtractVersion(GetSection(root, "devDependencies", "livewire"));
            }
            catch
            {
                // package.json corrupto: se ignora.
            }
        }

        if (laravelVersion is null && File.Exists(Path.Combine(trimmedPath, "artisan")))
            laravelVersion = "";

        var inertiaVersion = CombineVersions(inertiaServerVersion, inertiaClientVersion);
        var livewire = livewireClientVersion ?? livewireVersion;
        var branch = ReadGitBranch(trimmedPath);

        var stack = new List<string>();
        if (laravelVersion is not null)
            stack.Add(laravelVersion.Length == 0 ? "Laravel" : $"Laravel {laravelVersion}");
        if (phpVersion is not null)
            stack.Add($"PHP {phpVersion}");
        if (vueVersion is not null)
            stack.Add($"Vue {vueVersion}");
        if (inertiaVersion != "—")
            stack.Add($"Inertia {inertiaVersion}");
        if (!string.IsNullOrWhiteSpace(livewire))
            stack.Add($"Livewire {livewire}");
        var jsToolchain = JavaScriptToolchainDetector.Detect(trimmedPath);
        if (jsToolchain is not null)
            stack.Add(jsToolchain.StackLabel);
        if (File.Exists(Path.Combine(trimmedPath, "vite.config.js")) || File.Exists(Path.Combine(trimmedPath, "vite.config.ts")))
            stack.Add("Vite");
        if (stack.Count == 0)
            stack.Add("Proyecto local");

        var info = new ProjectInfo(
            string.IsNullOrEmpty(laravelVersion) ? "—" : laravelVersion!,
            phpVersion ?? "—",
            inertiaVersion,
            string.IsNullOrWhiteSpace(livewire) ? "—" : livewire!,
            branch);

        return new Project
        {
            Id = id,
            Name = name,
            Path = trimmedPath,
            Stack = stack,
            Info = info,
            Sessions = []
        };
    }

    private static string? GetSection(JsonElement root, string section, string package)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(section, out var deps) || deps.ValueKind != JsonValueKind.Object)
            return null;

        if (!deps.TryGetProperty(package, out var value) || value.ValueKind != JsonValueKind.String)
            return null;

        return value.GetString();
    }

    private static string? ExtractVersion(string? raw)
    {
        if (raw is null)
            return null;

        var match = Regex.Match(raw, @"\d+(?:\.\d+){0,2}");
        return match.Success ? match.Value : (string.IsNullOrWhiteSpace(raw) ? "" : raw.Trim());
    }

    private static string? NormalizeInstalledVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V'))
            trimmed = trimmed[1..];

        var match = Regex.Match(trimmed, @"\d+(?:\.\d+){1,2}");
        return match.Success ? match.Value : null;
    }

    /// <summary>Lee versiones reales desde vendor/composer/installed.json o composer.lock.</summary>
    private static Dictionary<string, string> ReadInstalledComposerVersions(string projectRoot)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var installedPath = Path.Combine(projectRoot, "vendor", "composer", "installed.json");
        if (File.Exists(installedPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(installedPath));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("packages", out var packages))
                    CollectPackages(packages, result);
                else
                    CollectPackages(root, result);
            }
            catch
            {
                // installed.json corrupto: se usa composer.lock.
            }
        }

        if (result.Count == 0)
        {
            var lockPath = Path.Combine(projectRoot, "composer.lock");
            if (File.Exists(lockPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(lockPath));
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("packages", out var packages))
                            CollectPackages(packages, result);
                        if (root.TryGetProperty("packages-dev", out var devPackages))
                            CollectPackages(devPackages, result);
                    }
                }
                catch
                {
                    // composer.lock corrupto: se usan las restricciones de composer.json.
                }
            }
        }

        return result;
    }

    private static void CollectPackages(JsonElement packages, Dictionary<string, string> result)
    {
        if (packages.ValueKind != JsonValueKind.Array)
            return;

        foreach (var package in packages.EnumerateArray())
        {
            if (package.ValueKind != JsonValueKind.Object)
                continue;
            if (!package.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                continue;
            if (!package.TryGetProperty("version", out var versionEl) || versionEl.ValueKind != JsonValueKind.String)
                continue;

            var name = nameEl.GetString() ?? "";
            var version = NormalizeInstalledVersion(versionEl.GetString());
            if (name.Length > 0 && version is not null)
                result[name] = version;
        }
    }

    private static readonly object InstalledPhpVersionSync = new();
    private static string? _installedPhpVersion;

    private static string? ReadInstalledPhpVersion()
    {
        if (_installedPhpVersion is not null)
            return _installedPhpVersion;

        lock (InstalledPhpVersionSync)
        {
            if (_installedPhpVersion is not null)
                return _installedPhpVersion;

            var detected = DetectInstalledPhpVersion();
            if (detected is not null)
                _installedPhpVersion = detected;
            return detected;
        }
    }

    private static string? DetectInstalledPhpVersion()
    {
        if (!ProcessRunner.CommandExists("php"))
            return null;

        try
        {
            var result = ProcessRunner.RunAsync(
                "php",
                ["-r", "echo PHP_VERSION;"],
                Environment.CurrentDirectory,
                TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

            if (!result.Success)
                return null;

            return NormalizeInstalledVersion(result.StdOut);
        }
        catch
        {
            return null;
        }
    }

    private static string CombineVersions(string? server, string? client)
    {
        var a = string.IsNullOrWhiteSpace(server) ? "—" : server!;
        var b = string.IsNullOrWhiteSpace(client) ? "—" : client!;
        if (a == "—" && b == "—")
            return "—";
        if (a == "—")
            return b;
        if (b == "—")
            return a;
        return $"{a} / {b}";
    }

    private static string ReadGitBranch(string root)
    {
        try
        {
            var headPath = Path.Combine(root, ".git", "HEAD");
            if (!File.Exists(headPath))
                return "—";

            var head = File.ReadAllText(headPath).Trim();
            const string prefix = "ref: refs/heads/";
            if (head.StartsWith(prefix, StringComparison.Ordinal))
                return head[prefix.Length..].Trim();

            return head.Length > 0 ? head[..Math.Min(7, head.Length)] : "—";
        }
        catch
        {
            return "—";
        }
    }

    public static string Slugify(string name)
    {
        var lowered = name.Trim().ToLowerInvariant();
        var chars = new List<char>(lowered.Length);
        var lastDash = false;

        foreach (var c in lowered)
        {
            if (char.IsLetterOrDigit(c))
            {
                chars.Add(c);
                lastDash = false;
            }
            else if (!lastDash && chars.Count > 0)
            {
                chars.Add('-');
                lastDash = true;
            }
        }

        while (chars.Count > 0 && chars[^1] == '-')
            chars.RemoveAt(chars.Count - 1);

        return chars.Count == 0 ? "proyecto" : new string(chars.ToArray());
    }
}
