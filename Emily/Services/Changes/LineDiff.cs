using System;
using System.Collections.Generic;
using System.Text;

namespace Emily.Services.Changes;

public enum DiffLineKind
{
    Context,
    Added,
    Removed,
    Separator
}

public sealed record DiffLine(DiffLineKind Kind, string Text, int? OldLine, int? NewLine);

public sealed record DiffResult(IReadOnlyList<DiffLine> Lines, int Added, int Removed);

public static class LineDiff
{
    private const int MaxMatrixCells = 1_500_000;
    private const int MaxRenderedLines = 4000;

    public static DiffResult Compute(string? oldText, string? newText)
    {
        var oldLines = SplitLines(oldText ?? "");
        var newLines = SplitLines(newText ?? "");

        var prefix = 0;
        var minLength = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < minLength && oldLines[prefix] == newLines[prefix])
            prefix++;

        var suffix = 0;
        while (suffix < oldLines.Length - prefix &&
               suffix < newLines.Length - prefix &&
               oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
        {
            suffix++;
        }

        var result = new List<DiffLine>();
        var added = 0;
        var removed = 0;

        for (var i = 0; i < prefix; i++)
            result.Add(new DiffLine(DiffLineKind.Context, oldLines[i], i + 1, i + 1));

        var oldMid = oldLines.AsSpan(prefix, oldLines.Length - prefix - suffix);
        var newMid = newLines.AsSpan(prefix, newLines.Length - prefix - suffix);
        var oldBase = prefix + 1;
        var newBase = prefix + 1;

        if ((long)oldMid.Length * newMid.Length > MaxMatrixCells)
        {
            foreach (var line in oldMid)
            {
                result.Add(new DiffLine(DiffLineKind.Removed, line, oldBase++, null));
                removed++;
            }

            foreach (var line in newMid)
            {
                result.Add(new DiffLine(DiffLineKind.Added, line, null, newBase++));
                added++;
            }
        }
        else
        {
            AppendMiddleDiff(oldMid, newMid, oldBase, newBase, result, ref added, ref removed);
        }

        var oldSuffixStart = oldLines.Length - suffix;
        var newSuffixStart = newLines.Length - suffix;
        for (var i = 0; i < suffix; i++)
        {
            result.Add(new DiffLine(
                DiffLineKind.Context,
                oldLines[oldSuffixStart + i],
                oldSuffixStart + i + 1,
                newSuffixStart + i + 1));
        }

        return new DiffResult(result, added, removed);
    }

    /// <summary>
    /// Colapsa las secciones largas de líneas sin cambios y deja solo <paramref name="context"/>
    /// líneas alrededor de cada cambio, con una línea Separator indicando cuántas se ocultaron.
    /// </summary>
    public static IReadOnlyList<DiffLine> BuildHunks(IReadOnlyList<DiffLine> lines, int context = 3)
    {
        if (lines.Count == 0)
            return lines;

        var result = new List<DiffLine>(lines.Count);
        var index = 0;
        var total = lines.Count;

        while (index < total)
        {
            if (lines[index].Kind != DiffLineKind.Context)
            {
                result.Add(lines[index]);
                index++;
                continue;
            }

            var start = index;
            while (index < total && lines[index].Kind == DiffLineKind.Context)
                index++;

            var length = index - start;
            var isStartRun = start == 0;
            var isEndRun = index == total;

            if (isStartRun && isEndRun)
            {
                for (var i = 0; i < length; i++)
                    result.Add(lines[start + i]);
                continue;
            }

            var keepStart = isStartRun ? 0 : context;
            var keepEnd = isEndRun ? 0 : context;
            var hidden = length - keepStart - keepEnd;

            if (hidden <= 0)
            {
                for (var i = 0; i < length; i++)
                    result.Add(lines[start + i]);
                continue;
            }

            for (var i = 0; i < keepStart; i++)
                result.Add(lines[start + i]);

            result.Add(new DiffLine(
                DiffLineKind.Separator,
                hidden == 1 ? "⋯ 1 línea sin cambios" : $"⋯ {hidden} líneas sin cambios",
                null,
                null));

            for (var i = length - keepEnd; i < length; i++)
                result.Add(lines[start + i]);
        }

        return result;
    }

    public static string ToUnifiedText(string filePath, string? oldText, string? newText, bool existedBefore = true)
    {
        var diff = Compute(oldText, newText);
        var sb = new StringBuilder();
        sb.AppendLine(existedBefore ? $"--- a/{filePath}" : $"--- /dev/null (archivo nuevo)");
        sb.AppendLine($"+++ b/{filePath}");

        var rendered = 0;
        foreach (var line in diff.Lines)
        {
            if (rendered >= MaxRenderedLines)
            {
                sb.AppendLine($"… diff truncado ({diff.Lines.Count - rendered} líneas más)");
                break;
            }

            var prefix = line.Kind switch
            {
                DiffLineKind.Added => "+",
                DiffLineKind.Removed => "-",
                _ => " "
            };

            sb.Append(prefix).AppendLine(line.Text);
            rendered++;
        }

        if (diff.Lines.Count == 0)
            sb.AppendLine("(sin diferencias)");

        return sb.ToString();
    }

    private static void AppendMiddleDiff(
        ReadOnlySpan<string> oldMid,
        ReadOnlySpan<string> newMid,
        int oldBase,
        int newBase,
        List<DiffLine> result,
        ref int added,
        ref int removed)
    {
        var n = oldMid.Length;
        var m = newMid.Length;
        var lcs = new int[n + 1, m + 1];

        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                lcs[i, j] = oldMid[i] == newMid[j]
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var oi = 0;
        var nj = 0;
        while (oi < n && nj < m)
        {
            if (oldMid[oi] == newMid[nj])
            {
                result.Add(new DiffLine(DiffLineKind.Context, oldMid[oi], oldBase + oi, newBase + nj));
                oi++;
                nj++;
            }
            else if (lcs[oi + 1, nj] >= lcs[oi, nj + 1])
            {
                result.Add(new DiffLine(DiffLineKind.Removed, oldMid[oi], oldBase + oi, null));
                removed++;
                oi++;
            }
            else
            {
                result.Add(new DiffLine(DiffLineKind.Added, newMid[nj], null, newBase + nj));
                added++;
                nj++;
            }
        }

        while (oi < n)
        {
            result.Add(new DiffLine(DiffLineKind.Removed, oldMid[oi], oldBase + oi, null));
            removed++;
            oi++;
        }

        while (nj < m)
        {
            result.Add(new DiffLine(DiffLineKind.Added, newMid[nj], null, newBase + nj));
            added++;
            nj++;
        }
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0)
            lines = lines[..^1];
        return lines;
    }
}
