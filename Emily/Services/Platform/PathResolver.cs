using System;
using System.IO;

namespace Emily.Services.Platform;

public static class PathResolver
{
    /// <summary>Expande `~` y normaliza una ruta de proyecto a ruta absoluta.</summary>
    public static string ResolveProjectPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        var value = path.Trim();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (value == "~")
            value = home;
        else if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
            value = Path.Combine(home, value[2..]);

        try
        {
            return Path.GetFullPath(value);
        }
        catch
        {
            return value;
        }
    }

    /// <summary>
    /// Resuelve una ruta relativa dentro de la raíz del proyecto, rechazando rutas absolutas
    /// o que escapen del directorio del proyecto.
    /// </summary>
    public static bool TryResolveUnderRoot(string root, string? relativePath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(root))
            return false;

        var rootFull = Path.GetFullPath(root);
        var relative = (relativePath ?? "").Trim().Replace('\\', '/').TrimStart('/');
        if (relative.Length == 0 || Path.IsPathRooted(relative))
            return false;

        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(rootFull, relative));
        }
        catch
        {
            return false;
        }

        var rootWithSeparator = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(rootWithSeparator, StringComparison.Ordinal))
            return false;

        fullPath = candidate;
        return true;
    }

    public static string ToRelative(string root, string fullPath) =>
        Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    public static bool IsInsideRoot(string root, string fullPath)
    {
        var rootFull = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(fullPath);
        var rootWithSeparator = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        return candidate.StartsWith(rootWithSeparator, StringComparison.Ordinal);
    }
}
