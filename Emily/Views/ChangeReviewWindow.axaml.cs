using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Emily.ViewModels;

namespace Emily.Views;

public partial class ChangeReviewWindow : Window
{
    private const double StackedBreakpoint = 940;

    private ChangeReviewViewModel? _viewModel;
    private double _lastWidth;

    public ChangeReviewWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnSizeChanged;
        Activated += (_, _) => _viewModel?.Reload(keepSelection: true);
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _lastWidth = e.NewSize.Width;
        ApplyResponsiveLayout(_lastWidth);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.CloseRequested -= OnCloseRequested;

        _viewModel = DataContext as ChangeReviewViewModel;

        if (_viewModel is not null)
            _viewModel.CloseRequested += OnCloseRequested;

        ApplyResponsiveLayout(_lastWidth > 0 ? _lastWidth : Width);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (HeaderGrid is null || HeaderTitle is null || HeaderActions is null
            || BodyGrid is null || ListPanel is null || DetailPanel is null)
            return;

        var stacked = width < StackedBreakpoint;

        // Cabecera: título y filtros en dos columnas o apilados.
        HeaderGrid.ColumnDefinitions = stacked
            ? new ColumnDefinitions("*")
            : new ColumnDefinitions("*,Auto");
        HeaderGrid.RowDefinitions = stacked
            ? new RowDefinitions("Auto,Auto")
            : new RowDefinitions("Auto");

        Grid.SetRow(HeaderTitle, 0);
        Grid.SetColumn(HeaderTitle, 0);
        HeaderTitle.Margin = stacked ? new Thickness(0) : new Thickness(0, 0, 12, 0);

        Grid.SetRow(HeaderActions, stacked ? 1 : 0);
        Grid.SetColumn(HeaderActions, stacked ? 0 : 1);
        HeaderActions.HorizontalAlignment = stacked
            ? Avalonia.Layout.HorizontalAlignment.Left
            : Avalonia.Layout.HorizontalAlignment.Right;
        HeaderActions.Margin = stacked ? new Thickness(0, 10, 0, 0) : new Thickness(0);

        // Cuerpo: lista y detalle lado a lado o apilados (lista arriba, con altura máxima).
        BodyGrid.ColumnDefinitions = stacked
            ? new ColumnDefinitions("*")
            : new ColumnDefinitions("330,*");
        BodyGrid.RowDefinitions = stacked
            ? new RowDefinitions("Auto,*")
            : new RowDefinitions("*");

        Grid.SetRow(ListPanel, 0);
        Grid.SetColumn(ListPanel, 0);
        ListPanel.MaxHeight = stacked ? 240 : double.PositiveInfinity;

        Grid.SetRow(DetailPanel, stacked ? 1 : 0);
        Grid.SetColumn(DetailPanel, stacked ? 0 : 1);
        DetailPanel.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness(12, 0, 0, 0);
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _viewModel is null)
            return;

        if (_viewModel.IsConfirmOpen)
        {
            _viewModel.CancelConfirmCommand.Execute(null);
            e.Handled = true;
        }
        else
        {
            _viewModel.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }
}
