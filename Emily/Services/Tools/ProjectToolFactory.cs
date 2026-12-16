using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Emily.Models;
using Emily.Services.Changes;
using Emily.Services.Processes;
using Emily.Services.Security;
using Emily.Services.Verification;
using Microsoft.Extensions.AI;

namespace Emily.Services.Tools;

/// <summary>
/// Herramientas locales que el agente puede invocar sobre el proyecto activo:
/// lectura/búsqueda de archivos, propuesta de cambios (sin escribir hasta aprobar),
/// comandos permitidos, verificaciones y análisis de seguridad.
/// </summary>
public sealed class ProjectToolFactory : IProjectToolService
{
    private const int MaxReadChars = 30_000;
    private const int MaxListEntries = 200;
    private const int MaxSearchChars = 8_000;
    private const int MaxCommandOutputChars = 12_000;

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(15);

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".idea", ".vscode", ".next", ".nuxt",
        "vendor", "node_modules", "storage", "dist", "build", "coverage"
    };

    private static readonly HashSet<string> AllowedComposerSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "install", "update", "dump-autoload", "show", "validate", "test", "run-script", "scripts", "outdated"
    };

    private static readonly HashSet<string> AllowedNpmSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "run", "test", "audit", "ls", "outdated", "install", "ci", "--version"
    };

    private static readonly HashSet<string> AllowedGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "diff", "log", "branch", "show", "rev-parse", "ls-files"
    };

    private static readonly string[] BlockedArguments =
    [
        "migrate:fresh", "migrate:reset", "db:wipe"
    ];

    private static readonly char[] DisallowedShellCharacters =
    [
        ';', '&', '|', '$', '>', '<', '`', '\n', '\r', '(', ')', '{', '}', '[', ']', '\'', '"', '\\'
    ];

    private readonly IChangeProposalService _changes;
    private readonly IVerificationService _verifications;
    private readonly ISecurityScanner _security;

    public ProjectToolFactory(
        IChangeProposalService changes,
        IVerificationService verifications,
        ISecurityScanner security)
    {
        _changes = changes;
        _verifications = verifications;
        _security = security;
    }

    public IReadOnlyList<McpToolInfo> GetBuiltInToolInfos() =>
    [
        new McpToolInfo("leer_archivo", "lee un archivo de texto del proyecto", true, "local"),
        new McpToolInfo("listar_archivos", "lista archivos del árbol del proyecto", true, "local"),
        new McpToolInfo("buscar_patron", "busca un patrón de texto (ripgrep)", true, "local"),
        new McpToolInfo("proponer_cambio", "propone un cambio pendiente de aprobación", true, "local"),
        new McpToolInfo("proponer_cambios", "propone varios archivos agrupados como un conjunto de cambios", true, "local"),
        new McpToolInfo("ejecutar_comando", "ejecuta comandos permitidos (Laravel, npm, Pint, PHPStan, git)", true, "local"),
        new McpToolInfo("ejecutar_verificacion", "ejecuta las verificaciones detectadas", true, "local"),
        new McpToolInfo("analizar_seguridad", "analiza riesgos OWASP del proyecto", true, "local")
    ];

    public IReadOnlyList<AITool> CreateTools(Project project)
    {
        var root = Platform.PathResolver.ResolveProjectPath(project.Path);

        AITool[] tools =
        [
            AIFunctionFactory.Create(
                (string ruta) => ReadFile(root, ruta),
                "leer_archivo",
                "Lee un archivo de texto del proyecto. 'ruta' es relativa a la raíz del proyecto."),
            AIFunctionFactory.Create(
                (string subcarpeta = "") => ListFiles(root, subcarpeta),
                "listar_archivos",
                "Lista archivos del proyecto bajo una subcarpeta relativa. Usa '' para listar desde la raíz."),
            AIFunctionFactory.Create(
                (string patron, string extension = "", CancellationToken cancellationToken = default) =>
                    SearchAsync(root, patron, extension, cancellationToken),
                "buscar_patron",
                "Busca un patrón de texto en los archivos del proyecto. 'extension' opcional, por ejemplo php, vue o vacío para todas."),
            AIFunctionFactory.Create(
                (string ruta, string contenido, string nota = "") =>
                    ProposeChange(project, root, ruta, contenido, nota),
                "proponer_cambio",
                "Propone crear o modificar un archivo del proyecto. 'ruta' es relativa a la raíz, 'contenido' es el texto COMPLETO del archivo nuevo (no un fragmento ni un diff) y 'nota' resume el motivo del cambio. No escribe en disco hasta que el usuario lo apruebe."),
            AIFunctionFactory.Create(
                (string resumen, string archivos) =>
                    ProposeChanges(project, root, resumen, archivos),
                "proponer_cambios",
                "Propone un conjunto de cambios sobre varios archivos del proyecto en una sola llamada; los archivos quedan apilados como un grupo con un resumen. 'resumen' explica el objetivo del conjunto. 'archivos' es un array JSON de objetos con 'ruta' (relativa a la raíz), 'contenido' (texto COMPLETO del archivo nuevo) y 'nota' (motivo del cambio de ese archivo): [{\"ruta\":\"app/Models/Order.php\",\"contenido\":\"...\",\"nota\":\"...\"}]. No escribe en disco hasta que el usuario lo apruebe."),
            AIFunctionFactory.Create(
                (string comando, CancellationToken cancellationToken = default) =>
                    RunCommandAsync(root, comando, cancellationToken),
                "ejecutar_comando",
                "Ejecuta un comando permitido del proyecto (php artisan, composer, npm run, pint, phpstan, git de solo lectura, rg)."),
            AIFunctionFactory.Create(
                async (string nombre = "", CancellationToken cancellationToken = default) =>
                    await RunVerificationAsync(project, nombre, cancellationToken),
                "ejecutar_verificacion",
                "Ejecuta las verificaciones detectadas del proyecto (Pint, PHPStan, artisan test, scripts npm, npm audit). 'nombre' opcional para filtrar."),
            AIFunctionFactory.Create(
                (CancellationToken cancellationToken = default) =>
                    AnalyzeSecurity(project, cancellationToken),
                "analizar_seguridad",
                "Analiza el proyecto en busca de riesgos OWASP (SQL raw, XSS, mass assignment, eval, unserialize, etc.).")
        ];

        return tools;
    }

    private static string ReadFile(string root, string ruta)
    {
        if (!Platform.PathResolver.TryResolveUnderRoot(root, ruta, out var fullPath))
            return $"Error: ruta no válida dentro del proyecto: {ruta}";

        if (!File.Exists(fullPath))
            return $"Error: el archivo no existe: {ruta}";

        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > MaxReadChars * 4)
            {
                // Aun siendo grande, se lee y se trunca para no volcar archivos enormes.
            }

            var content = File.ReadAllText(fullPath);
            if (content.Contains('\0'))
                return $"Error: el archivo parece binario: {ruta}";

            if (content.Length > MaxReadChars)
                content = content[..MaxReadChars] + "\n… (contenido truncado)";

            return content;
        }
        catch (Exception ex)
        {
            return $"Error al leer {ruta}: {ex.Message}";
        }
    }

    private static string ListFiles(string root, string subcarpeta)
    {
        if (!Directory.Exists(root))
            return "Error: la carpeta del proyecto no existe.";

        var start = root;
        if (!string.IsNullOrWhiteSpace(subcarpeta))
        {
            if (!Platform.PathResolver.TryResolveUnderRoot(root, subcarpeta, out var resolved) ||
                !Directory.Exists(resolved))
            {
                return $"Error: subcarpeta no válida: {subcarpeta}";
            }

            start = resolved;
        }

        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(start);

        while (pending.Count > 0 && results.Count < MaxListEntries)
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

            foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
            {
                if (results.Count >= MaxListEntries)
                    break;
                results.Add(Platform.PathResolver.ToRelative(root, file));
            }

            foreach (var sub in subdirectories.OrderByDescending(d => d, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.') || SkippedDirectories.Contains(name))
                    continue;
                pending.Push(sub);
            }
        }

        if (results.Count == 0)
            return "Sin archivos.";

        var sb = new StringBuilder();
        sb.AppendLine(string.Join('\n', results));
        if (results.Count >= MaxListEntries)
            sb.AppendLine($"… (lista truncada a {MaxListEntries} archivos)");
        return sb.ToString().TrimEnd();
    }

    private static async Task<string> SearchAsync(string root, string patron, string extension, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(patron))
            return "Error: indica un patrón a buscar.";

        if (!Directory.Exists(root))
            return "Error: la carpeta del proyecto no existe.";

        if (ProcessRunner.CommandExists("rg"))
        {
            var args = new List<string>
            {
                "-n", "--no-heading", "--color", "never", "--max-count", "5",
                "-e", patron
            };

            var ext = NormalizeExtension(extension);
            if (ext.Length > 0)
            {
                args.Add("-g");
                args.Add("*." + ext);
            }

            args.Add("--");
            args.Add(".");

            var result = await ProcessRunner.RunAsync("rg", args, root, SearchTimeout, cancellationToken)
                .ConfigureAwait(false);

            if (result.ExitCode == 1 && !result.TimedOut)
                return "Sin coincidencias.";

            if (result.Success)
            {
                var output = result.StdOut.Trim();
                return output.Length > MaxSearchChars
                    ? output[..MaxSearchChars] + "\n… (resultados truncados)"
                    : output;
            }

            if (result.ExitCode == 2 && !string.IsNullOrWhiteSpace(result.StdErr))
                return $"Error de búsqueda: {result.StdErr.Trim()}";
        }

        return SearchWithDotNet(root, patron, extension, cancellationToken);
    }

    private static string SearchWithDotNet(string root, string patron, string extension, CancellationToken cancellationToken)
    {
        Regex regex;
        try
        {
            regex = new Regex(patron, RegexOptions.Compiled | RegexOptions.IgnoreCase);
        }
        catch (Exception ex)
        {
            return $"Error: patrón inválido: {ex.Message}";
        }

        var ext = NormalizeExtension(extension);
        var sb = new StringBuilder();
        var matches = 0;

        foreach (var file in EnumerateProjectFiles(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ext.Length > 0 && !file.EndsWith("." + ext, StringComparison.OrdinalIgnoreCase))
                continue;

            string[] lines;
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 512_000)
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
                if (!regex.IsMatch(lines[i]))
                    continue;

                sb.Append(relative).Append(':').Append(i + 1).Append(':').AppendLine(lines[i]);
                matches++;
                if (matches >= 100 || sb.Length > MaxSearchChars)
                    return sb.ToString().TrimEnd() + "\n… (resultados truncados)";
            }
        }

        return matches == 0 ? "Sin coincidencias." : sb.ToString().TrimEnd();
    }

    private static IEnumerable<string> EnumerateProjectFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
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
                yield return file;

            foreach (var sub in subdirectories)
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.') || SkippedDirectories.Contains(name))
                    continue;
                pending.Push(sub);
            }
        }
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return "";
        var ext = extension.Trim();
        while (ext.StartsWith('*') || ext.StartsWith('.'))
            ext = ext[1..];
        return ext;
    }

    private string ProposeChange(Project project, string root, string ruta, string contenido, string nota)
    {
        try
        {
            var proposal = _changes.Propose(project.Id, root, ruta, contenido ?? "", nota);
            return $"Cambio propuesto {proposal.Id} para {proposal.FilePath} (+{proposal.AddedLines} −{proposal.RemovedLines}). " +
                   "Estado: pendiente de aprobación del usuario. El archivo todavía no se ha modificado.";
        }
        catch (Exception ex)
        {
            return $"Error al proponer cambio: {ex.Message}";
        }
    }

    private static readonly JsonSerializerOptions ToolJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed class ProposedFileDto
    {
        public string? Ruta { get; set; }
        public string? Contenido { get; set; }
        public string? Nota { get; set; }
    }

    private string ProposeChanges(Project project, string root, string resumen, string archivos)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(archivos))
                return "Error: indica al menos un archivo en 'archivos' (array JSON con ruta, contenido y nota).";

            List<ProposedFileDto>? items;
            try
            {
                using var document = JsonDocument.Parse(archivos);
                var array = document.RootElement;
                if (array.ValueKind == JsonValueKind.Object && array.TryGetProperty("archivos", out var nested))
                    array = nested;

                if (array.ValueKind != JsonValueKind.Array)
                    return "Error: 'archivos' debe ser un array JSON de objetos con ruta, contenido y nota.";

                items = JsonSerializer.Deserialize<List<ProposedFileDto>>(array.GetRawText(), ToolJsonOptions);
            }
            catch (JsonException ex)
            {
                return $"Error: JSON inválido en 'archivos': {ex.Message}";
            }

            if (items is null || items.Count == 0)
                return "Error: 'archivos' está vacío.";

            var drafts = items
                .Select(item => new ChangeProposalDraft(item.Ruta ?? "", item.Contenido ?? "", item.Nota))
                .ToList();

            var created = _changes.ProposeBatch(project.Id, root, drafts, resumen);
            var first = created[0];
            var sb = new StringBuilder();

            if (first.GroupId.Length > 0)
            {
                var added = created.Sum(p => p.AddedLines);
                var removed = created.Sum(p => p.RemovedLines);
                sb.AppendLine($"Conjunto de cambios {first.GroupId} propuesto ({created.Count} archivos, +{added} −{removed}).");
            }
            else
            {
                sb.AppendLine($"Cambio propuesto {first.Id} para {first.FilePath} (+{first.AddedLines} −{first.RemovedLines}).");
            }

            foreach (var proposal in created)
                sb.AppendLine($"- {proposal.Id} {proposal.FilePath} (+{proposal.AddedLines} −{proposal.RemovedLines})");

            sb.Append("Estado: pendiente de aprobación del usuario. Ningún archivo se ha modificado todavía.");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"Error al proponer cambios: {ex.Message}";
        }
    }

    private static async Task<string> RunCommandAsync(string root, string comando, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(comando))
            return "Error: comando vacío.";

        if (!Directory.Exists(root))
            return "Error: la carpeta del proyecto no existe.";

        if (comando.IndexOfAny(DisallowedShellCharacters) >= 0)
            return "Error: el comando contiene caracteres no permitidos (metacaracteres de shell).";

        var tokens = comando.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return "Error: comando vacío.";

        foreach (var token in tokens)
        {
            if (token.Contains("..") || token.StartsWith('/') || token.StartsWith('~'))
                return $"Error: argumento no permitido: {token}";

            if (BlockedArguments.Any(blocked => token.Contains(blocked, StringComparison.OrdinalIgnoreCase)))
                return $"Error: comando bloqueado por política de seguridad: {token}";
        }

        var validation = ValidateCommand(tokens);
        if (validation.Error is not null)
            return $"Error: {validation.Error}";

        if (!ProcessRunner.CommandExists(validation.FileName!))
            return $"Error: el comando '{validation.FileName}' no está disponible en el PATH.";

        var result = await ProcessRunner.RunAsync(
            validation.FileName!,
            validation.Arguments,
            root,
            CommandTimeout,
            cancellationToken).ConfigureAwait(false);

        return FormatCommandResult(comando, result);
    }

    private sealed record CommandValidation(string? FileName, IReadOnlyList<string> Arguments, string? Error);

    private static CommandValidation ValidateCommand(string[] tokens)
    {
        var head = tokens[0];
        var rest = tokens.Skip(1).ToList();

        if (head.Equals("php", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Count == 0)
                return new(null, [], "uso: php artisan <comando> | php vendor/bin/pint | php vendor/bin/phpstan");

            var script = rest[0];
            if (script.Equals("artisan", StringComparison.OrdinalIgnoreCase) ||
                script.Equals("vendor/bin/pint", StringComparison.OrdinalIgnoreCase) ||
                script.Equals("vendor/bin/phpstan", StringComparison.OrdinalIgnoreCase))
            {
                return new("php", rest, null);
            }

            return new(null, [], $"script PHP no permitido: {script}");
        }

        if (head.Equals("vendor/bin/pint", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("vendor/bin/phpstan", StringComparison.OrdinalIgnoreCase))
        {
            // Se ejecuta mediante php para no depender del bit de ejecución del archivo.
            return new("php", tokens.ToList(), null);
        }

        if (head.Equals("composer", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Count == 0 || !AllowedComposerSubcommands.Contains(rest[0]))
                return new(null, [], $"subcomando de composer no permitido: {(rest.Count > 0 ? rest[0] : "(vacío)")}");
            return new("composer", rest, null);
        }

        if (head.Equals("npm", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Count == 0 || !AllowedNpmSubcommands.Contains(rest[0]))
                return new(null, [], $"subcomando de npm no permitido: {(rest.Count > 0 ? rest[0] : "(vacío)")}");
            return new("npm", rest, null);
        }

        if (head.Equals("git", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Count == 0 || !AllowedGitSubcommands.Contains(rest[0]))
                return new(null, [], $"subcomando de git no permitido (solo lectura): {(rest.Count > 0 ? rest[0] : "(vacío)")}");
            return new("git", rest, null);
        }

        if (head.Equals("rg", StringComparison.OrdinalIgnoreCase))
            return new("rg", rest, null);

        return new(null, [], $"comando no permitido: {head}");
    }

    private static string FormatCommandResult(string comando, ProcessResult result)
    {
        var sb = new StringBuilder();
        sb.Append("$ ").AppendLine(comando);

        if (result.TimedOut)
        {
            sb.AppendLine("! tiempo agotado");
        }
        else if (!result.Success)
        {
            sb.Append("! salida ").AppendLine(result.ExitCode.ToString());
        }

        var output = result.CombinedOutput;
        if (output.Length == 0)
            output = "(sin salida)";
        else if (output.Length > MaxCommandOutputChars)
            output = output[..MaxCommandOutputChars] + "\n… (salida truncada)";

        sb.Append(output);
        return sb.ToString();
    }

    private async Task<string> RunVerificationAsync(Project project, string nombre, CancellationToken cancellationToken)
    {
        try
        {
            var checks = await _verifications.RunAsync(project, string.IsNullOrWhiteSpace(nombre) ? null : nombre, cancellationToken)
                .ConfigureAwait(false);
            if (checks.Count == 0)
                return "Sin verificaciones detectadas para este proyecto.";

            return string.Join('\n', checks.Select(c => $"- {c.Name}: {c.Result}"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Error al ejecutar verificaciones: {ex.Message}";
        }
    }

    private string AnalyzeSecurity(Project project, CancellationToken cancellationToken)
    {
        try
        {
            var findings = _security.Scan(project, cancellationToken);
            if (findings.Count == 0)
                return "Sin hallazgos de seguridad.";

            return string.Join('\n', findings.Select(f => $"[{f.Severity}] {f.Title} ({f.Location})"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Error al analizar seguridad: {ex.Message}";
        }
    }
}
