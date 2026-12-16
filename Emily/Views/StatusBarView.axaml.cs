using Avalonia;
using Avalonia.Controls;

namespace Emily.Views;

public partial class StatusBarView : UserControl
{
    private const double HideStackBreakpoint = 1300;
    private const double HideMcpBreakpoint = 1100;
    private const double HideCacheBreakpoint = 900;

    public StatusBarView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;

        if (StackText is not null)
            StackText.IsVisible = width >= HideStackBreakpoint;
        if (McpText is not null)
            McpText.IsVisible = width >= HideMcpBreakpoint;
        if (CacheText is not null)
            CacheText.IsVisible = width >= HideCacheBreakpoint;
        if (BranchText is not null)
            BranchText.MaxWidth = width >= HideStackBreakpoint ? 240 : width >= HideMcpBreakpoint ? 320 : double.PositiveInfinity;
    }
}
