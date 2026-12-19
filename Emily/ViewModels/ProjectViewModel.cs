using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;

namespace Emily.ViewModels;

public partial class ProjectViewModel : ViewModelBase
{
    private readonly Project _model;
    private readonly Action<ProjectViewModel, SessionViewModel> _onSelectSession;
    private readonly Action<ProjectViewModel> _onNewSession;
    private readonly Action<ProjectViewModel> _onRenameProject;
    private readonly Action<ProjectViewModel> _onDeleteProject;
    private readonly Action<ProjectViewModel, SessionViewModel> _onRenameSession;
    private readonly Action<ProjectViewModel, SessionViewModel> _onDeleteSession;
    private readonly Action<ProjectViewModel> _onRepairSessions;

    public Project Model => _model;
    public string Id => _model.Id;
    public string Name => _model.Name;
    public string Path => _model.Path;
    public ProjectInfo Info => _model.Info;
    public IReadOnlyList<string> Stack => _model.Stack;
    public string StackSummary => string.Join(" · ", Stack);

    public ObservableCollection<SessionViewModel> Sessions { get; } = [];

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isActive;

    public string SessionsLabel => Sessions.Count == 1 ? "1 sesión" : $"{Sessions.Count} sesiones";

    public string SummaryLine => $"{SessionsLabel} · última {Sessions.FirstOrDefault()?.UpdatedLabel ?? "—"}";

    public string Chevron => IsExpanded ? "▾" : "▸";

    public string NewSessionLabel => $"＋  Nueva sesión en {Name}";

    public IRelayCommand ToggleExpandCommand { get; }
    public IRelayCommand NewSessionCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand RepairSessionsCommand { get; }

    public bool HasDamagedSessions => _model.Sessions.Any(s => s.IsCorrupted);

    public ProjectViewModel(
        Project model,
        Action<ProjectViewModel, SessionViewModel> onSelectSession,
        Action<ProjectViewModel> onNewSession,
        Action<ProjectViewModel> onRenameProject,
        Action<ProjectViewModel> onDeleteProject,
        Action<ProjectViewModel, SessionViewModel> onRenameSession,
        Action<ProjectViewModel, SessionViewModel> onDeleteSession,
        Action<ProjectViewModel> onRepairSessions)
    {
        _model = model;
        _onSelectSession = onSelectSession;
        _onNewSession = onNewSession;
        _onRenameProject = onRenameProject;
        _onDeleteProject = onDeleteProject;
        _onRenameSession = onRenameSession;
        _onDeleteSession = onDeleteSession;
        _onRepairSessions = onRepairSessions;

        foreach (var session in model.Sessions)
        {
            Sessions.Add(CreateSessionViewModel(session));
        }

        ToggleExpandCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        NewSessionCommand = new RelayCommand(() => _onNewSession(this));
        RenameCommand = new RelayCommand(() => _onRenameProject(this));
        DeleteCommand = new RelayCommand(() => _onDeleteProject(this));
        RepairSessionsCommand = new RelayCommand(() => _onRepairSessions(this));
    }

    public SessionViewModel AddSession(Session session)
    {
        var viewModel = CreateSessionViewModel(session);
        Sessions.Insert(0, viewModel);
        NotifySessionsChanged();
        return viewModel;
    }

    public void RemoveSession(SessionViewModel session)
    {
        Sessions.Remove(session);
        NotifySessionsChanged();
    }

    /// <summary>Actualiza el nombre tras renombrar el proyecto.</summary>
    public void Rename(string name)
    {
        _model.Name = name;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(NewSessionLabel));
    }

    public void NotifySessionsChanged()
    {
        OnPropertyChanged(nameof(SessionsLabel));
        OnPropertyChanged(nameof(SummaryLine));
        OnPropertyChanged(nameof(HasDamagedSessions));
    }

    /// <summary>Reconstruye la lista visible de sesiones tras reparar la caché o los journals.</summary>
    public void ReloadSessions()
    {
        Sessions.Clear();
        foreach (var session in _model.Sessions)
            Sessions.Add(CreateSessionViewModel(session));
        NotifySessionsChanged();
    }

    private SessionViewModel CreateSessionViewModel(Session session) =>
        new(session,
            selected => _onSelectSession(this, selected),
            renamed => _onRenameSession(this, renamed),
            deleted => _onDeleteSession(this, deleted));

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(Chevron));

    partial void OnIsActiveChanged(bool value) => OnPropertyChanged(nameof(SummaryLine));
}
