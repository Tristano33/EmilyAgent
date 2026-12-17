using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Emily.Models;

namespace Emily.Services.Storage;

/// <summary>
/// Compactación incremental de sesiones largas: genera checkpoints estructurados
/// (decisiones, archivos mencionados, tareas pendientes) sin depender de otra llamada al modelo.
/// </summary>
public static class SessionCompactor
{
    /// <summary>Turnos de usuario en la ventana activa que disparan un checkpoint automático.</summary>
    public const int TurnThreshold = 10;

    /// <summary>Caracteres de la ventana activa que disparan un checkpoint automático.</summary>
    public const int CharThreshold = 40_000;

    /// <summary>Mensajes recientes que se conservan sin compactar tras un checkpoint.</summary>
    public const int RetainedMessages = 6;

    /// <summary>Límites de la cola de mensajes enviada al agente.</summary>
    public const int MaxContextMessages = 40;
    public const int MaxContextChars = 80_000;

    private const int MaxSummaryChars = 6_000;
    private const int MaxDecisions = 30;
    private const int MaxTouchedFiles = 30;
    private const int MaxPendingTasks = 15;
    private const int MaxItemChars = 220;

    private static readonly Regex ProjectPathRegex = new(
        @"(?<![\w/.-])((?:app|bootstrap|config|database|public|resources|routes|storage|tests|lang|packages)/[A-Za-z0-9_.\-/]+\.(?:php|vue|js|ts|jsx|tsx|css|scss|json|md))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RootFileRegex = new(
        @"(?<![\w/.-])(composer\.json|package\.json|vite\.config\.[jt]s|tailwind\.config\.[jt]s|phpunit\.xml|\.env\.example)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PendingTaskRegex = new(
        @"^\s*[-*]\s*\[\s\]\s+(.+)$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    public static bool ShouldCompact(IReadOnlyList<ChatMessage> messages, SessionCheckpoint? checkpoint)
    {
        var offset = Math.Clamp(checkpoint?.LastMessageOffset ?? 0, 0, messages.Count);
        if (offset >= messages.Count)
            return false;

        var turns = 0;
        var chars = 0;
        for (var i = offset; i < messages.Count; i++)
        {
            if (messages[i].Role == ChatMessageRole.User)
                turns++;
            chars += messages[i].Text?.Length ?? 0;
        }

        return turns >= TurnThreshold || chars >= CharThreshold;
    }

    /// <summary>
    /// Construye el siguiente checkpoint a partir del anterior y de los mensajes nuevos.
    /// Devuelve null si no hay mensajes nuevos que compactar (la cola reciente se conserva).
    /// </summary>
    public static SessionCheckpoint? BuildCheckpoint(SessionCheckpoint? previous, IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
            return null;

        var previousOffset = Math.Clamp(previous?.LastMessageOffset ?? 0, 0, messages.Count);
        var newOffset = Math.Max(previousOffset, messages.Count - RetainedMessages);
        if (newOffset <= previousOffset)
            return null;

        var decisions = new List<string>(previous?.Decisions ?? []);
        var touchedFiles = new List<string>(previous?.TouchedFiles ?? []);
        var pendingTasks = new List<string>(previous?.PendingTasks ?? []);
        var turns = previous?.Turn ?? 0;

        for (var i = previousOffset; i < newOffset; i++)
        {
            var message = messages[i];
            var text = (message.Text ?? "").Trim();
            if (text.Length == 0)
                continue;

            if (message.Role == ChatMessageRole.User)
            {
                turns++;
                AddUnique(decisions, "Petición: " + Condense(text), MaxDecisions);
            }
            else
            {
                AddUnique(decisions, "Avance: " + CondenseAssistant(text), MaxDecisions);
                if (message.ToolCalls.Count > 0)
                {
                    var toolNames = string.Join(", ", message.ToolCalls
                        .Select(t => t.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(8));
                    if (toolNames.Length > 0)
                        AddUnique(decisions, "Herramientas: " + toolNames, MaxDecisions);
                }
            }

            foreach (Match match in ProjectPathRegex.Matches(text))
                AddUnique(touchedFiles, match.Groups[1].Value, MaxTouchedFiles);
            foreach (Match match in RootFileRegex.Matches(text))
                AddUnique(touchedFiles, match.Groups[1].Value, MaxTouchedFiles);
            foreach (Match match in PendingTaskRegex.Matches(text))
                AddUnique(pendingTasks, Condense(match.Groups[1].Value), MaxPendingTasks);
        }

        var summary = RenderSummary(turns, decisions, touchedFiles, pendingTasks);
        var checkpoint = new SessionCheckpoint
        {
            Turn = turns,
            Summary = summary,
            Decisions = decisions,
            TouchedFiles = touchedFiles,
            PendingTasks = pendingTasks,
            LastMessageOffset = newOffset,
            CreatedAt = DateTimeOffset.Now
        };
        checkpoint.Sha256 = ComputeHash(checkpoint);
        return checkpoint;
    }

    private static string RenderSummary(
        int turn,
        IReadOnlyList<string> decisions,
        IReadOnlyList<string> touchedFiles,
        IReadOnlyList<string> pendingTasks)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Checkpoint tras {turn} turnos compactados.");

        if (decisions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Decisiones y avances");
            foreach (var item in decisions)
                sb.AppendLine($"- {item}");
        }

        if (touchedFiles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Archivos mencionados");
            foreach (var file in touchedFiles)
                sb.AppendLine($"- {file}");
        }

        if (pendingTasks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Tareas pendientes");
            foreach (var task in pendingTasks)
                sb.AppendLine($"- {task}");
        }

        var text = sb.ToString().Trim();
        if (text.Length <= MaxSummaryChars)
            return text;

        return text[..(MaxSummaryChars - 1)].TrimEnd() + "…";
    }

    private static string Condense(string text)
    {
        var flat = Regex.Replace(text, @"\s+", " ").Trim();
        return flat.Length <= MaxItemChars ? flat : flat[..(MaxItemChars - 1)].TrimEnd() + "…";
    }

    private static string CondenseAssistant(string text)
    {
        // Toma la primera línea con contenido que no sea un encabezado Markdown vacío.
        var line = text.Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0 && !l.StartsWith("```", StringComparison.Ordinal));
        if (string.IsNullOrEmpty(line))
            line = text;
        return Condense(line.TrimStart('#', ' ', '-', '*', '>'));
    }

    private static void AddUnique(List<string> list, string value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        list.RemoveAll(existing => string.Equals(existing, value, StringComparison.OrdinalIgnoreCase));
        list.Add(value);
        while (list.Count > max)
            list.RemoveAt(0);
    }

    /// <summary>Comprueba el checksum de un checkpoint cargado de la caché.</summary>
    public static bool IsValid(SessionCheckpoint? checkpoint)
    {
        if (checkpoint is null)
            return false;
        if (string.IsNullOrWhiteSpace(checkpoint.Sha256) || checkpoint.LastMessageOffset < 0)
            return false;

        return string.Equals(checkpoint.Sha256, ComputeHash(checkpoint), StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeHash(SessionCheckpoint checkpoint)
    {
        var payload = $"{checkpoint.Turn}|{checkpoint.LastMessageOffset}|{checkpoint.Summary}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
