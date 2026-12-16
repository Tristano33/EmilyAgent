using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Emily.Controls;

/// <summary>
/// Renderiza texto Markdown básico (negrita, cursiva, código, listas, títulos, enlaces)
/// en un StackPanel de controles seleccionables. Reconstruye el contenido al cambiar Text.
/// </summary>
public class MarkdownView : UserControl
{
    private const string BaseColor = "#D5DAE5";
    private const string HeadingColor = "#F0F2F7";
    private const string MutedColor = "#7C8599";
    private const string CodeColor = "#E8B87A";
    private const string LinkColor = "#8FBFFF";
    private const double BaseFontSize = 13;

    private static readonly FontFamily MonoFont = new("DejaVu Sans Mono, Menlo, Consolas, monospace");
    private static readonly IBrush BaseBrush = new SolidColorBrush(Color.Parse(BaseColor));
    private static readonly IBrush HeadingBrush = new SolidColorBrush(Color.Parse(HeadingColor));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse(MutedColor));
    private static readonly IBrush CodeBrush = new SolidColorBrush(Color.Parse(CodeColor));
    private static readonly IBrush LinkBrush = new SolidColorBrush(Color.Parse(LinkColor));
    private static readonly IBrush CodeBlockBackground = new SolidColorBrush(Color.Parse("#0F1219"));
    private static readonly IBrush CodeBlockBorder = new SolidColorBrush(Color.Parse("#222838"));
    private static readonly IBrush RuleBrush = new SolidColorBrush(Color.Parse("#252B39"));
    private static readonly IBrush QuoteBrush = new SolidColorBrush(Color.Parse("#3A4258"));
    private static readonly IBrush TableBorderBrush = new SolidColorBrush(Color.Parse("#2A3142"));
    private static readonly IBrush TableHeaderBackground = new SolidColorBrush(Color.Parse("#1B2233"));
    private static readonly IBrush TableAltRowBackground = new SolidColorBrush(Color.Parse("#141924"));

    private static readonly Regex HeadingRegex = new(@"^\s{0,3}(#{1,6})[ \t]+(.+?)[ \t]*#*[ \t]*$", RegexOptions.Compiled);
    private static readonly Regex FenceRegex = new(@"^\s{0,3}(`{3,}|~{3,})(.*)$", RegexOptions.Compiled);
    private static readonly Regex ListRegex = new(@"^([ \t]*)([-*+]|\d+[.)])[ \t]+(.*)$", RegexOptions.Compiled);
    private static readonly Regex HrRegex = new(@"^\s{0,3}((\*[ \t]*){3,}|(-[ \t]*){3,}|(_[ \t]*){3,})$", RegexOptions.Compiled);
    private static readonly Regex QuoteRegex = new(@"^\s{0,3}>[ \t]?(.*)$", RegexOptions.Compiled);
    private static readonly Regex TableSeparatorRegex = new(@"^\s*\|?\s*:?-{1,}:?\s*(\|\s*:?-{1,}:?\s*)+\|?\s*$", RegexOptions.Compiled);

    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text), defaultValue: string.Empty);

    private readonly StackPanel _root = new()
    {
        Spacing = 8,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };

    public MarkdownView()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Content = _root;
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TextProperty)
            Rebuild(change.GetNewValue<string?>());
    }

    private void Rebuild(string? markdown)
    {
        _root.Children.Clear();

        if (string.IsNullOrEmpty(markdown))
            return;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var index = 0;

        while (index < lines.Length)
        {
            var line = lines[index];

            if (string.IsNullOrWhiteSpace(line))
            {
                index++;
                continue;
            }

            var fenceMatch = FenceRegex.Match(line);
            if (fenceMatch.Success)
            {
                var fence = fenceMatch.Groups[1].Value;
                var language = fenceMatch.Groups[2].Value.Trim();
                var code = new List<string>();

                index++;
                while (index < lines.Length)
                {
                    var candidate = lines[index].TrimStart();
                    if (candidate.StartsWith(fence, StringComparison.Ordinal) && candidate.Trim(fence[0]).Length == 0)
                    {
                        index++;
                        break;
                    }

                    code.Add(lines[index]);
                    index++;
                }

                _root.Children.Add(BuildCodeBlock(string.Join("\n", code), language));
                continue;
            }

            var headingMatch = HeadingRegex.Match(line);
            if (headingMatch.Success)
            {
                var level = headingMatch.Groups[1].Value.Length;
                var headingText = headingMatch.Groups[2].Value;
                var fontSize = level switch
                {
                    1 => 18d,
                    2 => 16d,
                    3 => 15d,
                    _ => 13.5d,
                };
                var heading = CreateTextBlock(fontSize, HeadingBrush, FontWeight.Bold);
                AppendInlines(headingText, heading.Inlines!, bold: true, italic: false, strike: false, link: false);
                _root.Children.Add(heading);
                index++;
                continue;
            }

            if (HrRegex.IsMatch(line))
            {
                _root.Children.Add(new Border
                {
                    Height = 1,
                    Background = RuleBrush,
                    Margin = new Thickness(0, 4),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                });
                index++;
                continue;
            }

            if (QuoteRegex.IsMatch(line))
            {
                var quoteLines = new List<string>();
                while (index < lines.Length)
                {
                    var match = QuoteRegex.Match(lines[index]);
                    if (!match.Success)
                        break;

                    quoteLines.Add(match.Groups[1].Value);
                    index++;
                }

                var quoteText = CreateTextBlock(BaseFontSize, BaseBrush);
                AppendInlines(string.Join("\n", quoteLines), quoteText.Inlines!, bold: false, italic: false, strike: false, link: false);
                _root.Children.Add(new Border
                {
                    BorderBrush = QuoteBrush,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 0, 0, 0),
                    Child = quoteText,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                });
                continue;
            }

            if (ListRegex.IsMatch(line))
            {
                var list = new StackPanel { Spacing = 4 };
                var lastItem = (SelectableTextBlock?)null;
                var lastText = new StringBuilder();

                while (index < lines.Length)
                {
                    var listLine = lines[index];
                    var match = ListRegex.Match(listLine);
                    if (match.Success)
                    {
                        if (lastItem is not null)
                        {
                            AppendInlines(lastText.ToString(), lastItem.Inlines!, bold: false, italic: false, strike: false, link: false);
                            lastItem = null;
                            lastText.Clear();
                        }

                        var indent = match.Groups[1].Value;
                        var indentWidth = 0;
                        foreach (var c in indent)
                            indentWidth += c == '\t' ? 4 : 1;

                        var level = Math.Clamp(indentWidth / 2, 0, 4);
                        var marker = match.Groups[2].Value;
                        var content = match.Groups[3].Value;

                        if (marker is "-" or "*" or "+")
                        {
                            if (content.StartsWith("[ ] ", StringComparison.Ordinal))
                                content = "☐ " + content[4..];
                            else if (content.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase))
                                content = "☑ " + content[4..];
                        }

                        var bullet = new TextBlock
                        {
                            Text = marker is "-" or "*" or "+" ? "•" : marker,
                            Foreground = MutedBrush,
                            FontSize = BaseFontSize,
                            Margin = new Thickness(0, 0, 7, 0),
                            VerticalAlignment = VerticalAlignment.Top,
                        };

                        lastItem = CreateTextBlock(BaseFontSize, BaseBrush);
                        lastText.Append(content);

                        var row = new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                            Margin = new Thickness(level * 14, 0, 0, 0),
                        };
                        row.Children.Add(bullet);
                        Grid.SetColumn(lastItem, 1);
                        row.Children.Add(lastItem);
                        list.Children.Add(row);

                        index++;
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(listLine))
                        break;

                    // Línea de continuación del último elemento.
                    if (lastItem is not null)
                    {
                        lastText.Append('\n').Append(listLine.Trim());
                        index++;
                        continue;
                    }

                    break;
                }

                if (lastItem is not null)
                    AppendInlines(lastText.ToString(), lastItem.Inlines!, bold: false, italic: false, strike: false, link: false);

                _root.Children.Add(list);
                continue;
            }

            if (IsTableStart(lines, index))
            {
                _root.Children.Add(BuildTable(lines, ref index));
                continue;
            }

            // Párrafo: acumula líneas hasta el siguiente bloque.
            var paragraph = new List<string>();
            while (index < lines.Length)
            {
                var current = lines[index];
                if (string.IsNullOrWhiteSpace(current)
                    || current.StartsWith("```", StringComparison.Ordinal)
                    || HeadingRegex.IsMatch(current)
                    || HrRegex.IsMatch(current)
                    || ListRegex.IsMatch(current)
                    || QuoteRegex.IsMatch(current)
                    || IsTableStart(lines, index))
                {
                    break;
                }

                paragraph.Add(current);
                index++;
            }

            var paragraphText = CreateTextBlock(BaseFontSize, BaseBrush);
            AppendInlines(string.Join("\n", paragraph), paragraphText.Inlines!, bold: false, italic: false, strike: false, link: false);
            _root.Children.Add(paragraphText);
        }
    }

    private static SelectableTextBlock CreateTextBlock(double fontSize, IBrush foreground, FontWeight? weight = null)
    {
        return new SelectableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = fontSize,
            Foreground = foreground,
            FontWeight = weight ?? FontWeight.Normal,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    private static bool IsTableStart(string[] lines, int index)
    {
        if (index + 1 >= lines.Length || !lines[index].Contains('|'))
            return false;

        if (!TableSeparatorRegex.IsMatch(lines[index + 1]))
            return false;

        var header = SplitTableRow(lines[index]);
        var separator = SplitTableRow(lines[index + 1]);
        return header.Count > 0 && header.Count == separator.Count;
    }

    private static List<string> SplitTableRow(string line)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        var trimmed = line.Trim();
        var index = 0;

        // Quita la barra inicial si la fila está delimitada por barras.
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal))
            trimmed = trimmed[..^1];

        while (index < trimmed.Length)
        {
            var c = trimmed[index];

            if (c == '\\' && index + 1 < trimmed.Length && trimmed[index + 1] == '|')
            {
                current.Append('|');
                index += 2;
                continue;
            }

            if (c == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                index++;
                continue;
            }

            current.Append(c);
            index++;
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static Control BuildTable(string[] lines, ref int index)
    {
        var header = SplitTableRow(lines[index]);
        var separator = SplitTableRow(lines[index + 1]);
        var columns = header.Count;
        var alignments = new List<TextAlignment>(columns);

        for (var c = 0; c < columns; c++)
        {
            var spec = c < separator.Count ? separator[c].Trim() : "---";
            var left = spec.StartsWith(':');
            var right = spec.EndsWith(':');
            alignments.Add(left && right ? TextAlignment.Center : right ? TextAlignment.Right : TextAlignment.Left);
        }

        var rows = new List<List<string>> { header };
        index += 2;

        while (index < lines.Length)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line) || !line.Contains('|') || FenceRegex.IsMatch(line) || HeadingRegex.IsMatch(line))
                break;

            var cells = SplitTableRow(line);
            while (cells.Count < columns)
                cells.Add("");
            if (cells.Count > columns)
                cells.RemoveRange(columns, cells.Count - columns);

            rows.Add(cells);
            index++;
        }

        var grid = new Grid();
        for (var c = 0; c < columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (var r = 0; r < rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (var r = 0; r < rows.Count; r++)
        {
            for (var c = 0; c < columns; c++)
            {
                var isHeader = r == 0;
                var cellText = CreateTextBlock(BaseFontSize, isHeader ? HeadingBrush : BaseBrush, isHeader ? FontWeight.SemiBold : null);
                cellText.TextAlignment = alignments[c];
                cellText.FontSize = 12.5;
                AppendInlines(rows[r][c], cellText.Inlines!, bold: isHeader, italic: false, strike: false, link: false);

                var cell = new Border
                {
                    BorderBrush = TableBorderBrush,
                    BorderThickness = new Thickness(0, 0, c == columns - 1 ? 0 : 1, r == rows.Count - 1 ? 0 : 1),
                    Background = isHeader
                        ? TableHeaderBackground
                        : r % 2 == 0 ? TableAltRowBackground : Brushes.Transparent,
                    Padding = new Thickness(9, 6),
                    Child = cellText,
                };

                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }

        return new Border
        {
            BorderBrush = TableBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            ClipToBounds = true,
            Child = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    private Border BuildCodeBlock(string code, string language)
    {
        var panel = new StackPanel { Spacing = 6 };
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };

        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(language) ? "código" : language,
            FontSize = 10,
            Foreground = MutedBrush,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var copyButton = new Button
        {
            Content = "Copiar",
            FontSize = 10,
            Padding = new Thickness(8, 2),
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        copyButton.Classes.Add("ghost");
        copyButton.Click += async (_, _) =>
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
                return;

            try
            {
                await clipboard.SetTextAsync(code);
                copyButton.Content = "Copiado";
                await System.Threading.Tasks.Task.Delay(1400);
                copyButton.Content = "Copiar";
            }
            catch
            {
                copyButton.Content = "Error";
            }
        };

        Grid.SetColumn(copyButton, 1);
        header.Children.Add(copyButton);
        panel.Children.Add(header);

        panel.Children.Add(new SelectableTextBlock
        {
            Text = code,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = MonoFont,
            FontSize = 12,
            Foreground = BaseBrush,
        });

        return new Border
        {
            Background = CodeBlockBackground,
            BorderBrush = CodeBlockBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 8),
            Child = panel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    private static void AppendInlines(
        string text,
        InlineCollection target,
        bool bold,
        bool italic,
        bool strike,
        bool link)
    {
        var plain = new StringBuilder();
        var i = 0;

        void FlushPlain()
        {
            if (plain.Length == 0)
                return;

            target.Add(CreateRun(plain.ToString(), bold, italic, strike, link, code: false));
            plain.Clear();
        }

        while (i < text.Length)
        {
            var c = text[i];

            // Escape con barra invertida.
            if (c == '\\' && i + 1 < text.Length && IsEscapable(text[i + 1]))
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // Código en línea con backticks.
            if (c == '`')
            {
                var tickCount = CountRun(text, i, '`');
                var delimiter = new string('`', tickCount);
                var close = text.IndexOf(delimiter, i + tickCount, StringComparison.Ordinal);
                if (close > i + tickCount)
                {
                    FlushPlain();
                    var code = text.Substring(i + tickCount, close - i - tickCount);
                    if (code.Length > 1 && code[0] == ' ' && code[^1] == ' ' && code.Trim().Length > 0)
                        code = code[1..^1];

                    target.Add(CreateRun(code, bold, italic, strike, link, code: true));
                    i = close + tickCount;
                    continue;
                }

                plain.Append(c);
                i++;
                continue;
            }

            // Imagen: ![alt](url) -> mostrar solo el texto alternativo.
            if (c == '!' && i + 1 < text.Length && text[i + 1] == '[')
            {
                if (TryParseLink(text, i + 1, out var altStart, out var altEnd, out _))
                {
                    FlushPlain();
                    var alt = text.Substring(altStart, altEnd - altStart);
                    AppendInlines(alt, target, bold, italic, strike, link: true);
                    i = FindLinkEnd(text, i + 1);
                    continue;
                }
            }

            // Enlace: [texto](url)
            if (c == '[' && TryParseLink(text, i, out var labelStart, out var labelEnd, out var urlEnd))
            {
                FlushPlain();
                var label = text.Substring(labelStart, labelEnd - labelStart);
                var urlStart = labelEnd + 2;
                var url = text.Substring(urlStart, urlEnd - urlStart).Trim();

                if (link || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeMailto))
                {
                    AppendInlines(label, target, bold, italic, strike, link: true);
                }
                else
                {
                    // Avalonia no trae hipervínculo inline: se muestra el texto enlazado con estilo de enlace.
                    AppendInlines(label, target, bold, italic, strike, link: true);
                }

                i = urlEnd + 1;
                continue;
            }

            // Negrita con ** o __
            if ((c == '*' || c == '_') && i + 1 < text.Length && text[i + 1] == c && CanOpenDelimiter(text, i, c, 2))
            {
                var delimiter = c == '*' ? "**" : "__";
                var close = FindClosingDelimiter(text, i + 2, delimiter, c);
                if (close > i + 2)
                {
                    // Caso "**texto *cursiva***": el cierre de la negrita son los dos últimos asteriscos.
                    if (c == '*' && close + 2 < text.Length && text[close + 2] == '*'
                        && CountUnpairedStars(text, i + 2, close) % 2 == 1)
                    {
                        close++; // el último '*' queda dentro de la negrita para cerrar la cursiva
                    }

                    FlushPlain();
                    AppendInlines(text.Substring(i + 2, close - i - 2), target, bold: true, italic, strike, link);
                    i = close + 2;
                    continue;
                }
            }

            // Tachado con ~~
            if (c == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var close = FindClosingDelimiter(text, i + 2, "~~", '~');
                if (close > i + 2)
                {
                    FlushPlain();
                    AppendInlines(text.Substring(i + 2, close - i - 2), target, bold, italic, strike: true, link);
                    i = close + 2;
                    continue;
                }
            }

            // Cursiva con * o _
            if ((c == '*' || c == '_') && CanOpenDelimiter(text, i, c, 1))
            {
                var delimiter = c == '*' ? "*" : "_";
                var close = FindClosingDelimiter(text, i + 1, delimiter, c);
                if (close > i + 1)
                {
                    FlushPlain();
                    AppendInlines(text.Substring(i + 1, close - i - 1), target, bold, italic: true, strike, link);
                    i = close + 1;
                    continue;
                }
            }

            plain.Append(c);
            i++;
        }

        FlushPlain();
    }

    private static Run CreateRun(string text, bool bold, bool italic, bool strike, bool link, bool code)
    {
        var run = new Run
        {
            Text = text,
            Foreground = code ? CodeBrush : link ? LinkBrush : BaseBrush,
        };

        if (code)
            run.FontFamily = MonoFont;
        if (bold)
            run.FontWeight = FontWeight.Bold;
        if (italic)
            run.FontStyle = FontStyle.Italic;
        if (strike || link)
            run.TextDecorations = strike ? TextDecorations.Strikethrough : TextDecorations.Underline;

        return run;
    }

    private static bool CanOpenDelimiter(string text, int index, char delimiter, int length)
    {
        // No abrir "_" dentro de una palabra (ej. variable_name o __construct).
        if (delimiter == '_' && index > 0 && char.IsLetterOrDigit(text[index - 1]))
            return false;

        if (index + length >= text.Length)
            return false;

        var next = text[index + length];
        return !char.IsWhiteSpace(next);
    }

    private static int FindClosingDelimiter(string text, int start, string delimiter, char delimiterChar)
    {
        var i = start;
        while (i < text.Length)
        {
            if (text[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (i + delimiter.Length <= text.Length
                && string.CompareOrdinal(text, i, delimiter, 0, delimiter.Length) == 0
                && i > start)
            {
                // El cierre no puede ir precedido de espacio.
                if (char.IsWhiteSpace(text[i - 1]))
                {
                    i++;
                    continue;
                }

                // Para "_", el cierre no puede ir seguido de letra o dígito.
                if (delimiterChar == '_' && i + delimiter.Length < text.Length
                    && char.IsLetterOrDigit(text[i + delimiter.Length]))
                {
                    i++;
                    continue;
                }

                // Para cursiva "*", evitar cerrar en medio de "**" (eso es negrita).
                if (delimiter.Length == 1 && delimiterChar == '*'
                    && i + 1 < text.Length && text[i + 1] == '*')
                {
                    i += 2;
                    continue;
                }

                return i;
            }

            i++;
        }

        return -1;
    }

    private static bool TryParseLink(string text, int openBracket, out int labelStart, out int labelEnd, out int urlEnd)
    {
        labelStart = openBracket + 1;
        labelEnd = -1;
        urlEnd = -1;

        var depth = 0;
        var i = openBracket;
        while (i < text.Length)
        {
            if (text[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (text[i] == '[')
            {
                depth++;
            }
            else if (text[i] == ']')
            {
                depth--;
                if (depth == 0)
                {
                    labelEnd = i;
                    break;
                }
            }

            i++;
        }

        if (labelEnd < 0 || labelEnd + 1 >= text.Length || text[labelEnd + 1] != '(')
            return false;

        var parenDepth = 0;
        var j = labelEnd + 1;
        while (j < text.Length)
        {
            if (text[j] == '\\')
            {
                j += 2;
                continue;
            }

            if (text[j] == '(')
            {
                parenDepth++;
            }
            else if (text[j] == ')')
            {
                parenDepth--;
                if (parenDepth == 0)
                {
                    urlEnd = j;
                    break;
                }
            }
            else if (text[j] == '\n')
            {
                return false;
            }

            j++;
        }

        return urlEnd > labelEnd + 2;
    }

    private static int FindLinkEnd(string text, int openBracket)
    {
        if (TryParseLink(text, openBracket, out _, out _, out var urlEnd))
            return urlEnd + 1;
        return openBracket + 1;
    }

    private static int CountUnpairedStars(string text, int start, int end)
    {
        var count = 0;
        var i = start;
        while (i < end)
        {
            if (text[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (text[i] == '*' && !(i + 1 < end && text[i + 1] == '*'))
                count++;

            i++;
        }

        return count;
    }

    private static int CountRun(string text, int start, char c)
    {
        var i = start;
        while (i < text.Length && text[i] == c)
            i++;
        return i - start;
    }

    private static bool IsEscapable(char c) =>
        c is '\\' or '`' or '*' or '_' or '~' or '[' or ']' or '(' or ')' or '#' or '-' or '+' or '.' or '!' or '>';
}
