using Emily.Services.Changes;

namespace Emily.ViewModels;

public sealed class DiffLineViewModel
{
    public string Text { get; }
    public string Marker { get; }
    public string OldLineLabel { get; }
    public string NewLineLabel { get; }
    public string Background { get; }
    public string MarkerBrush { get; }
    public string LineNumberBrush { get; }
    public string TextBrush { get; }
    public bool IsSeparator { get; }

    public DiffLineViewModel(DiffLine line)
    {
        IsSeparator = line.Kind == DiffLineKind.Separator;
        Text = line.Text;
        OldLineLabel = line.OldLine?.ToString() ?? "";
        NewLineLabel = line.NewLine?.ToString() ?? "";

        switch (line.Kind)
        {
            case DiffLineKind.Added:
                Marker = "+";
                Background = "#132A1B";
                MarkerBrush = "#3FB950";
                LineNumberBrush = "#4F7A5A";
                TextBrush = "#D7F5DD";
                break;
            case DiffLineKind.Removed:
                Marker = "-";
                Background = "#2D1719";
                MarkerBrush = "#F85149";
                LineNumberBrush = "#7A464B";
                TextBrush = "#F8D7D5";
                break;
            case DiffLineKind.Separator:
                Marker = "";
                Background = "#10141C";
                MarkerBrush = "#5E677B";
                LineNumberBrush = "#4E586E";
                TextBrush = "#7C8599";
                break;
            default:
                Marker = " ";
                Background = "Transparent";
                MarkerBrush = "#5E677B";
                LineNumberBrush = "#4E586E";
                TextBrush = "#C3CAD8";
                break;
        }
    }
}
