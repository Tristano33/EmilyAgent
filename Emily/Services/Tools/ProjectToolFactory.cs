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
        "install", "update", "require", "dump-autoload", "show", "validate", "test", "run-script", "scripts", "outdated", "audit"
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
        new McpToolInfo("mover_archivo", "propone mover o renombrar un archivo o carpeta y actualiza namespaces e imports", true, "local"),
        new McpToolInfo("metricas_proyecto", "métricas estáticas del proyecto (tamaño, complejidad, duplicación, acoplamiento)", true, "local"),
        new McpToolInfo("ejecutar_comando", "ejecuta comandos permitidos (Laravel, npm, bun, deno, Pint, PHPStan, git)", true, "local"),
        new McpToolInfo("ejecutar_verificacion", "ejecuta las verificaciones detectadas", true, "local"),
        new McpToolInfo("analizar_seguridad", "analiza riesgos OWASP del proyecto", true, "local"),
        new McpToolInfo("publicar_dashboard_seguridad", "publica el informe de seguridad de la IA en el dashboard", true, "local")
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
                "Propone mover o renombrar un archivo o una carpeta completa: crea la copia en 'destino', elimina 'origen' y propone actualizar namespaces PHP e imports en los archivos que lo referencian. Ambas rutas son relativas a la raíz."),
            AIFunctionFactory.Create(
                () => ProjectMetrics.Build(root),
                "metricas_proyecto",
                "Calcula métricas estáticas del proyecto: tamaño, número de funciones/métodos, complejidad ciclomática estimada, métodos largos, duplicación de cuerpos, acoplamiento por imports y mayores archivos JS/Vue. Úsala antes de refactorizar."),
            AIFunctionFactory.Create(
                (string comando, bool confirmado = false, CancellationToken cancellationToken = default) =>
                    RunCommandAsync(root, comando, confirmado, cancellationToken),
                "ejecutar_comando",
                "Ejecuta un comando permitido del proyecto (php artisan, composer, npm run, bun run, deno task, pint, phpstan, git de solo lectura, rg). `composer require` exige confirmación explícita del usuario y el parámetro confirmado=true; devuelve el diff de composer.json y composer.lock."),
            AIFunctionFactory.Create(
                async (string nombre = "", CancellationToken cancellationToken = default) =>
                    await RunVerificationAsync(project, nombre, cancellationToken),
                "ejecutar_verificacion",
                "Ejecuta las verificaciones detectadas del proyecto (Pint, PHPStan, artisan test, scripts npm, npm audit). 'nombre' opcional para filtrar."),
            AIFunctionFactory.Create(
                (CancellationToken cancellationToken = default) =>
                    AnalyzeSecurity(project, cancellationToken),
                "analizar_seguridad",
                "Analiza el proyecto en busca de riesgos OWASP (SQL raw, XSS, mass assignment, eval, unserialize, etc.)."),
            AIFunctionFactory.Create(
                (string titulo, string resumen, string vulnerabilidades) =>
                    PublishSecurityDashboard(project, titulo, resumen, vulnerabilidades),
                "publicar_dashboard_seguridad",
                "Publica el dashboard de seguridad del proyecto con las vulnerabilidades encontradas; se guarda y se muestra en Dashboard del proyecto → pestaña «Informe IA». 'titulo' es el título del informe, 'resumen' el diagnóstico general y 'vulnerabilidades' un array JSON de objetos con 'severidad' (ALTA, MEDIA o BAJA), 'titulo', 'ubicacion', 'descripcion', 'evidencia' y 'correccion'. Ejemplo: [{\"severidad\":\"ALTA\",\"titulo\":\"SQL raw con interpolación\",\"ubicacion\":\"app/Http/Controllers/OrderController.php:42\",\"descripcion\":\"...\",\"evidencia\":\"...\",\"correccion\":\"...\"}].")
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
            var preflight = PreflightPhp(root, ruta, content);
            if (preflight.BlockingError is not null)
                return preflight.BlockingError;

            var proposal = _changes.Propose(project.Id, root, ruta, content, nota, sessionId);
            var warning = preflight.Warning is null ? "" : $" Aviso de estilo: {preflight.Warning}";
            return $"Cambio propuesto {proposal.Id} para {proposal.FilePath} (+{proposal.AddedLines} −{proposal.RemovedLines}).{warning} " +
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

            var preflight = PreflightPhp(root, ruta, updated);
            if (preflight.BlockingError is not null)
                return preflight.BlockingError;

            var proposal = _changes.Propose(project.Id, root, ruta, updated, nota, sessionId);
            var warning = preflight.Warning is null ? "" : $" Aviso de estilo: {preflight.Warning}";
            return $"Cambio propuesto {proposal.Id} para {proposal.FilePath} (+{proposal.AddedLines} −{proposal.RemovedLines}).{warning} " +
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

    private const int MaxMovedFiles = 200;
    private const int MaxReferenceUpdates = 40;
    private const int MaxReferenceFileBytes = 512_000;

    private static readonly HashSet<string> JsLikeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".ts", ".jsx", ".tsx", ".vue"
    };

    private sealed record PreflightResult(string? BlockingError, string? Warning);

    private string MoveFile(Project project, string root, string origen, string destino, string nota, string? sessionId)
    {
        try
        {
            if (!Platform.PathResolver.TryResolveUnderRoot(root, origen, out var originFull))
                return $"Error: ruta de origen no válida dentro del proyecto: {origen}";
            if (!File.Exists(originFull) && !Directory.Exists(originFull))
                return $"Error: el archivo o carpeta origen no existe: {origen}";

            if (!Platform.PathResolver.TryResolveUnderRoot(root, destino, out var destFull))
                return $"Error: ruta de destino no válida dentro del proyecto: {destino}";

            var isDirectory = Directory.Exists(originFull);
            if (string.Equals(Path.GetFullPath(originFull).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(destFull).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
            {
                return "Error: origen y destino son la misma ruta.";
            }

            if (!isDirectory)
            {
                // Mover a una carpeta existente o a una ruta terminada en '/' conserva el nombre del archivo.
                if (Directory.Exists(destFull) || destino.EndsWith('/') || destino.EndsWith('\\'))
                    destFull = Path.Combine(destFull, Path.GetFileName(originFull));

                if (Directory.Exists(destFull))
                    return $"Error: el destino es una carpeta: {destino}";
                if (File.Exists(destFull))
                    return $"Error: el destino ya existe: {destino}";

                return MoveSingleFile(project, root, originFull, destFull, nota, sessionId);
            }

            if (File.Exists(destFull))
                return $"Error: el destino ya existe como archivo: {destino}";
            if (Directory.Exists(destFull))
                return $"Error: la carpeta de destino ya existe: {destino}";

            var originNorm = Path.GetFullPath(originFull).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(destFull).StartsWith(originNorm, StringComparison.OrdinalIgnoreCase))
                return "Error: no se puede mover una carpeta dentro de sí misma.";

            return MoveDirectory(project, root, originFull, destFull, nota, sessionId);
        }
        catch (Exception ex)
        {
            return $"Error al proponer movimiento: {ex.Message}";
        }
    }

    private string MoveSingleFile(Project project, string root, string originFull, string destFull, string nota, string? sessionId)
    {
        var content = File.ReadAllText(originFull);
        var originRelative = Platform.PathResolver.ToRelative(root, originFull).Replace('\\', '/');
        var destRelative = Platform.PathResolver.ToRelative(root, destFull).Replace('\\', '/');
        var note = string.IsNullOrWhiteSpace(nota) ? $"Movido desde {originRelative}" : nota;

        var (oldFqn, newFqn, isPhp) = PhpNamespaceMapping(originRelative, destRelative, isDirectory: false);
        var updatedContent = RewriteMovedContent(content, originRelative, destRelative, isDirectory: false, oldFqn, newFqn, isPhp);

        var preflight = PreflightPhp(root, destRelative, updatedContent);
        if (preflight.BlockingError is not null)
            return preflight.BlockingError;

        var drafts = new List<ChangeProposalDraft>
        {
            new(destRelative, updatedContent, note),
            new(originRelative, "", "Eliminado al mover a " + destRelative, IsDeletion: true)
        };

        var updatedReferences = CollectReferenceUpdates(
            root,
            originRelative,
            destRelative,
            isDirectory: false,
            oldFqn,
            newFqn,
            drafts);

        return CreateMoveProposal(project, root, drafts, $"Mover {originRelative} → {destRelative}", originRelative, destRelative, sessionId, preflight.Warning);
    }

    private string MoveDirectory(Project project, string root, string originFull, string destFull, string nota, string? sessionId)
    {
        var originRelative = Platform.PathResolver.ToRelative(root, originFull).Replace('\\', '/').TrimEnd('/');
        var destRelative = Platform.PathResolver.ToRelative(root, destFull).Replace('\\', '/').TrimEnd('/');

        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(originFull);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> dirFiles;
            IEnumerable<string> dirs;
            try
            {
                dirFiles = Directory.EnumerateFiles(dir);
                dirs = Directory.EnumerateDirectories(dir);
            }
            catch
            {
                continue;
            }
            foreach (var file in dirFiles.OrderBy(f => f, StringComparer.Ordinal))
            {
                files.Add(file);
                if (files.Count > MaxMovedFiles)
                    return $"Error: la carpeta contiene más de {MaxMovedFiles} archivos; muévela en partes o usa proponer_cambios.";
            }
            foreach (var sub in dirs.OrderBy(d => d, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.') || SkippedDirectories.Contains(name))
                    continue;
                pending.Push(sub);
            }
        }

        if (files.Count == 0)
            return $"Error: la carpeta está vacía: {originRelative}";

        var (oldFqn, newFqn, isPhp) = PhpNamespaceMapping(originRelative, destRelative, isDirectory: true);
        var drafts = new List<ChangeProposalDraft>();
        var warnings = new List<string>();

        foreach (var file in files)
        {
            var suffix = Platform.PathResolver.ToRelative(originFull, file).Replace('\\', '/');
            var srcRel = originRelative + "/" + suffix;
            var dstRel = destRelative + "/" + suffix;
            var content = ReadTextFileSafe(file);
            var updated = content is null
                ? ""
                : RewriteMovedContent(content, srcRel, dstRel, isDirectory: true, oldFqn, newFqn, isPhp);

            if (content is not null)
            {
                var preflight = PreflightPhp(root, dstRel, updated);
                if (preflight.BlockingError is not null)
                    return preflight.BlockingError;
                if (preflight.Warning is not null)
                    warnings.Add($"{dstRel}: {preflight.Warning}");
            }

            drafts.Add(new ChangeProposalDraft(dstRel, updated, string.IsNullOrWhiteSpace(nota) ? $"Movido desde {srcRel}" : nota));
            drafts.Add(new ChangeProposalDraft(srcRel, "", "Eliminado al mover a " + dstRel, IsDeletion: true));
        }

        CollectReferenceUpdates(root, originRelative, destRelative, isDirectory: true, oldFqn, newFqn, drafts);

        var warning = warnings.Count > 0 ? string.Join("; ", warnings) : null;
        return CreateMoveProposal(project, root, drafts, $"Mover carpeta {originRelative} → {destRelative} ({files.Count} archivos)", originRelative, destRelative, sessionId, warning);
    }

    private string CreateMoveProposal(
        Project project,
        string root,
        List<ChangeProposalDraft> drafts,
        string summary,
        string originRelative,
        string destRelative,
        string? sessionId,
        string? styleWarning)
    {
        var created = _changes.ProposeBatch(project.Id, root, drafts, summary, sessionId);

        var sb = new StringBuilder();
        sb.AppendLine($"Conjunto de cambios {created[0].GroupId} propuesto: mover {originRelative} → {destRelative}.");
        foreach (var proposal in created)
            sb.AppendLine($"- {proposal.Id} {proposal.FilePath} (+{proposal.AddedLines} −{proposal.RemovedLines}) {proposal.Note}");
        if (styleWarning is not null)
            sb.AppendLine($"Aviso de estilo (Pint): {styleWarning}");
        sb.Append("Estado: pendiente de aprobación del usuario. Ningún archivo se ha movido todavía. Namespaces e imports se actualizan en las mismas propuestas.");
        return sb.ToString();
    }

    private static string? ReadTextFileSafe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxReferenceFileBytes)
                return null;
            var content = File.ReadAllText(path);
            return content.Contains('\0') ? null : content;
        }
        catch
        {
            return null;
        }
    }

    private static (string? OldFqn, string? NewFqn, bool IsPhp) PhpNamespaceMapping(string oldRel, string newRel, bool isDirectory)
    {
        if (isDirectory)
        {
            if (!oldRel.StartsWith("app/", StringComparison.OrdinalIgnoreCase) ||
                !newRel.StartsWith("app/", StringComparison.OrdinalIgnoreCase))
                return (null, null, false);
            var oldNs = "App\\" + oldRel[4..].Trim('/').Replace('/', '\\');
            var newNs = "App\\" + newRel[4..].Trim('/').Replace('/', '\\');
            return oldNs == newNs ? (null, null, false) : (oldNs + "\\", newNs + "\\", true);
        }

        if (!oldRel.EndsWith(".php", StringComparison.OrdinalIgnoreCase) ||
            !newRel.EndsWith(".php", StringComparison.OrdinalIgnoreCase) ||
            oldRel.EndsWith(".blade.php", StringComparison.OrdinalIgnoreCase) ||
            !oldRel.StartsWith("app/", StringComparison.OrdinalIgnoreCase) ||
            !newRel.StartsWith("app/", StringComparison.OrdinalIgnoreCase))
            return (null, null, false);

        var oldFqn = "App\\" + oldRel[4..^4].Replace('/', '\\');
        var newFqn = "App\\" + newRel[4..^4].Replace('/', '\\');
        return oldFqn == newFqn ? (null, null, false) : (oldFqn, newFqn, true);
    }

    private static string RewriteMovedContent(
        string content,
        string oldRel,
        string newRel,
        bool isDirectory,
        string? oldFqn,
        string? newFqn,
        bool isPhpMapping)
    {
        var result = content;

        if (result.EndsWith(".php", StringComparison.OrdinalIgnoreCase) || oldRel.EndsWith(".php", StringComparison.OrdinalIgnoreCase))
        {
            if (isPhpMapping && oldFqn is not null && newFqn is not null)
            {
                if (isDirectory)
                {
                    // Namespace de los archivos movidos y referencias FQN internas.
                    result = result.Replace(oldFqn, newFqn, StringComparison.Ordinal);
                }
                else
                {
                    var oldNs = oldFqn[..(oldFqn.LastIndexOf('\\') + 1)];
                    var newNs = newFqn[..(newFqn.LastIndexOf('\\') + 1)];
                    if (!oldNs.Equals(newNs, StringComparison.Ordinal))
                    {
                        result = Regex.Replace(
                            result,
                            @"(?m)^(\s*namespace\s+)" + Regex.Escape(oldNs.TrimEnd('\\')) + @"(\s*;)",
                            m => m.Groups[1].Value + newNs.TrimEnd('\\') + m.Groups[2].Value);
                    }
                    result = Regex.Replace(
                        result,
                        Regex.Escape(oldFqn) + @"(?!\w)",
                        _ => newFqn);
                }
            }
            return result;
        }

        var extension = Path.GetExtension(oldRel);
        if (JsLikeExtensions.Contains(extension))
        {
            var oldDir = PosixDir(oldRel);
            var newDir = PosixDir(newRel);
            var oldPrefix = isDirectory ? oldRel : null;
            var newPrefix = isDirectory ? newRel : null;
            result = RewriteJsRelativeImports(result, oldDir, newDir, oldPrefix, newPrefix);
        }

        return result;
    }

    private static string RewriteJsRelativeImports(
        string content,
        string oldDir,
        string newDir,
        string? oldPrefix,
        string? newPrefix)
    {
        return Regex.Replace(
            content,
            @"(?<pre>\bfrom\s+|\bimport\s*\(\s*|\brequire\s*\(\s*)(?<q>['""])(?<spec>\.\.?/[^'""]+)(?<q2>['""])",
            match =>
            {
                var spec = match.Groups["spec"].Value;
                var target = NormalizePosixPath(oldDir.Length == 0 ? spec : oldDir + "/" + spec);
                if (oldPrefix is not null && newPrefix is not null &&
                    (target == oldPrefix || target.StartsWith(oldPrefix + "/", StringComparison.Ordinal)))
                {
                    target = newPrefix + target[oldPrefix.Length..];
                }

                var relative = PosixRelative(newDir, target);
                if (relative == spec)
                    return match.Value;
                return match.Groups["pre"].Value + match.Groups["q"].Value + relative + match.Groups["q2"].Value;
            });
    }

    private static string PosixDir(string relative)
    {
        var index = relative.LastIndexOf('/');
        return index <= 0 ? "" : relative[..index];
    }

    private static string NormalizePosixPath(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>();
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(part);
        }
        return string.Join('/', stack);
    }

    private static string PosixRelative(string fromDir, string toPath)
    {
        var fromParts = fromDir.Length == 0 ? [] : fromDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var toParts = toPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < fromParts.Length && common < toParts.Length &&
               string.Equals(fromParts[common], toParts[common], StringComparison.Ordinal))
            common++;

        var up = fromParts.Length - common;
        var parts = new List<string>();
        for (var i = 0; i < up; i++)
            parts.Add("..");
        for (var i = common; i < toParts.Length; i++)
            parts.Add(toParts[i]);

        var relative = string.Join('/', parts);
        if (relative.Length == 0 || (!relative.StartsWith('.') && !relative.StartsWith('/')))
            relative = "./" + relative;
        return relative;
    }

    private static int CollectReferenceUpdates(
        string root,
        string oldRel,
        string newRel,
        bool isDirectory,
        string? oldFqn,
        string? newFqn,
        List<ChangeProposalDraft> drafts)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return 0;

        var skip = new HashSet<string>(drafts.Select(d => d.FilePath.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
        var updated = 0;

        // 1) PHP: namespaces/FQN de clases movidas.
        if (oldFqn is not null && newFqn is not null)
        {
            var pattern = new Regex(Regex.Escape(oldFqn) + @"(?!\w)", RegexOptions.Compiled);
            foreach (var file in EnumerateReferenceFiles(root, [".php"]))
            {
                if (updated >= MaxReferenceUpdates)
                    break;
                var rel = Platform.PathResolver.ToRelative(root, file).Replace('\\', '/');
                if (skip.Contains(rel) || rel.EndsWith(".blade.php", StringComparison.OrdinalIgnoreCase))
                    continue;
                var content = ReadTextFileSafe(file);
                if (content is null || !pattern.IsMatch(content))
                    continue;
                var next = pattern.Replace(content, _ => newFqn);
                if (next == content)
                    continue;
                drafts.Add(new ChangeProposalDraft(rel, next, "Actualizado por movimiento de " + oldRel + " → " + newRel));
                updated++;
            }
        }

        // 2) JS/Vue/TS: imports relativos y alias '@/...'.
        var oldFileExt = Path.GetExtension(oldRel);
        var oldWithoutExt = oldRel.EndsWith(oldFileExt, StringComparison.OrdinalIgnoreCase) && oldFileExt.Length > 0
            ? oldRel[..^oldFileExt.Length]
            : oldRel;
        var importRegex = new Regex(@"(?<pre>\bfrom\s+|\bimport\s*\(\s*|\brequire\s*\(\s*)(?<q>['""])(?<spec>[^'""]+)(?<q2>['""])", RegexOptions.Compiled);
        foreach (var file in EnumerateReferenceFiles(root, JsLikeExtensions))
        {
            if (updated >= MaxReferenceUpdates)
                break;
            var rel = Platform.PathResolver.ToRelative(root, file).Replace('\\', '/');
            if (skip.Contains(rel))
                continue;
            var content = ReadTextFileSafe(file);
            if (content is null || !content.Contains("from", StringComparison.Ordinal) &&
                !content.Contains("import", StringComparison.Ordinal) && !content.Contains("require", StringComparison.Ordinal))
                continue;

            var dir = PosixDir(rel);
            var changed = false;
            var next = importRegex.Replace(content, match =>
            {
                var spec = match.Groups["spec"].Value;
                string? target = null;
                var wasAlias = false;
                if (spec.StartsWith("@/", StringComparison.Ordinal))
                {
                    target = NormalizePosixPath("resources/js/" + spec[2..]);
                    wasAlias = true;
                }
                else if (spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
                {
                    target = NormalizePosixPath(dir.Length == 0 ? spec : dir + "/" + spec);
                }
                if (target is null)
                    return match.Value;

                var matchesOld = isDirectory
                    ? target == oldRel || target.StartsWith(oldRel + "/", StringComparison.Ordinal)
                    : target == oldRel || target == oldWithoutExt || target == oldRel + "/index" || target == oldWithoutExt + "/index";
                if (!matchesOld)
                    return match.Value;

                var mapped = isDirectory ? newRel + target[oldRel.Length..] : newRel;
                string newSpec;
                if (wasAlias && mapped.StartsWith("resources/js/", StringComparison.Ordinal))
                {
                    newSpec = "@/" + mapped[13..];
                    if (!Path.HasExtension(spec) && Path.HasExtension(newSpec))
                        newSpec = newSpec[..^Path.GetExtension(newSpec).Length];
                }
                else
                {
                    var mappedForSpec = mapped;
                    if (!Path.HasExtension(spec) && Path.HasExtension(mappedForSpec) && !isDirectory)
                        mappedForSpec = mappedForSpec[..^Path.GetExtension(mappedForSpec).Length];
                    newSpec = PosixRelative(dir, mappedForSpec);
                }

                if (newSpec == spec)
                    return match.Value;
                changed = true;
                return match.Groups["pre"].Value + match.Groups["q"].Value + newSpec + match.Groups["q2"].Value;
            });

            if (!changed || next == content)
                continue;
            drafts.Add(new ChangeProposalDraft(rel, next, "Import actualizado por movimiento de " + oldRel + " → " + newRel));
            updated++;
        }

        return updated;
    }

    private static IEnumerable<string> EnumerateReferenceFiles(string root, IEnumerable<string> extensions)
    {
        var extensionSet = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
        var starts = new[] { "app", "routes", "config", "database", "tests", Path.Combine("resources", "js"), Path.Combine("resources", "ts") }
            .Select(sub => Path.Combine(root, sub))
            .Where(Directory.Exists)
            .ToList();
        var pending = new Stack<string>();
        foreach (var start in starts)
            pending.Push(start);

        var count = 0;
        while (pending.Count > 0 && count < 3000)
        {
            var dir = pending.Pop();
            IEnumerable<string> files;
            IEnumerable<string> dirs;
            try
            {
                files = Directory.EnumerateFiles(dir);
                dirs = Directory.EnumerateDirectories(dir);
            }
            catch
            {
                continue;
            }
            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (!extensionSet.Contains(ext))
                    continue;
                count++;
                yield return file;
            }
            foreach (var sub in dirs)
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.') || SkippedDirectories.Contains(name))
                    continue;
                pending.Push(sub);
            }
        }
    }

    /// <summary>
    /// Verificación previa a la propuesta para PHP: `php -l` (bloqueante), PHPStan sobre un
    /// archivo temporal dentro del proyecto (bloqueante) y Pint (solo aviso). El temporal se borra siempre.
    /// </summary>
    private static PreflightResult PreflightPhp(string root, string ruta, string contenido)
    {
        if (string.IsNullOrWhiteSpace(ruta) || string.IsNullOrEmpty(contenido))
            return new(null, null);

        if (!ruta.EndsWith(".php", StringComparison.OrdinalIgnoreCase) ||
            ruta.EndsWith(".blade.php", StringComparison.OrdinalIgnoreCase))
        {
            return new(null, null);
        }

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) || !ProcessRunner.CommandExists("php"))
            return new(null, null);

        string? tempRoot = null;
        try
        {
            var baseDir = Path.Combine(root, ".emily-tmp");
            tempRoot = Path.Combine(baseDir, "preflight_" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(tempRoot);
            var fileName = Path.GetFileName(ruta.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = "archivo.php";
            if (!fileName.EndsWith(".php", StringComparison.OrdinalIgnoreCase))
                fileName += ".php";
            var tempPath = Path.Combine(tempRoot, fileName);
            File.WriteAllText(tempPath, contenido, new UTF8Encoding(false));
            var tempRelative = Path.GetRelativePath(root, tempPath).Replace('\\', '/');

            // 1) Sintaxis: php -l (bloqueante).
            var lint = ProcessRunner.RunAsync(
                "php",
                ["-l", tempPath],
                root,
                TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();

            if (!lint.TimedOut && !lint.Success)
            {
                var lintOutput = lint.CombinedOutput.Trim().Replace(tempPath, ruta, StringComparison.Ordinal);
                return new($"Error de sintaxis PHP en {ruta}; corrige antes de proponer: {lintOutput}", null);
            }

            // 2) PHPStan (bloqueante si hay errores en el archivo propuesto).
            var phpstan = Path.Combine(root, "vendor", "bin", "phpstan");
            var hasPhpstanConfig =
                File.Exists(Path.Combine(root, "phpstan.neon")) ||
                File.Exists(Path.Combine(root, "phpstan.neon.dist")) ||
                File.Exists(Path.Combine(root, "phpstan.dist.neon"));
            if (File.Exists(phpstan) && hasPhpstanConfig && File.Exists(Path.Combine(root, "vendor", "autoload.php")))
            {
                var analysis = ProcessRunner.RunAsync(
                    "php",
                    ["vendor/bin/phpstan", "analyse", "--no-progress", "--error-format=raw", tempRelative],
                    root,
                    TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();

                if (!analysis.TimedOut && !analysis.Success)
                {
                    var output = analysis.CombinedOutput.Trim();
                    if (output.Length > 0)
                    {
                        output = output
                            .Replace(tempPath, ruta, StringComparison.Ordinal)
                            .Replace(tempRelative, ruta, StringComparison.Ordinal);
                        if (output.Length > 1500)
                            output = output[..1500] + "…";
                        return new($"PHPStan detectó errores en {ruta}; corrige antes de proponer: {output}", null);
                    }
                }
            }

            // 3) Pint: solo aviso de estilo, no bloquea.
            string? warning = null;
            var pint = Path.Combine(root, "vendor", "bin", "pint");
            if (File.Exists(pint))
            {
                var style = ProcessRunner.RunAsync(
                    "php",
                    ["vendor/bin/pint", "--test", tempRelative],
                    root,
                    TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                if (!style.TimedOut && !style.Success && !string.IsNullOrWhiteSpace(style.CombinedOutput))
                    warning = $"Pint marcaría cambios de estilo en {ruta} (ejecuta `php vendor/bin/pint {ruta}` tras aplicar).";
            }

            return new(null, warning);
        }
        catch
        {
            return new(null, null);
        }
        finally
        {
            try
            {
                if (tempRoot is not null && Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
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

    private sealed class ReportVulnerabilityDto
    {
        public string? Severidad { get; set; }
        public string? Titulo { get; set; }
        public string? Ubicacion { get; set; }
        public string? Descripcion { get; set; }
        public string? Evidencia { get; set; }
        public string? Correccion { get; set; }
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
            var warnings = new List<string>();
            foreach (var draft in drafts)
            {
                if (draft.IsDeletion)
                    continue;

                var preflight = PreflightPhp(root, draft.FilePath, draft.Content ?? "");
                if (preflight.BlockingError is not null)
                    lintErrors.Add(preflight.BlockingError);
                else if (preflight.Warning is not null)
                    warnings.Add($"{draft.FilePath}: {preflight.Warning}");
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

            if (warnings.Count > 0)
                sb.AppendLine("Avisos de estilo (Pint): " + string.Join("; ", warnings));

            sb.Append("Estado: pendiente de aprobación del usuario. Ningún archivo se ha modificado todavía.");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"Error al proponer cambios: {ex.Message}";
        }
    }

    private static async Task<string> RunCommandAsync(string root, string comando, bool confirmado, CancellationToken cancellationToken)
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

        var isComposerRequire =
            validation.FileName!.Equals("composer", StringComparison.OrdinalIgnoreCase) &&
            validation.Arguments.Count > 0 &&
            validation.Arguments[0].Equals("require", StringComparison.OrdinalIgnoreCase);

        if (isComposerRequire && !confirmado)
        {
            return "CONFIRMACIÓN REQUERIDA: `composer require` modifica composer.json y composer.lock. " +
                   "Pide permiso explícito al usuario con el paquete y la versión exactos, explica el motivo, " +
                   "y solo tras un «sí» claro vuelve a llamar con confirmado=true. No has ejecutado nada todavía.";
        }

        var beforeJson = isComposerRequire ? ReadTextFileOrNull(Path.Combine(root, "composer.json")) : null;
        var beforeLock = isComposerRequire ? ReadTextFileOrNull(Path.Combine(root, "composer.lock")) : null;

        var result = await ProcessRunner.RunAsync(
            validation.FileName!,
            validation.Arguments,
            root,
            CommandTimeout,
            cancellationToken).ConfigureAwait(false);

        var output = FormatCommandResult(comando, result);
        if (isComposerRequire)
        {
            var afterJson = ReadTextFileOrNull(Path.Combine(root, "composer.json"));
            var afterLock = ReadTextFileOrNull(Path.Combine(root, "composer.lock"));
            var diff = new StringBuilder();
            diff.AppendLine();
            diff.AppendLine("--- Diff de composer.json ---");
            diff.AppendLine(BuildLineDiff("composer.json", beforeJson, afterJson));
            diff.AppendLine("--- Diff de composer.lock (resumen) ---");
            diff.AppendLine(BuildLockSummary(beforeLock, afterLock));
            output += diff.ToString();
        }

        return output;
    }

    private static string? ReadTextFileOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildLockSummary(string? before, string? after)
    {
        if (before == after)
            return "(sin cambios)";
        if (before is null)
            return $"creado ({after!.Length} caracteres)";
        if (after is null)
            return "eliminado";
        return $"modificado ({before.Length} → {after.Length} caracteres)";
    }

    private static string BuildLineDiff(string label, string? before, string? after)
    {
        if (before == after)
            return $"{label}: sin cambios";
        if (before is null)
            return $"{label}: creado";
        if (after is null)
            return $"{label}: eliminado";

        var a = before.Replace("\r\n", "\n").Split('\n');
        var b = after.Replace("\r\n", "\n").Split('\n');
        if (a.Length > 1500 || b.Length > 1500)
            return $"{label}: cambia el número de líneas ({a.Length} → {b.Length}); diff omitido por tamaño";

        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--)
            {
                lcs[i, j] = a[i] == b[j]
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var sb = new StringBuilder();
        var added = 0;
        var removed = 0;
        var shown = 0;
        const int maxShown = 80;
        var x = 0;
        var y = 0;
        while (x < a.Length && y < b.Length)
        {
            if (a[x] == b[y])
            {
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                removed++;
                if (shown++ < maxShown) sb.AppendLine("- " + a[x]);
                x++;
            }
            else
            {
                added++;
                if (shown++ < maxShown) sb.AppendLine("+ " + b[y]);
                y++;
            }
        }
        while (x < a.Length)
        {
            removed++;
            if (shown++ < maxShown) sb.AppendLine("- " + a[x]);
            x++;
        }
        while (y < b.Length)
        {
            added++;
            if (shown++ < maxShown) sb.AppendLine("+ " + b[y]);
            y++;
        }
        if (shown > maxShown)
            sb.AppendLine($"… ({shown - maxShown} líneas más)");
        sb.Append("Resumen: +" + added + " −" + removed);
        return sb.ToString();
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
            if (rest[0].Equals("require", StringComparison.OrdinalIgnoreCase) && rest.Count < 2)
                return new(null, [], "uso: composer require <paquete>[:versión]");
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

            var output = string.Join('\n', checks.Select(c => $"- {c.Name}: {c.Result}"));
            var baseline = _verifications.GetBaseline(project);
            if (baseline is not null)
            {
                output += $"\n\nLínea base Refactor ({baseline.CapturedAt:yyyy-MM-dd HH:mm}): {baseline.Checks.Count} verificaciones capturadas.";
                var comparison = _verifications.CompareWithBaseline(project);
                if (comparison is not null)
                    output += "\n" + comparison.Format();
            }
            return output;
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

    private string PublishSecurityDashboard(Project project, string titulo, string resumen, string vulnerabilidades)
    {
        try
        {
            var title = string.IsNullOrWhiteSpace(titulo)
                ? $"Informe de seguridad de {project.Name}"
                : TruncateText(titulo.Trim(), 160);
            var summary = TruncateText((resumen ?? "").Trim(), 2000);
            var items = new List<ReportVulnerabilityDto>();

            if (!string.IsNullOrWhiteSpace(vulnerabilidades))
            {
                try
                {
                    using var document = JsonDocument.Parse(vulnerabilidades);
                    var array = document.RootElement;
                    if (array.ValueKind == JsonValueKind.Object &&
                        array.TryGetProperty("vulnerabilidades", out var nested))
                    {
                        array = nested;
                    }

                    if (array.ValueKind != JsonValueKind.Array)
                        return "Error: 'vulnerabilidades' debe ser un array JSON de objetos con severidad, titulo, ubicacion, descripcion, evidencia y correccion.";

                    items = JsonSerializer.Deserialize<List<ReportVulnerabilityDto>>(array.GetRawText(), ToolJsonOptions) ?? [];
                }
                catch (JsonException ex)
                {
                    return $"Error: JSON inválido en 'vulnerabilidades': {ex.Message}";
                }
            }

            if (items.Count > 100)
                return "Error: 'vulnerabilidades' admite como máximo 100 elementos.";

            var list = items.Select(item => new SecurityReportVulnerability(
                NormalizeReportSeverity(item.Severidad),
                TruncateText(string.IsNullOrWhiteSpace(item.Titulo) ? "Hallazgo sin título" : item.Titulo.Trim(), 200),
                TruncateText(string.IsNullOrWhiteSpace(item.Ubicacion) ? "Sin ubicación" : item.Ubicacion.Trim(), 220),
                TruncateText((item.Descripcion ?? "").Trim(), 1500),
                TruncateText((item.Evidencia ?? "").Trim(), 800),
                TruncateText((item.Correccion ?? "").Trim(), 1500))).ToList();

            var report = _security.PublishReport(project.Id, title, summary, list);
            var high = list.Count(v => v.Severity == "ALTA");
            var medium = list.Count(v => v.Severity == "MEDIA");
            var low = list.Count - high - medium;
            var detail = list.Count == 0
                ? "sin vulnerabilidades"
                : $"con {list.Count} {(list.Count == 1 ? "vulnerabilidad" : "vulnerabilidades")} ({high} altas, {medium} medias, {low} bajas)";

            return $"Informe de seguridad publicado: «{report.Title}» {detail}. Se muestra en Dashboard del proyecto → pestaña «Informe IA» ({report.PublishedAt:dd/MM/yyyy HH:mm}).";
        }
        catch (Exception ex)
        {
            return $"Error al publicar el dashboard de seguridad: {ex.Message}";
        }
    }

    private static string NormalizeReportSeverity(string? severity)
    {
        var value = (severity ?? "").Trim().ToUpperInvariant();
        if (value.Contains("ALTA") || value.Contains("ALTO") || value.Contains("HIGH") ||
            value.Contains("CRIT") || value.Contains("CRÍT") || value.Contains("GRAVE"))
        {
            return "ALTA";
        }

        if (value.Contains("BAJA") || value.Contains("BAJO") || value.Contains("LOW") || value.Contains("INFO"))
            return "BAJA";

        return "MEDIA";
    }

    private static string TruncateText(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;
        return value[..(maxLength - 1)].TrimEnd() + "…";
    }
}
