using System;
using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;

namespace Emily.ViewModels;

public partial class SessionViewModel : ViewModelBase
{
    private readonly Session _model;
    private readonly Action<SessionViewModel> _onSelected;
    private readonly Action<SessionViewModel> _onRename;
    private readonly Action<SessionViewModel> _onDelete;

    public string Id => _model.Id;
    public string Title => _model.Title;
    public string UpdatedLabel => _model.UpdatedLabel;
    public string Summary => _model.Summary;
    public bool IsCorrupted => _model.IsCorrupted;
    public string RecoveryNote => _model.RecoveryNote;

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = [];

    public bool IsHistoryLoaded { get; set; }

    [ObservableProperty]
    private AgentModeKind _mode;

    [ObservableProperty]
    private bool _isSelected;

    public string ModeLabel => Mode switch
    {
        AgentModeKind.Refactor => "Refactor",
        AgentModeKind.Sanitization => "Sanitización",
        _ => "Desarrollo"
    };

    public string MetaText => IsCorrupted
        ? $"⚠ {UpdatedLabel} · {Summary}"
        : string.IsNullOrWhiteSpace(Summary)
            ? UpdatedLabel
            : $"{UpdatedLabel} · {Summary}";

    public IRelayCommand SelectCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand DeleteCommand { get; }

    public SessionViewModel(
        Session model,
        Action<SessionViewModel> onSelected,
        Action<SessionViewModel> onRename,
        Action<SessionViewModel> onDelete)
    {
        _model = model;
        _onSelected = onSelected;
        _onRename = onRename;
        _onDelete = onDelete;
        _mode = model.Mode;
        SelectCommand = new RelayCommand(() => _onSelected(this));
        RenameCommand = new RelayCommand(() => _onRename(this));
        DeleteCommand = new RelayCommand(() => _onDelete(this));
    }

    /// <summary>Actualiza el título tras renombrar la sesión.</summary>
    public void Rename(string title)
    {
        _model.Title = title;
        Refresh();
    }

    /// <summary>Relee del modelo los campos mutables (título, resumen, fecha) tras persistir mensajes.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(UpdatedLabel));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(IsCorrupted));
        OnPropertyChanged(nameof(RecoveryNote));
        OnPropertyChanged(nameof(ModeLabel));
    }

    partial void OnModeChanged(AgentModeKind value)
    {
        _model.Mode = value;
        OnPropertyChanged(nameof(ModeLabel));
    }
}
