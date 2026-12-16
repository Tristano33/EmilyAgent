using Avalonia;
using Avalonia.Controls;

namespace Emily.Views;

public partial class TopBarView : UserControl
{
    private const double CompactBreakpoint = 1120;
    private const double NarrowBreakpoint = 1040;

    public TopBarView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;

        if (TaglineChip is not null)
            TaglineChip.IsVisible = width >= CompactBreakpoint;

        if (ModelLabel is not null)
            ModelLabel.IsVisible = width >= NarrowBreakpoint;

        if (ProjectLabel is not null)
            ProjectLabel.IsVisible = width >= NarrowBreakpoint;

        if (ProjectPathText is not null)
            ProjectPathText.MaxWidth = width >= CompactBreakpoint ? 230 : 150;

        if (ModelNameText is not null)
            ModelNameText.MaxWidth = width >= CompactBreakpoint ? 170 : 110;
    }
}
