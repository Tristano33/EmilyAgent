using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;
using Emily.Services;
using Emily.Services.Changes;
using Emily.Services.Projects;
using Emily.Services.Security;
using Emily.Services.Storage;

namespace Emily.ViewModels;

/// <summary>Elemento de la lista de cambios del dashboard del proyecto.</summary>
public sealed class DashboardChangeItem
{
    public string SessionTitle { get; }
    public string FilePath { get; }
    public string KindLabel { get; }
    public string StatusLabel { get; }
    public string StatusBrush { get; }
    public string LinesLabel { get; }
    public string Note { get; }
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);

    public DashboardChangeItem(string sessionTitle, ChangeProposal proposal)
    {
        SessionTitle = sessionTitle;
        FilePath = proposal.FilePath;
        KindLabel = proposal.IsDeletion ? "eliminado" : proposal.ExistedBefore ? "modificado" : "nuevo";
        StatusLabel = proposal.Status switch
        {
            ChangeProposalStatus.Pending => "Pendiente",
            ChangeProposalStatus.Applied => "Aplicado",
            ChangeProposalStatus.Discarded => "Descartado",
            ChangeProposalStatus.Reverted => "Revertido",
            _ => proposal.Status.ToString()
        };
        StatusBrush = proposal.Status switch
        {
            ChangeProposalStatus.Pending => "#D29922",
            ChangeProposalStatus.Applied => "#3FB950",
            ChangeProposalStatus.Reverted => "#8FBFFF",
            _ => "#8B94A8"
        };
        LinesLabel = $"+{proposal.AddedLines} −{proposal.RemovedLines}";
        Note = proposal.Note ?? "";
    }
}

/// <summary>Contexto inyectado en una sesión: adjuntos, cambios y memoria compactada.</summary>
public sealed class DashboardContextItem
{
    public string SessionTitle { get; }
    public string ModeLabel { get; }
    public string SessionInfoLabel { get; }
    public string AttachmentsLabel { get; }
    public string AttachmentsText { get; }
    public string TouchedFilesLabel { get; }
    public string TouchedFilesText { get; }
    public string MemorySummary { get; }
    public bool HasAttachments => !string.IsNullOrWhiteSpace(AttachmentsText);
    public bool HasTouchedFiles => !string.IsNullOrWhiteSpace(TouchedFilesText);

    public DashboardContextItem(
        Session session,
        IReadOnlyList<SessionAttachment> attachments,
        IReadOnlyList<ChangeProposal> proposals,
        SessionCheckpoint? checkpoint)
    {
        SessionTitle = session.Title;
        ModeLabel = session.Mode switch
        {
            AgentModeKind.Refactor => "Refactor",
            AgentModeKind.Sanitization => "Sanitización",
            _ => "Desarrollo"
        };
        SessionInfoLabel = string.IsNullOrWhiteSpace(session.Summary) ? "Sin mensajes" : session.Summary;
        AttachmentsLabel = attachments.Count == 0
            ? "Sin adjuntos"
            : attachments.Count == 1 ? "1 adjunto" : $"{attachments.Count} adjuntos";
        AttachmentsText = attachments.Count == 0
            ? ""
            : string.Join("\n", attachments.Select(a =>
                $"· {KindLabel(a.Kind)}: {a.Name}"));

        var files = proposals
            .Select(p => p.FilePath)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        TouchedFilesLabel = files.Count == 0
            ? "Sin archivos tocados"
            : files.Count == 1 ? "1 archivo tocado" : $"{files.Count} archivos tocados";
        TouchedFilesText = files.Count == 0 ? "" : string.Join("\n", files.Select(f => "· " + f));

        MemorySummary = checkpoint is not null && !string.IsNullOrWhiteSpace(checkpoint.Summary)
            ? checkpoint.Summary
            : "Sin resumen compactado: el agente usa los mensajes recientes de la sesión.";
    }

    private static string KindLabel(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Folder => "carpeta",
        AttachmentKind.Component => "componente",
        _ => "archivo"
    };
}

/// <summary>Dashboard de un proyecto: cambios, contextos inyectados y seguridad.</summary>
public sealed partial class ProjectDashboardViewModel : ViewModelBase
{
    private readonly Project _project;
    private readonly IChangeProposalService _changes;
    private readonly ISecurityScanner _security;
    private readonly IWorkspaceService _workspace;

