using System;
using System.IO;
using System.Text.Json;
using Emily.Services.Processes;

namespace Emily.Services.Projects;

public enum JavaScriptPackageManager
{
    Npm,
    Bun,
    Deno
}

public sealed record JavaScriptToolchain(
    JavaScriptPackageManager Manager,
    bool IsInstalled)
{
    public string Executable => Manager switch
    {
        JavaScriptPackageManager.Bun => "bun",
        JavaScriptPackageManager.Deno => "deno",
        _ => "npm"
    };

    public string RuntimeLabel => Manager switch
    {
        JavaScriptPackageManager.Bun => "Bun",
        JavaScriptPackageManager.Deno => "Deno",
        _ => "Node"
    };

    public string StackLabel => IsInstalled ? RuntimeLabel : $"{RuntimeLabel} (no instalado)";
}

/// <summary>
/// Detecta si el proyecto usa npm/Node, Bun o Deno a partir del campo
/// packageManager y de los lockfiles, y comprueba si el ejecutable existe.
/// </summary>
public static class JavaScriptToolchainDetector
{
    public static JavaScriptToolchain? Detect(string projectRoot)
    {
        var hasPackageJson = File.Exists(Path.Combine(projectRoot, "package.json"));
        var hasDenoConfig = File.Exists(Path.Combine(projectRoot, "deno.json")) ||
                            File.Exists(Path.Combine(projectRoot, "deno.jsonc"));
        var lockManager = DetectFromLockfiles(projectRoot);

        if (!hasPackageJson && !hasDenoConfig && lockManager is null)
            return null;

        var manager = ReadDeclaredPackageManager(projectRoot)
            ?? lockManager
            ?? (hasDenoConfig ? JavaScriptPackageManager.Deno : JavaScriptPackageManager.Npm);

        var toolchain = new JavaScriptToolchain(manager, false);
        return toolchain with { IsInstalled = ProcessRunner.CommandExists(toolchain.Executable) };
    }

    private static JavaScriptPackageManager? DetectFromLockfiles(string projectRoot)
    {
        bool Exists(string name) => File.Exists(Path.Combine(projectRoot, name));

        if (Exists("bun.lock") || Exists("bun.lockb"))
            return JavaScriptPackageManager.Bun;
        if (Exists("deno.lock"))
            return JavaScriptPackageManager.Deno;
        if (Exists("package-lock.json") || Exists("pnpm-lock.yaml") || Exists("yarn.lock"))
            return JavaScriptPackageManager.Npm;
        return null;
    }

    private static JavaScriptPackageManager? ReadDeclaredPackageManager(string projectRoot)
    {
        var packageJsonPath = Path.Combine(projectRoot, "package.json");
        if (!File.Exists(packageJsonPath))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("packageManager", out var value) ||
                value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var name = value.GetString()?.Trim() ?? "";
            var at = name.IndexOf('@');
            if (at > 0)
                name = name[..at];

            return name.ToLowerInvariant() switch
            {
                "bun" => JavaScriptPackageManager.Bun,
                "deno" => JavaScriptPackageManager.Deno,
                "npm" or "pnpm" or "yarn" => JavaScriptPackageManager.Npm,
                _ => null
            };
        }
        catch
        {
            // package.json corrupto: se ignora el campo packageManager.
            return null;
        }
    }
}
