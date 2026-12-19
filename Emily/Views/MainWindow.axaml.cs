using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Emily.ViewModels;

namespace Emily.Views;

public partial class MainWindow : Window
{
    private const double WideBreakpoint = 1380;
    private const double MediumBreakpoint = 1200;

    private MainViewModel? _viewModel;
    private double _lastWidth;
    private bool _wasNarrow;
    private bool _autoHiddenInspector;
    private bool _isApplyingAutoHide;

    public MainWindow()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        DataContextChanged += OnDataContextChanged;
        Closing += (_, _) => _viewModel?.FlushActiveSession();
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ReviewChangesRequested -= OnReviewChangesRequested;
            _viewModel.DashboardRequested -= OnDashboardRequested;
        }

        _viewModel = DataContext as MainViewModel;

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ReviewChangesRequested += OnReviewChangesRequested;
            _viewModel.DashboardRequested += OnDashboardRequested;
        }

        ApplyResponsiveLayout(_lastWidth > 0 ? _lastWidth : Width);
    }

    private void OnReviewChangesRequested(string? proposalId)
    {
        if (_viewModel is null)
            return;

        var reviewViewModel = _viewModel.CreateChangeReview(proposalId);
        if (reviewViewModel is null)
            return;

        reviewViewModel.ChangesChanged += (_, _) => _viewModel?.RefreshProposalsFromStorage();

        var window = new ChangeReviewWindow
        {
            DataContext = reviewViewModel
        };
        window.Show(this);
    }

    private void OnDashboardRequested()
    {
        if (_viewModel is null)
            return;

        var dashboardViewModel = _viewModel.CreateDashboard();
        if (dashboardViewModel is null)
            return;

        dashboardViewModel.SecurityUpdated += (_, _) => _viewModel?.RefreshSecurityFromStorage();
        dashboardViewModel.RunAiSecurityAnalysisAsync = _viewModel.RunSecurityAnalysisAsync;
        dashboardViewModel.RunAiSecurityFixAsync = _viewModel.RunSecurityFixAsync;

        var window = new DashboardWindow
        {
            DataContext = dashboardViewModel
        };
        window.Show(this);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MainViewModel.IsSidebarVisible) or nameof(MainViewModel.IsInspectorVisible)))
            return;

        // Si el usuario cambia la visibilidad a mano, dejamos de tratarla como auto-ocultada.
        if (e.PropertyName == nameof(MainViewModel.IsInspectorVisible) && !_isApplyingAutoHide)
            _autoHiddenInspector = false;

        ApplyResponsiveLayout(_lastWidth);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _viewModel is null)
            return;

        if (_viewModel.IsConfirmOpen)
        {
            _viewModel.CancelConfirmCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsNameEditorOpen)
        {
            _viewModel.CancelNameEditCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsToolApprovalOpen)
        {
            _viewModel.DenyToolCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsSettingsOpen)
        {
            _viewModel.CloseSettingsCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _lastWidth = e.NewSize.Width;
        var isNarrow = _lastWidth < MediumBreakpoint;

        // Auto-ocultar el panel de inspección solo al cruzar el umbral hacia estrecho.
        if (isNarrow && !_wasNarrow && _viewModel?.IsInspectorVisible == true)
        {
            SetInspectorVisible(false, auto: true);
            _autoHiddenInspector = true;
        }
        else if (!isNarrow && _wasNarrow && _autoHiddenInspector)
        {
            SetInspectorVisible(true, auto: true);
            _autoHiddenInspector = false;
        }

        _wasNarrow = isNarrow;
        ApplyResponsiveLayout(_lastWidth);
    }

    private void SetInspectorVisible(bool visible, bool auto)
    {
        if (_viewModel is null)
            return;

        _isApplyingAutoHide = auto;
        _viewModel.IsInspectorVisible = visible;
        _isApplyingAutoHide = false;
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (BodyGrid is null || Sidebar is null || ContextPanel is null)
            return;

        var sidebarVisible = _viewModel?.IsSidebarVisible ?? true;
        var inspectorVisible = _viewModel?.IsInspectorVisible ?? true;
        var isWide = width >= WideBreakpoint;
        var isMedium = width >= MediumBreakpoint;

        Sidebar.IsVisible = sidebarVisible;
        ContextPanel.IsVisible = inspectorVisible;

        BodyGrid.ColumnDefinitions[0].Width = sidebarVisible
            ? new GridLength(isWide ? 250 : isMedium ? 230 : 220)
            : new GridLength(0);

        BodyGrid.ColumnDefinitions[2].Width = inspectorVisible
            ? new GridLength(isWide ? 340 : 300)
            : new GridLength(0);
    }
}
