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

/// <summary>Vulnerabilidad del informe IA con las decisiones y el comentario del desarrollador.</summary>
public sealed class SecurityReportItemViewModel : ObservableObject
{
    public SecurityReportVulnerability Model { get; }
    private readonly Action _persist;
    private readonly Func<SecurityReportItemViewModel, Task> _fixAsync;

    public SecurityReportItemViewModel(
        SecurityReportVulnerability model,
        Action persist,
        Func<SecurityReportItemViewModel, Task> fixAsync)
    {
        Model = model;
        _persist = persist;
        _fixAsync = fixAsync;
        MarkImportantCommand = new RelayCommand(() => ToggleImportance("Importante"));
        MarkNotImportantCommand = new RelayCommand(() => ToggleImportance("No importante"));
        FixCommand = new AsyncRelayCommand(() => _fixAsync(this));
    }

    public string Severity => Model.Severity;
    public string Title => Model.Title;
    public string Location => Model.Location;
    public string Description => Model.Description;
    public string Evidence => Model.Evidence;
    public string Remediation => Model.Remediation;
    public string SeverityBackground => Model.SeverityBackground;
    public string CardBackground => Model.CardBackground;
    public string CardBorder => Model.CardBorder;
    public bool HasDescription => Model.HasDescription;
    public bool HasEvidence => Model.HasEvidence;
    public bool HasRemediation => Model.HasRemediation;

    public string DeveloperComment
    {
        get => Model.DeveloperComment;
        set
        {
            var text = value ?? "";
            if (string.Equals(Model.DeveloperComment, text, StringComparison.Ordinal))
                return;

            Model.DeveloperComment = text;
            OnPropertyChanged();
            _persist();
        }
    }

    public bool IsImportantSelected => string.Equals(Model.Importance, "Importante", StringComparison.Ordinal);
    public bool IsNotImportantSelected => string.Equals(Model.Importance, "No importante", StringComparison.Ordinal);
    public string DecisionLabel => IsImportantSelected
        ? "Importancia: importante"
        : IsNotImportantSelected ? "Importancia: no importante" : "Importancia: sin decidir";

    public string ImportantButtonBackground => IsImportantSelected ? "#234A32" : "#141B27";
    public string ImportantButtonForeground => IsImportantSelected ? "#B9F5C8" : "#9AA3B5";
    public string ImportantButtonBorder => IsImportantSelected ? "#3E7A52" : "#2A3345";
    public string NotImportantButtonBackground => IsNotImportantSelected ? "#4A2530" : "#141B27";
    public string NotImportantButtonForeground => IsNotImportantSelected ? "#FFC1C1" : "#9AA3B5";
    public string NotImportantButtonBorder => IsNotImportantSelected ? "#7A3E48" : "#2A3345";

    public ICommand MarkImportantCommand { get; }
    public ICommand MarkNotImportantCommand { get; }
    public ICommand FixCommand { get; }

    private void ToggleImportance(string value)
    {
        Model.Importance = string.Equals(Model.Importance, value, StringComparison.Ordinal) ? "" : value;
        OnPropertyChanged(nameof(IsImportantSelected));
        OnPropertyChanged(nameof(IsNotImportantSelected));
        OnPropertyChanged(nameof(DecisionLabel));
        OnPropertyChanged(nameof(ImportantButtonBackground));
        OnPropertyChanged(nameof(ImportantButtonForeground));
        OnPropertyChanged(nameof(ImportantButtonBorder));
        OnPropertyChanged(nameof(NotImportantButtonBackground));
        OnPropertyChanged(nameof(NotImportantButtonForeground));
        OnPropertyChanged(nameof(NotImportantButtonBorder));
        _persist();
    }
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
    private SecurityDashboardReport? _publishedReport;

    public ObservableCollection<DashboardChangeItem> Changes { get; } = [];
    public ObservableCollection<DashboardContextItem> Contexts { get; } = [];
    public ObservableCollection<SecurityFinding> SecurityFindings { get; } = [];
    public ObservableCollection<SecurityReportItemViewModel> ReportVulnerabilities { get; } = [];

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

