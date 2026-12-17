using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;
using Emily.Services.Changes;

namespace Emily.ViewModels;

/// <summary>
/// Estado de la ventana de revisión detallada: lista de cambios agrupados por conjunto,
/// diff del archivo seleccionado y acciones de aplicar, descartar y revertir.
/// </summary>
public sealed partial class ChangeReviewViewModel : ViewModelBase
{
    private readonly string _projectId;
    private readonly string _projectPath;
    private readonly string? _sessionId;
    private readonly IChangeProposalService _service;
    private readonly List<ChangeReviewItemViewModel> _all = [];
    private Action? _pendingConfirm;
    private bool _suppressFilterApply;

    public ObservableCollection<ChangeReviewItemViewModel> Proposals { get; } = [];
    public ObservableCollection<DiffLineViewModel> DiffLines { get; } = [];

    public event EventHandler? CloseRequested;
    public event EventHandler? ChangesChanged;

    public string ProjectName { get; }
    public string ProjectPath => _projectPath;

    [ObservableProperty]
    private ChangeReviewItemViewModel? _selectedProposal;

    [ObservableProperty]
    private string _changeFilter = "Pending";

    [ObservableProperty]
    private string _statusMessage = "";

    [ObservableProperty]
    private bool _statusIsError;

    [ObservableProperty]
    private bool _hasDiffLines;

    [ObservableProperty]
    private string _diffEmptyMessage = "";

    [ObservableProperty]
    private bool _isConfirmOpen;

    [ObservableProperty]
    private string _confirmTitle = "";

    [ObservableProperty]
    private string _confirmMessage = "";

    [ObservableProperty]
    private string _confirmAcceptLabel = "Aceptar";

    public bool HasSelection => SelectedProposal is not null;
    public string SelectedFilePath => SelectedProposal?.FilePath ?? "";
    public string SelectedSummary => SelectedProposal is null
        ? ""
        : $"{SelectedProposal.KindLabel} · {SelectedProposal.AddedLabel} {SelectedProposal.RemovedLabel}";
    public string SelectedStatusLabel => SelectedProposal?.StatusLabel ?? "";
    public string SelectedStatusBrush => SelectedProposal?.StatusBrush ?? "#D29922";
    public string SelectedNote => SelectedProposal?.Note ?? "";
    public bool HasSelectedNote => !string.IsNullOrWhiteSpace(SelectedNote);
    public string SelectedGroupTitle => SelectedProposal is { HasGroupHeader: true }
        ? SelectedProposal.GroupHeader
        : "";
    public bool HasSelectedGroupTitle => SelectedGroupTitle.Length > 0;
    public bool CanApplySelected => SelectedProposal?.CanApply ?? false;
    public bool CanDiscardSelected => SelectedProposal?.CanDiscard ?? false;
    public bool CanRevertSelected => SelectedProposal?.CanRevert ?? false;

    public bool IsPendingFilterSelected => ChangeFilter == "Pending";
    public bool IsAppliedFilterSelected => ChangeFilter == "Applied";
    public bool IsHistoryFilterSelected => ChangeFilter == "History";
    public string PendingFilterLabel => $"Pendientes {_all.Count(p => p.CanApply)}";
    public string AppliedFilterLabel => $"Aplicados {_all.Count(p => p.CanRevert)}";
    public string HistoryFilterLabel => $"Historial {_all.Count(p => !p.CanApply && !p.CanRevert)}";
    public bool HasItems => Proposals.Count > 0;

    public string EmptyText => ChangeFilter switch
    {
        "Pending" => "No hay cambios pendientes.",
        "Applied" => "No hay cambios aplicados todavía.",
        _ => "Sin cambios descartados ni revertidos."
    };

    public string ApplyPendingLabel
    {
        get
        {
            var count = _all.Count(p => p.CanApply);
            return count == 1 ? "Aplicar 1 pendiente" : $"Aplicar {count} pendientes";
        }
    }

    public bool CanApplyPending => _all.Any(p => p.CanApply);

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public string StatusForeground => StatusIsError ? "#FF8A80" : "#A9B2C5";
    public string StatusBackground => StatusIsError ? "#2A181B" : "#11151E";
    public string StatusBorderBrush => StatusIsError ? "#7A2A26" : "#2A3142";

