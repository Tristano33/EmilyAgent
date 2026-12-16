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
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);
        RemoveSensitiveEnvironment(startInfo);

        var display = args.Count == 0 ? fileName : $"{fileName} {string.Join(' ', args)}";
        return RunCoreAsync(startInfo, display, timeout, cancellationToken);
    }

    /// <summary>Comprueba si un ejecutable existe en el PATH (o como ruta explícita).</summary>
    public static bool CommandExists(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        if (command.Contains('/') || command.Contains('\\'))
            return File.Exists(command);

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory, command);
                if (File.Exists(candidate))
                    return true;
            }
            catch
            {
                // Directorio inválido en PATH: se ignora.
            }
        }

        return false;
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