    public bool HasPublishedReport => _publishedReport is not null;
    public bool HasPublishedReportSummary => !string.IsNullOrWhiteSpace(_publishedReport?.Summary);
    public string PublishedReportTitle => _publishedReport?.Title ?? "";
    public string PublishedReportSummary => _publishedReport?.Summary ?? "";
    public string PublishedReportMetaLabel => _publishedReport is null
        ? ""
        : $"Publicado por la {(_publishedReport.Source == "IA" ? "IA" : _publishedReport.Source)} · {_publishedReport.PublishedAt:dd/MM/yyyy HH:mm}";
    public string PublishedReportCountLabel => _publishedReport is null
        ? ""
        : _publishedReport.Vulnerabilities.Count == 1
            ? "1 vulnerabilidad"
            : $"{_publishedReport.Vulnerabilities.Count} vulnerabilidades";
    public string PublishedReportEmptyText => "La IA todavía no ha publicado un informe de seguridad para este proyecto. Pídele que analice la seguridad y publique su dashboard.";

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
    public bool IsReportTabSelected => ActiveTab == "Report";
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

        SecurityDashboardReport? report;
        try
        {
            report = _security.GetPublishedReport(_project.Id);
        }
        catch
        {
            report = null;
        }

        LoadPublishedReport(report);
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

    private void LoadPublishedReport(SecurityDashboardReport? report)
    {
        ReportVulnerabilities.Clear();
        _publishedReport = report;

        if (report is null)
            return;

        foreach (var vulnerability in report.Vulnerabilities)
            ReportVulnerabilities.Add(new SecurityReportItemViewModel(
                vulnerability,
                PersistPublishedReport,
                FixSecurityVulnerabilityAsync));
    }

    private void PersistPublishedReport()
    {
        if (_publishedReport is null)
            return;

        try
        {
            _security.SavePublishedReport(_project.Id, _publishedReport);
            SecurityUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusMessage = $"No se pudo guardar la decisión: {ex.Message}";
        }
    }

    /// <summary>Ejecuta el análisis completo con IA cuando el dashboard se abre desde la ventana principal.</summary>
    public Func<Task<string?>>? RunAiSecurityAnalysisAsync { get; set; }

    /// <summary>Pide a Emily que corrija una vulnerabilidad con el comentario del desarrollador como prompt adicional.</summary>
    public Func<SecurityReportVulnerability, Task<string?>>? RunAiSecurityFixAsync { get; set; }

    private bool _isFixingReport;

    private async Task FixSecurityVulnerabilityAsync(SecurityReportItemViewModel item)
    {
        if (_isFixingReport)
            return;

        if (RunAiSecurityFixAsync is null)
        {
            StatusMessage = "No se pudo enviar la corrección a Emily.";
            return;
        }

        _isFixingReport = true;
        StatusMessage = "";
        try
        {
            PersistPublishedReport();
            var error = await RunAiSecurityFixAsync(item.Model);
            if (!string.IsNullOrWhiteSpace(error))
                StatusMessage = $"No se pudo corregir con IA: {error}";
            else
                Reload();
        }
        catch (Exception ex)
        {
            StatusMessage = $"No se pudo corregir la vulnerabilidad: {ex.Message}";
        }
        finally
        {
            _isFixingReport = false;
        }
    }

    private async Task ScanSecurityAsync()
    {
        if (IsScanningSecurity)
            return;

        IsScanningSecurity = true;
        StatusMessage = "";
        try
        {
            if (RunAiSecurityAnalysisAsync is not null)
            {
                var error = await RunAiSecurityAnalysisAsync();
                if (!string.IsNullOrWhiteSpace(error))
                    StatusMessage = $"Análisis local completado. La IA no pudo completar el informe: {error}";
                Reload();
            }
            else
            {
                var findings = await Task.Run(() => _security.Scan(_project));
                LoadFindings(true, findings);
                NotifyStats();
            }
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
        if (tab is "Summary" or "Changes" or "Contexts" or "Security" or "Report")
            ActiveTab = tab;
    }

    partial void OnActiveTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsSummaryTabSelected));
        OnPropertyChanged(nameof(IsChangesTabSelected));
        OnPropertyChanged(nameof(IsContextsTabSelected));
        OnPropertyChanged(nameof(IsSecurityTabSelected));
        OnPropertyChanged(nameof(IsReportTabSelected));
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
        OnPropertyChanged(nameof(HasPublishedReport));
        OnPropertyChanged(nameof(HasPublishedReportSummary));
        OnPropertyChanged(nameof(PublishedReportTitle));
        OnPropertyChanged(nameof(PublishedReportSummary));
        OnPropertyChanged(nameof(PublishedReportMetaLabel));
        OnPropertyChanged(nameof(PublishedReportCountLabel));
        OnPropertyChanged(nameof(PublishedReportEmptyText));
    }
}
