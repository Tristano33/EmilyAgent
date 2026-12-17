using System;
using Avalonia.Controls;
using Avalonia.Input;
using Emily.ViewModels;

namespace Emily.Views;

public partial class DashboardWindow : Window
{
    private ProjectDashboardViewModel? _viewModel;

    public DashboardWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.CloseRequested -= OnCloseRequested;

        _viewModel = DataContext as ProjectDashboardViewModel;

        if (_viewModel is not null)
            _viewModel.CloseRequested += OnCloseRequested;
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        _viewModel?.CloseCommand.Execute(null);
        e.Handled = true;
    }
}
