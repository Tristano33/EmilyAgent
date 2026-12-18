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
using Emily.Services.Projects;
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
        "install", "update", "dump-autoload", "show", "validate", "test", "run-script", "scripts", "outdated", "audit"
    };

    private static readonly HashSet<string> AllowedNpmSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "run", "test", "audit", "ls", "outdated", "install", "ci", "--version"
    };

    private static readonly HashSet<string> AllowedBunSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "run", "test", "audit", "install", "ci", "outdated", "--version"
    };

    private static readonly HashSet<string> AllowedDenoSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "task", "test", "lint", "check", "info", "--version"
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
        new McpToolInfo("leer_archivo", "lee un archivo (o un rango de líneas numeradas)", true, "local"),
        new McpToolInfo("listar_archivos", "lista archivos del árbol del proyecto", true, "local"),
        new McpToolInfo("buscar_patron", "busca un patrón de texto (ripgrep)", true, "local"),
        new McpToolInfo("mapa_proyecto", "mapa y convenciones del proyecto Laravel", true, "local"),
        new McpToolInfo("proponer_cambio", "propone crear o reescribir un archivo pendiente de aprobación", true, "local"),
        new McpToolInfo("proponer_cambios", "propone varios archivos agrupados como un conjunto de cambios", true, "local"),
        new McpToolInfo("editar_archivo", "propone un cambio puntual reemplazando un fragmento exacto", true, "local"),
        new McpToolInfo("borrar_archivo", "propone eliminar un archivo pendiente de aprobación", true, "local"),
        new McpToolInfo("mover_archivo", "propone mover o renombrar un archivo (crea destino y borra origen)", true, "local"),
        new McpToolInfo("ejecutar_comando", "ejecuta comandos permitidos (Laravel, npm, bun, deno, Pint, PHPStan, git)", true, "local"),
        new McpToolInfo("ejecutar_verificacion", "ejecuta las verificaciones detectadas", true, "local"),
        new McpToolInfo("analizar_seguridad", "analiza riesgos OWASP del proyecto", true, "local")
    ];

    public IReadOnlyList<AITool> CreateTools(Project project, string? sessionId = null)
    {
        var root = Platform.PathResolver.ResolveProjectPath(project.Path);

        AITool[] tools =
        [
            AIFunctionFactory.Create(
                (string ruta, int desde = 0, int hasta = 0) => ReadFile(root, ruta, desde, hasta),
                "leer_archivo",
                "Lee un archivo de texto del proyecto con líneas numeradas. 'ruta' es relativa a la raíz. Opcionalmente 'desde' y 'hasta' (1-based) para leer solo un rango de líneas."),
            AIFunctionFactory.Create(
                (string subcarpeta = "") => ListFiles(root, subcarpeta),
                "listar_archivos",
                "Lista archivos del proyecto bajo una subcarpeta relativa. Usa '' para listar desde la raíz."),
            AIFunctionFactory.Create(
                (string patron, string extension = "", int contexto = 0, CancellationToken cancellationToken = default) =>
                    SearchAsync(root, patron, extension, contexto, cancellationToken),
                "buscar_patron",
                "Busca un patrón de texto en los archivos del proyecto. 'extension' opcional (php, vue...); 'contexto' opcional (0-5 líneas antes y después) para ver referencias con más detalle."),
            AIFunctionFactory.Create(
                () => ProjectMap.Build(root),
                "mapa_proyecto",
                "Devuelve el mapa del proyecto Laravel: rutas, controladores, modelos, Form Requests, Policies, migraciones, vistas Vue/Blade, Livewire, tests y convenciones detectadas. Úsalo antes de explorar a ciegas."),
            AIFunctionFactory.Create(
                (string ruta, string contenido, string nota = "") =>
                    ProposeChange(project, root, ruta, contenido, nota, sessionId),
                "proponer_cambio",
                "Propone crear o reescribir un archivo completo del proyecto. 'ruta' es relativa a la raíz, 'contenido' es el texto COMPLETO del archivo nuevo (no un fragmento ni un diff) y 'nota' resume el motivo. Para retoques pequeños en archivos existentes usa 'editar_archivo'. No escribe en disco hasta que el usuario lo apruebe."),
            AIFunctionFactory.Create(
                (string resumen, string archivos) =>
                    ProposeChanges(project, root, resumen, archivos, sessionId),
                "proponer_cambios",
                "Propone un conjunto de cambios sobre varios archivos en una sola llamada; quedan apilados como un grupo. 'resumen' explica el objetivo. 'archivos' es un array JSON de objetos con 'ruta' (relativa), 'contenido' (texto COMPLETO del archivo nuevo), 'nota' y opcionalmente 'borrar': true para eliminar el archivo: [{\"ruta\":\"app/Models/Order.php\",\"contenido\":\"...\",\"nota\":\"...\"}]. No escribe en disco hasta que el usuario lo apruebe."),
            AIFunctionFactory.Create(
                (string ruta, string buscar, string reemplazar, string nota = "") =>
                    EditFile(project, root, ruta, buscar, reemplazar, nota, sessionId),
                "editar_archivo",
                "Propone un cambio puntual sobre un archivo existente: reemplaza UNA coincidencia exacta de 'buscar' por 'reemplazar' y genera la propuesta con diff. 'buscar' debe aparecer una sola vez; incluye líneas de contexto si hace falta. No escribe en disco hasta que el usuario lo apruebe."),
            AIFunctionFactory.Create(
                (string ruta, string nota = "") =>
                    DeleteFile(project, root, ruta, nota, sessionId),
                "borrar_archivo",
                "Propone eliminar un archivo del proyecto (pendiente de aprobación; se guarda copia para revertir)."),
            AIFunctionFactory.Create(
                (string origen, string destino, string nota = "") =>
                    MoveFile(project, root, origen, destino, nota, sessionId),
                "mover_archivo",
                "Propone mover o renombrar un archivo: crea la copia en 'destino' y elimina 'origen' como propuestas agrupadas. Ambas rutas son relativas a la raíz."),
            AIFunctionFactory.Create(
                (string comando, CancellationToken cancellationToken = default) =>
                    RunCommandAsync(root, comando, cancellationToken),
                "ejecutar_comando",
                "Ejecuta un comando permitido del proyecto (php artisan, composer, npm run, bun run, deno task, pint, phpstan, git de solo lectura, rg)."),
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

    private static string ReadFile(string root, string ruta, int desde = 0, int hasta = 0)
    {
        if (!Platform.PathResolver.TryResolveUnderRoot(root, ruta, out var fullPath))
            return $"Error: ruta no válida dentro del proyecto: {ruta}";

        if (!File.Exists(fullPath))
            return $"Error: el archivo no existe: {ruta}";

        try
        {
            var content = File.ReadAllText(fullPath);
            if (content.Contains('\0'))
                return $"Error: el archivo parece binario: {ruta}";

            var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var total = lines.Length;
            var start = desde > 0 ? Math.Clamp(desde, 1, Math.Max(1, total)) : 1;
            var end = hasta > 0 ? Math.Clamp(hasta, start, Math.Max(1, total)) : total;

            var sb = new StringBuilder();
            for (var i = start; i <= end; i++)
            {
                var numbered = $"{i}: {lines[i - 1]}";
                if (sb.Length + numbered.Length + 1 > MaxReadChars)
                {
                    sb.AppendLine($"… (contenido truncado; total {total} líneas, pide un rango con desde/hasta)");
                    break;
                }

                sb.AppendLine(numbered);
            }

            if (desde > 0 || hasta > 0)
                sb.AppendLine($"({start}-{Math.Min(end, total)} de {total} líneas)");

            return sb.ToString().TrimEnd();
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

    private static async Task<string> SearchAsync(string root, string patron, string extension, int contexto, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(patron))
            return "Error: indica un patrón a buscar.";

        if (!Directory.Exists(root))
            return "Error: la carpeta del proyecto no existe.";

        contexto = Math.Clamp(contexto, 0, 5);

        if (ProcessRunner.CommandExists("rg"))
        {
            var args = new List<string>
            {
                "-n", "--no-heading", "--color", "never", "--max-count", "5",
                "-e", patron
            };

            if (contexto > 0)
            {
                args.Add("-C");
                args.Add(contexto.ToString());
            }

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

        return SearchWithDotNet(root, patron, extension, contexto, cancellationToken);
    }

    private static string SearchWithDotNet(string root, string patron, string extension, int contexto, CancellationToken cancellationToken)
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

                if (contexto > 0)
                {
                    var from = Math.Max(0, i - contexto);
                    var to = Math.Min(lines.Length - 1, i + contexto);
                    for (var j = from; j <= to; j++)
                        sb.Append(relative).Append(':').Append(j + 1).Append(':').AppendLine(lines[j]);
                    sb.AppendLine("--");
                }
                else
                {
                    sb.Append(relative).Append(':').Append(i + 1).Append(':').AppendLine(lines[i]);
                }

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

    private string ProposeChange(Project project, string root, string ruta, string contenido, string nota, string? sessionId)
    {
        try
        {
            var content = contenido ?? "";
            var lintError = ValidatePhpSyntax(root, ruta, content);
            if (lintError is not null)
                return lintError;

            var proposal = _changes.Propose(project.Id, root, ruta, content, nota, sessionId);
            return $"Cambio propuesto {proposal.Id} para {proposal.FilePath} (+{proposal.AddedLines} −{proposal.RemovedLines}). " +
                   "Estado: pendiente de aprobación del usuario. El archivo todavía no se ha modificado.";
        }
        catch (Exception ex)
        {
            return $"Error al proponer cambio: {ex.Message}";
        }
    }

    private string EditFile(Project project, string root, string ruta, string buscar, string reemplazar, string nota, string? sessionId)
    {
        try
        {
            if (!Platform.PathResolver.TryResolveUnderRoot(root, ruta, out var fullPath))
                return $"Error: ruta no válida dentro del proyecto: {ruta}";

            if (!File.Exists(fullPath))
                return $"Error: el archivo no existe: {ruta}. Usa proponer_cambio para crearlo.";

            if (string.IsNullOrEmpty(buscar))
                return "Error: 'buscar' no puede estar vacío.";

            var original = File.ReadAllText(fullPath);
            var first = original.IndexOf(buscar, StringComparison.Ordinal);
            if (first < 0)
                return $"Error: no se encontró el fragmento exacto en {ruta}. Lee el archivo de nuevo y copia el texto tal cual.";

            var second = original.IndexOf(buscar, first + buscar.Length, StringComparison.Ordinal);
            if (second >= 0)
                return $"Error: el fragmento aparece varias veces en {ruta}; incluye más líneas de contexto para que sea único.";

            var updated = original[..first] + (reemplazar ?? "") + original[(first + buscar.Length)..];
            if (string.Equals(updated, original, StringComparison.Ordinal))
                return "Error: el reemplazo deja el archivo igual.";

            var lintError = ValidatePhpSyntax(root, ruta, updated);
            if (lintError is not null)
                return lintError;

            var proposal = _changes.Propose(project.Id, root, ruta, updated, nota, sessionId);
            return $"Cambio propuesto {proposal.Id} para {proposal.FilePath} (+{proposal.AddedLines} −{proposal.RemovedLines}). " +
                   "Estado: pendiente de aprobación del usuario. El archivo todavía no se ha modificado.";
        }
        catch (Exception ex)
        {
            return $"Error al editar {ruta}: {ex.Message}";
        }
    }

    private string DeleteFile(Project project, string root, string ruta, string nota, string? sessionId)
    {
        try
        {
            if (!Platform.PathResolver.TryResolveUnderRoot(root, ruta, out var fullPath) || !File.Exists(fullPath))
                return $"Error: el archivo no existe o la ruta no es válida: {ruta}";

            var relative = Platform.PathResolver.ToRelative(root, fullPath);
            var created = _changes.ProposeBatch(
                project.Id,
                root,
                [new ChangeProposalDraft(relative, "", nota, IsDeletion: true)],
                sessionId: sessionId);
            var proposal = created[0];
            return $"Cambio propuesto {proposal.Id} para eliminar {proposal.FilePath} (−{proposal.RemovedLines} líneas). " +
                   "Estado: pendiente de aprobación del usuario. El archivo todavía no se ha borrado.";
        }
        catch (Exception ex)
        {
            return $"Error al proponer borrado: {ex.Message}";
        }
    }

    private string MoveFile(Project project, string root, string origen, string destino, string nota, string? sessionId)
    {
        try
        {
            if (!Platform.PathResolver.TryResolveUnderRoot(root, origen, out var originFull) || !File.Exists(originFull))
                return $"Error: el archivo origen no existe o la ruta no es válida: {origen}";

            if (!Platform.PathResolver.TryResolveUnderRoot(root, destino, out var destFull))
                return $"Error: ruta de destino no válida dentro del proyecto: {destino}";

            if (Directory.Exists(destFull))
                return $"Error: el destino es una carpeta: {destino}";

            if (File.Exists(destFull))
                return $"Error: el destino ya existe: {destino}";

            if (string.Equals(originFull, destFull, StringComparison.Ordinal))
                return "Error: origen y destino son el mismo archivo.";

            var content = File.ReadAllText(originFull);
            var originRelative = Platform.PathResolver.ToRelative(root, originFull);
            var destRelative = Platform.PathResolver.ToRelative(root, destFull);
            var note = string.IsNullOrWhiteSpace(nota) ? $"Movido desde {originRelative}" : nota;

            var created = _changes.ProposeBatch(
                project.Id,
                root,
                [
                    new ChangeProposalDraft(destRelative, content, note),
                    new ChangeProposalDraft(originRelative, "", "Eliminado al mover a " + destRelative, IsDeletion: true)
                ],
                $"Mover {originRelative} → {destRelative}",
                sessionId);

            var sb = new StringBuilder();
            sb.AppendLine($"Conjunto de cambios {created[0].GroupId} propuesto: mover {originRelative} → {destRelative}.");
            foreach (var proposal in created)
                sb.AppendLine($"- {proposal.Id} {proposal.FilePath} (+{proposal.AddedLines} −{proposal.RemovedLines})");
            sb.Append("Estado: pendiente de aprobación del usuario. Ningún archivo se ha movido todavía.");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"Error al proponer movimiento: {ex.Message}";
        }
    }

    /// <summary>Valida la sintaxis de un archivo PHP propuesto con `php -l` si PHP está disponible.</summary>
    private static string? ValidatePhpSyntax(string root, string ruta, string contenido)
    {
        if (string.IsNullOrWhiteSpace(ruta) || string.IsNullOrEmpty(contenido))
            return null;

        if (!ruta.EndsWith(".php", StringComparison.OrdinalIgnoreCase) ||
            ruta.EndsWith(".blade.php", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!ProcessRunner.CommandExists("php"))
            return null;

        var tempPath = Path.Combine(Path.GetTempPath(), $"emily_lint_{Guid.NewGuid():N}.php");
        try
        {
            File.WriteAllText(tempPath, contenido, new UTF8Encoding(false));
            var result = ProcessRunner.RunAsync(
                "php",
                ["-l", tempPath],
                Directory.Exists(root) ? root : Path.GetTempPath(),
                TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();

            if (result.TimedOut || result.Success)
                return null;

            var output = result.CombinedOutput.Trim().Replace(tempPath, ruta, StringComparison.Ordinal);
            return $"Error de sintaxis PHP en {ruta}; corrige antes de proponer: {output}";
        }
        catch
        {
            return null;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Archivo temporal: si no se puede borrar no afecta al resultado.
            }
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
        public bool? Borrar { get; set; }
    }

    private string ProposeChanges(Project project, string root, string resumen, string archivos, string? sessionId)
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
                .Select(item => new ChangeProposalDraft(item.Ruta ?? "", item.Contenido ?? "", item.Nota, item.Borrar == true))
                .ToList();

            var lintErrors = new List<string>();
            foreach (var draft in drafts)
            {
                if (draft.IsDeletion)
                    continue;

                var lintError = ValidatePhpSyntax(root, draft.FilePath, draft.Content ?? "");
                if (lintError is not null)
                    lintErrors.Add(lintError);
            }

            if (lintErrors.Count > 0)
                return string.Join('\n', lintErrors);

            var created = _changes.ProposeBatch(project.Id, root, drafts, resumen, sessionId);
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
            if (script.Equals("-l", StringComparison.OrdinalIgnoreCase))
            {
                if (rest.Count != 2 || !rest[1].EndsWith(".php", StringComparison.OrdinalIgnoreCase))
                    return new(null, [], "uso: php -l <archivo.php relativo>");
                return new("php", rest, null);
            }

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

        if (head.Equals("bun", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Count == 0 || !AllowedBunSubcommands.Contains(rest[0]))
                return new(null, [], $"subcomando de bun no permitido: {(rest.Count > 0 ? rest[0] : "(vacío)")}");
            return new("bun", rest, null);
        }

        if (head.Equals("deno", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Count == 0 || !AllowedDenoSubcommands.Contains(rest[0]))
                return new(null, [], $"subcomando de deno no permitido: {(rest.Count > 0 ? rest[0] : "(vacío)")}");
            return new("deno", rest, null);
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

            var sb = new StringBuilder();
            foreach (var finding in findings)
            {
                sb.Append('[').Append(finding.Severity).Append("] ")
                  .Append(finding.Title).Append(" (").Append(finding.Location).Append(')').AppendLine();
                if (!string.IsNullOrWhiteSpace(finding.Snippet))
                    sb.Append("  código: ").AppendLine(finding.Snippet);
                if (!string.IsNullOrWhiteSpace(finding.Remediation))
                    sb.Append("  corrección: ").AppendLine(finding.Remediation);
            }

            return sb.ToString().TrimEnd();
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
