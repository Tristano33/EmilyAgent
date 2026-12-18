using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Emily.Services.Processes;

public sealed record ProcessResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut,
    string CommandLine)
{
    public bool Success => ExitCode == 0 && !TimedOut;

    public string CombinedOutput
    {
        get
        {
            var stdout = (StdOut ?? "").Trim();
            var stderr = (StdErr ?? "").Trim();

            if (stdout.Length == 0)
                return stderr;
            if (stderr.Length == 0)
                return stdout;
            return stdout + "\n" + stderr;
        }
    }
}

public static class ProcessRunner
{
    private const int MaxCapturedChars = 40_000;

    /// <summary>Ejecuta un comando en bash (sin heredar claves de API) con timeout y captura de salida.</summary>
    public static Task<ProcessResult> RunShellAsync(
        string commandLine,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-lc");
        startInfo.ArgumentList.Add(commandLine);
        RemoveSensitiveEnvironment(startInfo);

        return RunCoreAsync(startInfo, commandLine, timeout, cancellationToken);
    }

    public static Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var args = arguments.ToList();
        var resolved = ResolveCommand(fileName);
        var executable = resolved ?? fileName;
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows() && IsBatchScript(executable))
        {
            // .cmd y .bat (npm.cmd, composer.bat) necesitan cmd.exe para ejecutarse.
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            startInfo.Arguments = BuildCmdArguments(executable, args);
        }
        else
        {
            startInfo.FileName = executable;
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);
        }

        RemoveSensitiveEnvironment(startInfo);
        ApplyEffectivePath(startInfo);

        var display = args.Count == 0 ? fileName : $"{fileName} {string.Join(' ', args)}";
        return RunCoreAsync(startInfo, display, timeout, cancellationToken);
    }

    /// <summary>Comprueba si un ejecutable existe en el PATH (o como ruta explícita).</summary>
    public static bool CommandExists(string command) => ResolveCommand(command) is not null;

    /// <summary>
    /// Resuelve un comando a la ruta completa de su ejecutable. En Windows aplica PATHEXT
    /// (.exe, .cmd, .bat...) y también consulta el PATH de usuario y de máquina del registro,
    /// por si el proceso heredó un PATH antiguo tras instalar una herramienta.
    /// </summary>
    public static string? ResolveCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var trimmed = command.Trim().Trim('"');
        if (trimmed.Length == 0)
            return null;

        if (trimmed.Contains('/') || trimmed.Contains('\\'))
            return FindExecutable(trimmed);

        foreach (var directory in EnumerateSearchDirectories())
        {
            try
            {
                var found = FindExecutable(Path.Combine(directory, trimmed));
                if (found is not null)
                    return found;
            }
            catch
            {
                // Directorio inválido en PATH: se ignora.
            }
        }

        return null;
    }

    private static string? FindExecutable(string candidate)
    {
        try
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);

            if (!OperatingSystem.IsWindows() || Path.HasExtension(candidate))
                return null;

            foreach (var extension in GetWindowsExtensions())
            {
                var withExtension = candidate + extension;
                if (File.Exists(withExtension))
                    return Path.GetFullPath(withExtension);
            }
        }
        catch
        {
            // Ruta inválida: se ignora.
        }

        return null;
    }

    private static IEnumerable<string> EnumerateSearchDirectories()
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);

        IEnumerable<string> ReadPath(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                yield break;

            foreach (var raw in value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var directory = raw.Trim().Trim('"');
                if (directory.Length > 0 && seen.Add(directory))
                    yield return directory;
            }
        }

        foreach (var directory in ReadPath(Environment.GetEnvironmentVariable("PATH")))
            yield return directory;

        if (!OperatingSystem.IsWindows())
            yield break;

        foreach (var directory in ReadPath(ReadRegistryPath(EnvironmentVariableTarget.User)))
            yield return directory;
        foreach (var directory in ReadPath(ReadRegistryPath(EnvironmentVariableTarget.Machine)))
            yield return directory;
    }

    private static string? ReadRegistryPath(EnvironmentVariableTarget target)
    {
        try
        {
            return Environment.GetEnvironmentVariable("Path", target);
        }
        catch
        {
            return null;
        }
    }

    private static string[] GetWindowsExtensions()
    {
        var value = Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(value))
            value = ".COM;.EXE;.BAT;.CMD";

        var extensions = value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(extension => extension.StartsWith('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return extensions.Length > 0 ? extensions : [".COM", ".EXE", ".BAT", ".CMD"];
    }

    private static bool IsBatchScript(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".bat", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildCmdArguments(string scriptPath, IReadOnlyList<string> args)
    {
        static string Quote(string value)
        {
            if (value.Length == 0)
                return "\"\"";
            return value.IndexOfAny([' ', '\t', '"', '&', '|', '<', '>', '^', '(', ')']) >= 0
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;
        }

        var commandLine = "\"" + scriptPath + "\"";
        if (args.Count > 0)
            commandLine += " " + string.Join(' ', args.Select(Quote));
        return "/d /s /c \"" + commandLine + "\"";
    }

    private static void ApplyEffectivePath(ProcessStartInfo startInfo)
    {
        var value = string.Join(Path.PathSeparator, EnumerateSearchDirectories());
        if (value.Length == 0)
            return;

        var existingKey = startInfo.Environment.Keys.FirstOrDefault(
            key => key.Equals("PATH", StringComparison.OrdinalIgnoreCase));
        if (existingKey is not null)
            startInfo.Environment.Remove(existingKey);
        startInfo.Environment["PATH"] = value;
    }

    private static async Task<ProcessResult> RunCoreAsync(
        ProcessStartInfo startInfo,
        string displayCommand,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo };

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new ProcessResult(-1, "", ex.Message, false, displayCommand);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // El proceso ya terminó o no se puede matar.
            }

            if (cancellationToken.IsCancellationRequested)
                throw;
        }

        string stdout = "";
        string stderr = "";
        try
        {
            stdout = await stdoutTask.ConfigureAwait(false);
        }
        catch
        {
            // Salida interrumpida.
        }

        try
        {
            stderr = await stderrTask.ConfigureAwait(false);
        }
        catch
        {
            // Salida interrumpida.
        }

        var exitCode = timedOut ? -1 : SafeExitCode(process);
        return new ProcessResult(
            exitCode,
            Truncate(stdout, MaxCapturedChars),
            Truncate(stderr, MaxCapturedChars),
            timedOut,
            displayCommand);
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static string Truncate(string value, int maxChars)
    {
        if (value.Length <= maxChars)
            return value;
        return value[..maxChars] + "\n… (salida truncada)";
    }

    private static void RemoveSensitiveEnvironment(ProcessStartInfo startInfo)
    {
        // El proceso hijo no debe recibir credenciales del proveedor LLM.
        foreach (var key in startInfo.Environment.Keys.ToList())
        {
            if (key.Contains("API_KEY", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase))
            {
                startInfo.Environment.Remove(key);
            }
        }
    }
}
