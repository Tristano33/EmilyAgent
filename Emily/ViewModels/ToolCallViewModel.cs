using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Emily.ViewModels;

public partial class ToolCallViewModel : ViewModelBase
{
    private const int CompactPreviewLimit = 220;
    private const int ExpandedPreviewLimit = 12000;

    public string CallId { get; }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string _argumentsPreview;

    [ObservableProperty]
    private string _result = "";

    [ObservableProperty]
    private bool _isRunning = true;

    [ObservableProperty]
    private bool _isError;

    [ObservableProperty]
    private bool _isExpanded;

    public bool HasArguments => !string.IsNullOrWhiteSpace(ArgumentsPreview);
    public bool HasResult => !IsRunning && !string.IsNullOrWhiteSpace(Result);
    public string StatusText => IsRunning ? "ejecutando…" : IsError ? "error" : "listo";
    public string StatusBrush => IsRunning ? "#8FBFFF" : IsError ? "#F85149" : "#3FB950";

    /// <summary>Salida compacta: JSON minificado, líneas vacías repetidas eliminadas y resumen colapsado si es larga.</summary>
    public string ResultPreview
    {
        get
        {
            if (IsRunning || string.IsNullOrWhiteSpace(Result))
                return "";

            var compact = BuildCompactResult();
            if (compact.Length == 0)
                return "";

            if (!HasLongResult)
                return compact;

            if (!IsExpanded)
                return Summarize(compact);

            return compact.Length <= ExpandedPreviewLimit
                ? compact
                : compact[..ExpandedPreviewLimit] + "\n… (resultado truncado)";
        }
    }

    public bool HasLongResult
    {
        get
        {
            if (IsRunning || string.IsNullOrWhiteSpace(Result))
                return false;

            return BuildCompactResult().Length > CompactPreviewLimit;
        }
    }

    public string ExpandToggleLabel => IsExpanded ? "Ocultar salida" : "Ver salida completa";
    public double ResultMaxHeight => IsExpanded ? 260 : 120;

    public ToolCallViewModel(string callId, string name, string argumentsJson)
    {
        CallId = callId ?? "";
        _name = name ?? "";
        _argumentsPreview = Truncate(argumentsJson ?? "", 300);
        OnPropertyChanged(nameof(HasArguments));
    }

    public void Complete(string result, bool isError)
    {
        Result = result ?? "";
        IsError = isError;
        IsRunning = false;
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
    }

    partial void OnArgumentsPreviewChanged(string value) => OnPropertyChanged(nameof(HasArguments));

    partial void OnResultChanged(string value)
    {
        OnPropertyChanged(nameof(ResultPreview));
        OnPropertyChanged(nameof(HasLongResult));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(ExpandToggleLabel));
        OnPropertyChanged(nameof(ResultMaxHeight));
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(ResultPreview));
        OnPropertyChanged(nameof(HasLongResult));
    }

    partial void OnIsErrorChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
    }

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ResultPreview));
        OnPropertyChanged(nameof(ExpandToggleLabel));
        OnPropertyChanged(nameof(ResultMaxHeight));
    }

    private string BuildCompactResult()
    {
        var raw = Result.Replace("\r\n", "\n").Replace('\r', '\n');
        var trimmed = raw.Trim();

        // Si la salida es JSON (típico de MCP), se minifica en una sola línea.
        if (trimmed.Length > 0 && (trimmed[0] == '{' || trimmed[0] == '['))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                trimmed = JsonSerializer.Serialize(document.RootElement);
            }
            catch (JsonException)
            {
                // No es JSON válido: se deja el texto normal.
            }
        }

        var builder = new StringBuilder(raw.Length);
        var previousBlank = false;

        foreach (var line in trimmed.Split('\n'))
        {
            var clean = line.TrimEnd();
            var blank = string.IsNullOrWhiteSpace(clean);
            if (blank && previousBlank)
                continue;

            if (builder.Length > 0)
                builder.Append('\n');
            builder.Append(clean);
            previousBlank = blank;
        }

        return builder.ToString().Trim();
    }

    private static string Summarize(string compact)
    {
        var lines = compact.Split('\n');
        var first = lines[0].Trim();
        if (first.Length > 140)
            first = first[..140] + "…";

        var lineLabel = lines.Length == 1 ? "1 línea" : $"{lines.Length} líneas";
        return $"{first}\n… {lineLabel} · {compact.Length:N0} caracteres";
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";
}