    private int _sessionCount;
    private int _changesCount;
    private int _pendingCount;
    private int _appliedCount;
    private int _attachmentCount;
    private int _findingsCount;
    private int _highCount;
    private int _mediumCount;
    private int _lowCount;
    private bool _hasSecurityScan;

    public ObservableCollection<DashboardChangeItem> Changes { get; } = [];
    public ObservableCollection<DashboardContextItem> Contexts { get; } = [];
    public ObservableCollection<SecurityFinding> SecurityFindings { get; } = [];

    public event EventHandler? CloseRequested;
    public event EventHandler? SecurityUpdated;

    public string ProjectName => _project.Name;
    public string ProjectPath => _project.Path;
    public string StackSummary => string.Join(" · ", _project.Stack);
    public string Branch => _project.Info.Branch;
    public string InjectedBaseContext { get; private set; } = "";

    public string SessionsLabel => _sessionCount.ToString();
    public string ChangesLabel => _changesCount.ToString();
    public string ChangesDetailLabel => _changesCount == 0
        ? "Sin cambios propuestos"
        : $"{_pendingCount} pendientes · {_appliedCount} aplicados";
    public string AttachmentsLabel => _attachmentCount.ToString();
    public string AttachmentsDetailLabel => _attachmentCount == 1
        ? "1 adjunto en las sesiones"
        : $"{_attachmentCount} adjuntos en las sesiones";
    public string FindingsLabel => _findingsCount.ToString();
    public string FindingsDetailLabel => !_hasSecurityScan
        ? "Seguridad sin analizar"
        : _findingsCount == 0
            ? "Sin hallazgos"
            : $"{_highCount} altos · {_mediumCount} medios · {_lowCount} bajos";

    public bool HasChanges => Changes.Count > 0;
    public string ChangesEmptyText => "Este proyecto todavía no tiene cambios propuestos en ninguna sesión.";
    public bool HasContexts => Contexts.Count > 0;
    public string ContextsEmptyText => "Este proyecto todavía no tiene sesiones.";

    public bool HasSecurityFindings => SecurityFindings.Count > 0;
    public string SecurityFindingsSummary => _findingsCount == 0
        ? "Sin hallazgos"
        : _findingsCount == 1 ? "1 hallazgo" : $"{_findingsCount} hallazgos";
    public string SecurityEmptyText => !_hasSecurityScan
        ? "Todavía no se ha analizado la seguridad de este proyecto. Pulsa «Analizar seguridad»."
        : "Sin hallazgos de seguridad en el último análisis.";
    public string SecurityButtonLabel => IsScanningSecurity ? "Analizando…" : "Analizar seguridad";
    public bool SecurityButtonEnabled => !IsScanningSecurity;

    [ObservableProperty]
    private string _activeTab = "Summary";

    [ObservableProperty]
    private bool _isScanningSecurity;

    [ObservableProperty]
    private string _statusMessage = "";

    public bool IsSummaryTabSelected => ActiveTab == "Summary";
    public bool IsChangesTabSelected => ActiveTab == "Changes";
    public bool IsContextsTabSelected => ActiveTab == "Contexts";
    public bool IsSecurityTabSelected => ActiveTab == "Security";
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public ICommand SelectTabCommand { get; }
    public ICommand ScanSecurityCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CloseCommand { get; }