    public ICommand CloseCommand { get; }
    public ICommand AcceptConfirmCommand { get; }
    public ICommand CancelConfirmCommand { get; }
    public ICommand SelectFilterCommand { get; }
    public ICommand ApplySelectedCommand { get; }
    public ICommand DiscardSelectedCommand { get; }
    public ICommand RevertSelectedCommand { get; }
    public ICommand ApplyAllPendingCommand { get; }

    public ChangeReviewViewModel(
        string projectId,
        string projectName,
        string projectPath,
        IChangeProposalService service,
        string? initialProposalId = null,
        string? sessionId = null)
    {
        _projectId = projectId;
        _projectPath = projectPath;
        _sessionId = sessionId;
        _service = service;
        ProjectName = projectName;

        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty));
        AcceptConfirmCommand = new RelayCommand(AcceptConfirm);
        CancelConfirmCommand = new RelayCommand(CancelConfirm);
        SelectFilterCommand = new RelayCommand<string>(SelectFilter);
        ApplySelectedCommand = new RelayCommand(ApplySelected);
        DiscardSelectedCommand = new RelayCommand(DiscardSelected);
        RevertSelectedCommand = new RelayCommand(RequestRevertSelected);
        ApplyAllPendingCommand = new RelayCommand(ApplyAllPending);

        LoadFromService();
        var initial = initialProposalId is null
            ? null
            : _all.FirstOrDefault(p => string.Equals(p.Id, initialProposalId, StringComparison.Ordinal));

        _suppressFilterApply = true;
        ChangeFilter = initial?.Model.Status switch
        {
            ChangeProposalStatus.Pending => "Pending",
            ChangeProposalStatus.Applied => "Applied",
            ChangeProposalStatus.Discarded or ChangeProposalStatus.Reverted => "History",
            _ => DefaultFilter()
        };
        _suppressFilterApply = false;

        ApplyFilter(initial?.Id);
        NotifyFilterState();
    }

    public void Reload(bool keepSelection = true)
    {
        var previousId = keepSelection ? SelectedProposal?.Id : null;
        LoadFromService();

        _suppressFilterApply = true;
        if (ChangeFilter == "Pending" &&
            _all.Count > 0 &&
            !_all.Any(p => p.CanApply))
        {
            ChangeFilter = _all.Any(p => p.CanRevert) ? "Applied" : "History";
        }
        _suppressFilterApply = false;

        ApplyFilter(previousId);
        NotifyFilterState();
        ChangesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LoadFromService()
    {
        _all.Clear();

        IReadOnlyList<ChangeProposal> stored;
        try
        {
            stored = _service.GetProposals(_projectId, _sessionId);
        }
        catch (Exception ex)
        {
            SetStatus($"No se pudieron leer los cambios: {ex.Message}", true);
            return;
        }

        foreach (var proposal in stored)
        {
            // Las propuestas sin sesión (formato anterior) se muestran en cualquier sesión.
            if (!string.IsNullOrEmpty(_sessionId) &&
                !string.IsNullOrEmpty(proposal.SessionId) &&
                !string.Equals(proposal.SessionId, _sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            _all.Add(new ChangeReviewItemViewModel(proposal));
        }
    }

    private string DefaultFilter()
    {
        if (_all.Any(p => p.CanApply))
            return "Pending";
        if (_all.Any(p => p.CanRevert))
            return "Applied";
        return _all.Count > 0 ? "History" : "Pending";
    }

    private void SelectFilter(string? filter)
    {
        if (filter is "Pending" or "Applied" or "History")
            ChangeFilter = filter;
    }

    partial void OnChangeFilterChanged(string value)
    {
        NotifyFilterState();
        if (!_suppressFilterApply)
            ApplyFilter(SelectedProposal?.Id);
    }

    private void NotifyFilterState()
    {
        OnPropertyChanged(nameof(IsPendingFilterSelected));
        OnPropertyChanged(nameof(IsAppliedFilterSelected));
        OnPropertyChanged(nameof(IsHistoryFilterSelected));
        OnPropertyChanged(nameof(PendingFilterLabel));
        OnPropertyChanged(nameof(AppliedFilterLabel));
        OnPropertyChanged(nameof(HistoryFilterLabel));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(ApplyPendingLabel));
        OnPropertyChanged(nameof(CanApplyPending));
    }

    private void ApplyFilter(string? preferredId)
    {
        var filtered = _all.Where(p => ChangeFilter switch
        {
            "Pending" => p.CanApply,
            "Applied" => p.CanRevert,
            "History" => !p.CanApply && !p.CanRevert,
            _ => true
        }).ToList();

        var items = new List<ChangeReviewItemViewModel>(filtered.Count);
        for (var index = 0; index < filtered.Count; index++)
        {
            var proposal = filtered[index];
            var groupId = proposal.Model.GroupId ?? "";
            var groupHeader = "";
            var batchPosition = "";

            if (groupId.Length > 0)
            {
                var groupIndices = new List<int>();
                for (var other = 0; other < filtered.Count; other++)
                {
                    if (string.Equals(filtered[other].Model.GroupId, groupId, StringComparison.Ordinal))
                        groupIndices.Add(other);
                }

                if (groupIndices.Count > 0 && groupIndices[0] == index)
                {
                    groupHeader = string.IsNullOrWhiteSpace(proposal.Model.GroupTitle)
                        ? "Conjunto de cambios"
                        : proposal.Model.GroupTitle.Trim();
                }

                if (groupIndices.Count > 1)
                    batchPosition = $"Archivo {groupIndices.IndexOf(index) + 1} de {groupIndices.Count}";
            }

            items.Add(new ChangeReviewItemViewModel(proposal.Model, groupHeader, batchPosition));
        }

        Proposals.Clear();
        foreach (var item in items)
            Proposals.Add(item);

        SelectedProposal = preferredId is null
            ? items.FirstOrDefault()
            : items.FirstOrDefault(i => string.Equals(i.Id, preferredId, StringComparison.Ordinal)) ?? items.FirstOrDefault();

        OnPropertyChanged(nameof(HasItems));
        NotifyFilterState();
    }

    partial void OnSelectedProposalChanged(ChangeReviewItemViewModel? value)
    {
        UpdateDiff();
    }

    private void UpdateDiff()
    {
        DiffLines.Clear();
        var item = SelectedProposal;

        if (item is null)
        {
            HasDiffLines = false;
            DiffEmptyMessage = "";
            NotifySelectionState();
            return;
        }

        try
        {
            var result = LineDiff.Compute(
                item.Model.ExistedBefore ? item.Model.OriginalContent : "",
                item.Model.ProposedContent);
            foreach (var line in LineDiff.BuildHunks(result.Lines))
                DiffLines.Add(new DiffLineViewModel(line));

            HasDiffLines = DiffLines.Count > 0;
            DiffEmptyMessage = HasDiffLines ? "" : "El archivo no tiene diferencias visibles.";
        }
        catch (Exception ex)
        {
            HasDiffLines = false;
            DiffEmptyMessage = $"No se pudo generar el diff: {ex.Message}";
        }

        NotifySelectionState();
    }

    private void NotifySelectionState()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedFilePath));
        OnPropertyChanged(nameof(SelectedSummary));
        OnPropertyChanged(nameof(SelectedStatusLabel));
        OnPropertyChanged(nameof(SelectedStatusBrush));
        OnPropertyChanged(nameof(SelectedNote));
        OnPropertyChanged(nameof(HasSelectedNote));
        OnPropertyChanged(nameof(SelectedGroupTitle));
        OnPropertyChanged(nameof(HasSelectedGroupTitle));
        OnPropertyChanged(nameof(CanApplySelected));
        OnPropertyChanged(nameof(CanDiscardSelected));
        OnPropertyChanged(nameof(CanRevertSelected));
        OnPropertyChanged(nameof(ApplyPendingLabel));
        OnPropertyChanged(nameof(CanApplyPending));
    }

    private void ApplySelected()
    {
        var item = SelectedProposal;
        if (item is null || !item.CanApply)
            return;

        try
        {
            _service.Apply(_projectId, _projectPath, item.Id, _sessionId);
            SetStatus($"Cambio aplicado: {item.FilePath}", false);
        }
        catch (Exception ex)
        {
            SetStatus($"No se pudo aplicar {item.FilePath}: {ex.Message}", true);
        }

        Reload();
    }

    private void DiscardSelected()
    {
        var item = SelectedProposal;
        if (item is null || !item.CanDiscard)
            return;

        try
        {
            _service.Discard(_projectId, item.Id, _sessionId);
            SetStatus($"Cambio descartado: {item.FilePath}", false);
        }
        catch (Exception ex)
        {
            SetStatus($"No se pudo descartar {item.FilePath}: {ex.Message}", true);
        }

        Reload();
    }

    private void RequestRevertSelected()
    {
        var item = SelectedProposal;
        if (item is null || !item.CanRevert)
            return;

        var id = item.Id;
        var path = item.FilePath;
        _pendingConfirm = () => ExecuteRevert(id);
        ConfirmTitle = "Revertir cambio";
        ConfirmMessage = item.Model.ExistedBefore
            ? $"Se restaurará el contenido anterior de «{path}» y se quitará lo aplicado."
            : $"Se eliminará «{path}», el archivo que se creó al aplicar este cambio.";
        ConfirmAcceptLabel = "Revertir";
        IsConfirmOpen = true;
    }

    private void ExecuteRevert(string proposalId)
    {
        var filePath = _all.FirstOrDefault(p => string.Equals(p.Id, proposalId, StringComparison.Ordinal))?.FilePath ?? proposalId;

        try
        {
            _service.Revert(_projectId, _projectPath, proposalId, _sessionId);
            SetStatus($"Cambio revertido: {filePath}", false);
        }
        catch (Exception ex)
        {
            SetStatus($"No se pudo revertir {filePath}: {ex.Message}", true);
        }

        Reload();
    }

    private void ApplyAllPending()
    {
        var pending = _all.Where(p => p.CanApply).ToList();
        if (pending.Count == 0)
        {
            SetStatus("No hay cambios pendientes de aplicar.", false);
            return;
        }

        var ids = pending.Select(p => p.Id).ToList();
        var fileList = string.Join("\n", pending.Select(p => "· " + p.FilePath));
        _pendingConfirm = () => ExecuteApplyAll(ids);
        ConfirmTitle = pending.Count == 1 ? "Aplicar cambio pendiente" : $"Aplicar {pending.Count} cambios pendientes";
        ConfirmMessage = $"Se escribirán en el proyecto:\n{fileList}\n\nCada archivo guarda una copia de seguridad para poder revertir.";
        ConfirmAcceptLabel = pending.Count == 1 ? "Aplicar cambio" : "Aplicar cambios";
        IsConfirmOpen = true;
    }

    private void ExecuteApplyAll(IReadOnlyList<string> proposalIds)
    {
        var applied = 0;
        var errors = new List<string>();

        foreach (var proposalId in proposalIds)
        {
            var filePath = _all.FirstOrDefault(p => string.Equals(p.Id, proposalId, StringComparison.Ordinal))?.FilePath ?? proposalId;
            try
            {
                _service.Apply(_projectId, _projectPath, proposalId, _sessionId);
                applied++;
            }
            catch (Exception ex)
            {
                errors.Add($"{filePath}: {ex.Message}");
            }
        }

        if (errors.Count == 0)
            SetStatus(applied == 1 ? "1 cambio aplicado." : $"{applied} cambios aplicados.", false);
        else
            SetStatus($"{applied} aplicados, {errors.Count} con error. {errors[0]}", true);

        Reload();
    }

    private void AcceptConfirm()
    {
        var action = _pendingConfirm;
        IsConfirmOpen = false;
        _pendingConfirm = null;
        action?.Invoke();
    }

    private void CancelConfirm()
    {
        IsConfirmOpen = false;
        _pendingConfirm = null;
    }

    private void SetStatus(string message, bool isError)
    {
        StatusIsError = isError;
        StatusMessage = message;
    }

    partial void OnStatusMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatus));
    }

    partial void OnStatusIsErrorChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusForeground));
        OnPropertyChanged(nameof(StatusBackground));
        OnPropertyChanged(nameof(StatusBorderBrush));
    }
}
