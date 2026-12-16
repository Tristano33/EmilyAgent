using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Emily.ViewModels;

namespace Emily.Views;

public partial class ChatPanelView : UserControl
{
    private const double CompactHeaderBreakpoint = 700;

    private MainViewModel? _viewModel;
    private bool _pendingScroll;

    public ChatPanelView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => RequestScrollToEnd();

        if (ChatScrollViewer is not null)
            ChatScrollViewer.LayoutUpdated += OnScrollViewerLayoutUpdated;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < CompactHeaderBreakpoint;

        if (NewSessionButtonLabel is not null)
        {
            NewSessionButtonLabel.IsVisible = !compact;
        }

        NewSessionButton?.Classes.Set("compact", compact);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.ChatUpdated -= OnChatUpdated;

        _viewModel = DataContext as MainViewModel;

        if (_viewModel is not null)
            _viewModel.ChatUpdated += OnChatUpdated;

        RequestScrollToEnd();
    }

    private void OnChatUpdated(object? sender, EventArgs e)
    {
        RequestScrollToEnd();
    }

    private void RequestScrollToEnd()
    {
        _pendingScroll = true;
    }

    private void OnScrollViewerLayoutUpdated(object? sender, EventArgs e)
    {
        if (!_pendingScroll || ChatScrollViewer is null)
            return;

        _pendingScroll = false;
        ChatScrollViewer.ScrollToEnd();
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return;

        if (DataContext is MainViewModel viewModel && viewModel.SendMessageCommand.CanExecute(null))
        {
            viewModel.SendMessageCommand.Execute(null);
        }

        e.Handled = true;
    }
}