    public ProjectDashboardViewModel(
        Project project,
        IChangeProposalService changes,
        ISecurityScanner security,
        IWorkspaceService workspace)
    {
        _project = project;
        _changes = changes;
        _security = security;
        _workspace = workspace;

        SelectTabCommand = new RelayCommand<string>(SelectTab);
        ScanSecurityCommand = new AsyncRelayCommand(ScanSecurityAsync);
        RefreshCommand = new RelayCommand(Reload);
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty));

        Reload();
    }

    public void Reload()
    {
        Changes.Clear();
        Contexts.Clear();

        _sessionCount = _project.Sessions.Count;
        _changesCount = 0;
        _pendingCount = 0;
        _appliedCount = 0;
        _attachmentCount = 0;

        foreach (var session in _project.Sessions)
        {
            IReadOnlyList<SessionAttachment> attachments;
            try
            {
                attachments = _workspace.GetSessionAttachments(_project.Id, session.Id);
            }
            catch
            {
                attachments = [];
            }

            IReadOnlyList<ChangeProposal> proposals;
            try
            {
                proposals = _changes.GetProposals(_project.Id, session.Id);
            }
            catch
            {
                proposals = [];
            }

            _attachmentCount += attachments.Count;

            foreach (var proposal in proposals.OrderByDescending(p => p.CreatedAt))
            {
                _changesCount++;
                if (proposal.Status == ChangeProposalStatus.Pending)
                    _pendingCount++;
                else if (proposal.Status == ChangeProposalStatus.Applied)
                    _appliedCount++;

                Changes.Add(new DashboardChangeItem(session.Title, proposal));
            }

            SessionCheckpoint? checkpoint = null;
            try
            {
                checkpoint = _workspace.GetSessionCheckpoint(_project.Id, session.Id);
            }
            catch
            {
                // Sin checkpoint disponible: la sesión sigue apareciendo con sus adjuntos y cambios.
            }

            Contexts.Add(new DashboardContextItem(session, attachments, proposals, checkpoint));
        }

        InjectedBaseContext = BuildBaseContext();

        SecurityScanSnapshot snapshot;
        try
        {
            snapshot = _security.GetCached(_project.Id);
        }
        catch
        {
            snapshot = new SecurityScanSnapshot(false, []);
        }

        LoadFindings(snapshot.HasScanned, snapshot.Findings);
        NotifyStats();
    }

    private string BuildBaseContext()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Proyecto: {_project.Name}");
        sb.AppendLine($"Ruta: {_project.Path}");
        sb.AppendLine($"Stack: {StackSummary}");
        sb.AppendLine($"Rama: {Branch}");
        sb.AppendLine();
        try
        {
            var map = ProjectMap.Build(_project.Path);
            sb.Append(map);
        }
        catch
        {
            sb.Append("No se pudo generar el mapa del proyecto.");
        }

        return sb.ToString().Trim();
    }

    private void LoadFindings(bool hasScanned, IReadOnlyList<SecurityFinding> findings)
    {
        SecurityFindings.Clear();
        foreach (var finding in findings)
            SecurityFindings.Add(finding);

        _hasSecurityScan = hasScanned;
        _findingsCount = findings.Count;
        _highCount = findings.Count(f => string.Equals(f.Severity, "ALTA", StringComparison.OrdinalIgnoreCase));
        _mediumCount = findings.Count(f => string.Equals(f.Severity, "MEDIA", StringComparison.OrdinalIgnoreCase));
        _lowCount = findings.Count - _highCount - _mediumCount;
    }

    private async Task ScanSecurityAsync()
    {
        if (IsScanningSecurity)
            return;

        IsScanningSecurity = true;
        StatusMessage = "";
        try
        {
            var findings = await Task.Run(() => _security.Scan(_project));
            LoadFindings(true, findings);
            NotifyStats();
            SecurityUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusMessage = $"No se pudo analizar la seguridad: {ex.Message}";
        }
        finally
        {
            IsScanningSecurity = false;
        }
    }

    private void SelectTab(string? tab)
    {
        if (tab is "Summary" or "Changes" or "Contexts" or "Security")
            ActiveTab = tab;
    }

    partial void OnActiveTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsSummaryTabSelected));
        OnPropertyChanged(nameof(IsChangesTabSelected));
        OnPropertyChanged(nameof(IsContextsTabSelected));
        OnPropertyChanged(nameof(IsSecurityTabSelected));
    }

    partial void OnIsScanningSecurityChanged(bool value)
    {
        OnPropertyChanged(nameof(SecurityButtonLabel));
        OnPropertyChanged(nameof(SecurityButtonEnabled));
    }

    partial void OnStatusMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatusMessage));
    }

    private void NotifyStats()
    {
        OnPropertyChanged(nameof(SessionsLabel));
        OnPropertyChanged(nameof(ChangesLabel));
        OnPropertyChanged(nameof(ChangesDetailLabel));
        OnPropertyChanged(nameof(AttachmentsLabel));
        OnPropertyChanged(nameof(AttachmentsDetailLabel));
        OnPropertyChanged(nameof(FindingsLabel));
        OnPropertyChanged(nameof(FindingsDetailLabel));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(HasContexts));
        OnPropertyChanged(nameof(InjectedBaseContext));
        OnPropertyChanged(nameof(HasSecurityFindings));
        OnPropertyChanged(nameof(SecurityFindingsSummary));
        OnPropertyChanged(nameof(SecurityEmptyText));
        OnPropertyChanged(nameof(SecurityButtonLabel));
        OnPropertyChanged(nameof(SecurityButtonEnabled));
    }
}
