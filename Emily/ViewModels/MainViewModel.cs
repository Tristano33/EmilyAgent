using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;
using Emily.Services;
using Emily.Services.Agent;
using Emily.Services.Changes;
using Emily.Services.Mcp;
using Emily.Services.Platform;
using Emily.Services.Projects;
using Emily.Services.Security;
using Emily.Services.Settings;
using Emily.Services.Storage;
using Emily.Services.Tools;
using Emily.Services.Verification;
using Microsoft.Extensions.AI;
using EmilyChatMessage = Emily.Models.ChatMessage;

namespace Emily.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly IWorkspaceService _workspace;
    private readonly IAppSettingsService _settingsService;
    private readonly IAgentService _agentService;
    private readonly IPromptBuilder _promptBuilder;
    private readonly IChangeProposalService _changeProposals;
    private readonly IVerificationService _verificationService;
    private readonly ISecurityScanner _securityScanner;
    private readonly IMcpService _mcpService;
    private readonly IProjectToolService _projectToolService;
    private readonly IFolderPickerService _folderPickerService;

    private AppSettings _settings;
    private AgentModeViewModel? _selectedMode;
    private ProjectViewModel? _activeProject;
    private SessionViewModel? _activeSession;
    private string? _loadedProjectId;
    private bool _initializing = true;
    private string? _mcpEditingOriginalName;
    private readonly SemaphoreSlim _toolApprovalGate = new(1, 1);
    private CancellationTokenSource? _responseCts;
    private TaskCompletionSource<bool>? _toolApprovalCompletion;
    private ProjectViewModel? _nameEditProject;
    private SessionViewModel? _nameEditSession;
    private Action? _pendingConfirm;
    private readonly List<ChangeProposalViewModel> _allProposals = [];
    private List<ModelProfile> _editingModels = new();
    private string _editingActiveModelId = "";
    private string? _editingModelId;
    private long _sessionTokensUsed;

    private string _tokenUsageText = "";
    private bool _hasTokenBudgetWarning;
    private bool _tokenBudgetExceeded;

    public string TokenUsageText
    {
        get => _tokenUsageText;
        private set => SetProperty(ref _tokenUsageText, value);
    }

    public bool HasTokenBudgetWarning
    {
        get => _hasTokenBudgetWarning;
        private set => SetProperty(ref _hasTokenBudgetWarning, value);
    }

    public bool TokenBudgetExceeded
    {
        get => _tokenBudgetExceeded;
        private set => SetProperty(ref _tokenBudgetExceeded, value);
    }

    public string TokenBudgetWarningText => TokenBudgetExceeded
        ? "Presupuesto de tokens de la sesión agotado. Inicia una sesión nueva o amplía el presupuesto en Ajustes."
        : "Has usado más del 80 % del presupuesto de tokens de esta sesión.";

    [ObservableProperty]
    private string _settingsTokenBudget = "";

    /// <summary>Se dispara para abrir la ventana de revisión detallada de cambios.</summary>
    public event Action<string?>? ReviewChangesRequested;

    /// <summary>Se dispara para abrir el dashboard del proyecto activo.</summary>
    public event Action? DashboardRequested;

    public ObservableCollection<AgentModeViewModel> Modes { get; } = [];
    public ObservableCollection<ProjectViewModel> Projects { get; } = [];

    public ObservableCollection<McpToolInfo> McpTools { get; } = [];
    public ObservableCollection<McpServerViewModel> McpServers { get; } = [];
    public ObservableCollection<VerificationCheck> Verifications { get; } = [];
    public ObservableCollection<ContextFile> ContextFiles { get; } = [];
    public ObservableCollection<ChangeProposalViewModel> ChangeProposals { get; } = [];
    public ObservableCollection<SecurityFinding> SecurityFindings { get; } = [];
    public ObservableCollection<ModelProfileViewModel> ModelProfiles { get; } = [];
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = [];

    /// <summary>Se dispara cuando cambia el hilo de mensajes (mensaje nuevo o chunk de streaming).</summary>
    public event EventHandler? ChatUpdated;

    private static readonly Dictionary<AttachmentKind, string[]> AttachmentCandidates = new()
    {
        [AttachmentKind.File] =
        [
            "CheckoutController.php",
            "StoreCheckoutRequest.php",
            "Order.php",
            "OrderPolicy.php",
            "CheckoutTest.php"
        ],
        [AttachmentKind.Folder] =
        [
            "resources/js/Pages/Checkout",
            "app/Http/Requests",
            "app/Livewire/Cart",
            "tests/Feature/Checkout"
        ],
        [AttachmentKind.Component] =
        [
            "CartSummary (Livewire)",
            "CheckoutForm.vue",
            "OrderSummary.vue",
            "CartItemRow.vue"
        ]
    };

    private readonly Dictionary<AttachmentKind, int> _attachmentCursor = new()
    {
        [AttachmentKind.File] = 0,
        [AttachmentKind.Folder] = 0,
        [AttachmentKind.Component] = 0
    };

    private bool _suppressAttachmentPersist;
    private readonly HashSet<string> _legacyChangesMigratedProjects = new(StringComparer.Ordinal);

    [ObservableProperty]
    private bool _isAttachMenuOpen;

    [ObservableProperty]
    private bool _isSidebarVisible = true;

    [ObservableProperty]
    private bool _isInspectorVisible = true;

    [ObservableProperty]
    private bool _isContextTabSelected = true;

    [ObservableProperty]
    private bool _isChangesTabSelected;

    [ObservableProperty]
    private bool _isSecurityTabSelected;

    [ObservableProperty]
    private string _composerText = "";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isSettingsOpen;

    [ObservableProperty]
    private bool _isModelEditorOpen;

    [ObservableProperty]
    private string _modelEditorTitle = "Nuevo modelo";

    [ObservableProperty]
    private string _modelEditLabel = "";

    [ObservableProperty]
    private string _modelEditBaseUrl = "";

    [ObservableProperty]
    private string _modelEditModel = "";

    [ObservableProperty]
    private string _modelEditApiKey = "";

    [ObservableProperty]
    private string _modelEditError = "";

    [ObservableProperty]
    private string _settingsAgentName = "";

    [ObservableProperty]
    private string _settingsAgentDescription = "";

    [ObservableProperty]
    private string _settingsAgentInstructions = "";

    [ObservableProperty]
    private string _settingsStatusMessage = "";

    [ObservableProperty]
    private string _mcpStatusDetail = "";

    [ObservableProperty]
    private string _changeFilter = "Pending";

    [ObservableProperty]
    private bool _changesStatusIsError;

    [ObservableProperty]
    private bool _isRunningVerification;

    [ObservableProperty]
    private bool _isScanningSecurity;

    [ObservableProperty]
    private string _changesStatusMessage = "";

    [ObservableProperty]
    private string _workspaceNotice = "";

    [ObservableProperty]
    private bool _hasSecurityScan;

    [ObservableProperty]
    private bool _isMcpEditorOpen;

    [ObservableProperty]
    private string _mcpEditorTitle = "Nuevo servidor MCP";

    [ObservableProperty]
    private bool _isEditingExistingMcpServer;

    [ObservableProperty]
    private string _mcpEditName = "";

    [ObservableProperty]
    private string _mcpEditTransport = "stdio";

    [ObservableProperty]
    private string _mcpEditCommand = "";

    [ObservableProperty]
    private string _mcpEditArgs = "";

    [ObservableProperty]
    private string _mcpEditUrl = "";

    [ObservableProperty]
    private string _mcpEditHeaders = "";

    [ObservableProperty]
    private bool _mcpEditAutoApprove;

    [ObservableProperty]
    private bool _mcpEditEnabled = true;

    [ObservableProperty]
    private string _mcpEditError = "";

    [ObservableProperty]
    private string _mcpManagerMessage = "";

    [ObservableProperty]
    private bool _isToolApprovalOpen;

    [ObservableProperty]
    private string _toolApprovalServer = "";

    [ObservableProperty]
    private string _toolApprovalTool = "";

    [ObservableProperty]
    private string _toolApprovalArguments = "{}";

    [ObservableProperty]
    private bool _isNameEditorOpen;

    [ObservableProperty]
    private string _nameEditorTitle = "";

    [ObservableProperty]
    private string _nameEditorValue = "";

    [ObservableProperty]
    private string _nameEditorError = "";

    [ObservableProperty]
    private bool _isConfirmOpen;

    [ObservableProperty]
    private string _confirmTitle = "";

    [ObservableProperty]
    private string _confirmMessage = "";

    [ObservableProperty]
    private string _confirmAcceptLabel = "Eliminar";

    public ProjectViewModel? ActiveProject
    {
        get => _activeProject;
        private set
        {
            if (ReferenceEquals(_activeProject, value))
                return;

            _activeProject = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveProjectPath));
            OnPropertyChanged(nameof(ActiveSessionSubtitle));
            OnPropertyChanged(nameof(StatusBranch));
            OnPropertyChanged(nameof(ProjectStackSummary));
            OnPropertyChanged(nameof(HasActiveProject));
            OnPropertyChanged(nameof(CacheStatusText));
            OnPropertyChanged(nameof(EmptyChatTitle));
            OnPropertyChanged(nameof(EmptyChatDescription));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(VerificationButtonEnabled));
            OnPropertyChanged(nameof(SecurityButtonEnabled));
            SendMessageCommand.NotifyCanExecuteChanged();

            if (!_initializing)
                _ = RefreshMcpAsync();
        }
    }

    public SessionViewModel? ActiveSession
    {
        get => _activeSession;
        private set
        {
            if (ReferenceEquals(_activeSession, value))
                return;

            if (_activeSession is not null)
                _activeSession.PropertyChanged -= OnActiveSessionPropertyChanged;

            _activeSession = value;

            if (_activeSession is not null)
            {
                _activeSession.PropertyChanged += OnActiveSessionPropertyChanged;
                EnsureSessionMessagesLoaded(_activeSession);
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveSessionTitle));
            OnPropertyChanged(nameof(ActiveSessionSubtitle));
            OnPropertyChanged(nameof(ActiveSessionModeLabel));
            OnPropertyChanged(nameof(HasActiveSession));
            OnPropertyChanged(nameof(IsChatEmpty));
            OnPropertyChanged(nameof(EmptyChatTitle));
            OnPropertyChanged(nameof(EmptyChatDescription));
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(VerificationButtonEnabled));
            OnPropertyChanged(nameof(SecurityButtonEnabled));
            SendMessageCommand.NotifyCanExecuteChanged();
            ChatUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool HasActiveProject => ActiveProject is not null;
    public bool HasActiveSession => ActiveSession is not null;

    public string ActiveProjectPath => ActiveProject?.Path ?? "Sin proyecto";

    public string ActiveSessionTitle => ActiveSession?.Title ?? "Sin sesión";

    public string ActiveSessionModeLabel => ActiveSession?.ModeLabel ?? "Desarrollo";

    public string ActiveSessionSubtitle
    {
        get
        {
            if (ActiveProject is null)
                return "Abre un proyecto para empezar";

            if (ActiveSession is null)
                return $"{ActiveProject.Name} · sin sesión activa";

            var number = ActiveSession.Id.StartsWith("ses_")
                ? ActiveSession.Id[4..].TrimStart('0')
                : ActiveSession.Id;

            var count = ActiveSession.Messages.Count;
            var messageLabel = count switch
            {
                0 => "sin mensajes",
                1 => "1 mensaje",
                _ => $"{count} mensajes"
            };

            return $"Sesión #{number} · {messageLabel} · rama {ActiveProject.Info.Branch}";
        }
    }

    public string StatusBranch => ActiveProject?.Info.Branch ?? "—";

    public string ProjectStackSummary => ActiveProject?.StackSummary ?? "";

    public string ProjectsCountLabel => Projects.Count == 1 ? "1 proyecto" : $"{Projects.Count} proyectos";

    public bool HasProjects => Projects.Count > 0;

    public string McpToolsCountLabel => McpTools.Count(t => t.IsActive) == 1
        ? "1 activa"
        : $"{McpTools.Count(t => t.IsActive)} activas";

    public string ChangedFilesSummary
    {
        get
        {
            var added = _allProposals.Sum(p => p.Model.AddedLines);
            var removed = _allProposals.Sum(p => p.Model.RemovedLines);
            return $"{_allProposals.Count} archivos · +{added} −{removed}";
        }
    }

    public bool HasChangeProposals => _allProposals.Count > 0;
    public bool HasVisibleChangeProposals => ChangeProposals.Count > 0;
    public bool CanApplyPendingChanges => _allProposals.Any(p => p.CanApply);
    public bool CanRevertAppliedChanges => _allProposals.Any(p => p.CanRevert);
    public bool HasChangesStatus => !string.IsNullOrWhiteSpace(ChangesStatusMessage);
    public string ChangesStatusForeground => ChangesStatusIsError ? "#FF8A80" : "#A9B2C5";
    public string ChangesStatusBackground => ChangesStatusIsError ? "#2A181B" : "#11151E";
    public string ChangesStatusBorderBrush => ChangesStatusIsError ? "#7A2A26" : "#2A3142";
    public bool IsPendingFilterSelected => ChangeFilter == "Pending";
    public bool IsAppliedFilterSelected => ChangeFilter == "Applied";
    public bool IsHistoryFilterSelected => ChangeFilter == "History";
    public string PendingFilterLabel => $"Pendientes {_allProposals.Count(p => p.Model.Status == ChangeProposalStatus.Pending)}";
    public string AppliedFilterLabel => $"Aplicados {_allProposals.Count(p => p.Model.Status == ChangeProposalStatus.Applied)}";
    public string HistoryFilterLabel => $"Historial {_allProposals.Count(p => p.Model.Status is ChangeProposalStatus.Discarded or ChangeProposalStatus.Reverted)}";

    public string ChangeFilterEmptyText => ChangeFilter switch
    {
        "Pending" => "No hay cambios pendientes. Pide a Emily un cambio o usa la herramienta proponer_cambio.",
        "Applied" => "No hay cambios aplicados todavía.",
        _ => "Sin cambios descartados ni revertidos."
    };

    public string ApplyPendingLabel
    {
        get
        {
            var count = _allProposals.Count(p => p.CanApply);
            return count == 1 ? "Aplicar 1 pendiente" : $"Aplicar {count} pendientes";
        }
    }

    public string RevertAppliedLabel
    {
        get
        {
            var count = _allProposals.Count(p => p.CanRevert);
            return count == 1 ? "Revertir 1 aplicado" : $"Revertir {count} aplicados";
        }
    }

    public string SecurityFindingsSummary => SecurityFindings.Count == 1
        ? "1 hallazgo"
        : $"{SecurityFindings.Count} hallazgos";

    public bool HasSecurityFindings => SecurityFindings.Count > 0;
    public bool HasContextFiles => ContextFiles.Count > 0;
    public bool HasVerifications => Verifications.Count > 0;
    public bool HasWorkspaceNotice => !string.IsNullOrWhiteSpace(WorkspaceNotice);
    public bool HasMcpServers => McpServers.Count > 0;
    public bool HasMcpEditError => !string.IsNullOrWhiteSpace(McpEditError);
    public bool HasMcpManagerMessage => !string.IsNullOrWhiteSpace(McpManagerMessage);
    public bool HasNameEditorError => !string.IsNullOrWhiteSpace(NameEditorError);
    public bool IsMcpStdioTransport => !IsMcpHttpTransport;
    public bool IsMcpHttpTransport => McpEditTransport is "http" or "sse";
    public static IReadOnlyList<string> McpTransportOptions { get; } = ["stdio", "http", "sse"];

    public string SecurityEmptyText => HasSecurityScan
        ? "Sin hallazgos de seguridad detectados."
        : "Sin análisis todavía. Pulsa «Analizar seguridad» para escanear el proyecto.";

    public string McpStatusText
    {
        get
        {
            var warnings = _mcpService.Warnings;
            if (warnings.Count > 0)
                return "MCP con avisos";
            if (_mcpService.ConfiguredServerCount == 0)
                return "MCP sin servidores";
            var count = _mcpService.GetToolInfos().Count(t => t.IsActive);
            return count == 1 ? "MCP conectado · 1 herramienta" : $"MCP conectado · {count} herramientas";
        }
    }

    public string McpConfigPath => _mcpService.ConfigPath;

    public string VerificationButtonLabel => IsRunningVerification ? "Ejecutando…" : "Ejecutar verificaciones";
    public bool VerificationButtonEnabled => !IsRunningVerification && ActiveProject is not null;
    public string SecurityButtonLabel => IsScanningSecurity ? "Analizando…" : "Analizar seguridad";
    public bool SecurityButtonEnabled => !IsScanningSecurity && !IsBusy && ActiveProject is not null;

    private ModelProfile? ActiveModelProfile =>
        _settings.Models.FirstOrDefault(m => m.Id == _settings.ActiveModelId) ?? _settings.Models.FirstOrDefault();

    public string ModelName
    {
        get
        {
            var active = ActiveModelProfile;
            if (active is not null && !string.IsNullOrWhiteSpace(active.Label))
                return active.Label;
            return string.IsNullOrWhiteSpace(_settings.Model)
                ? AppSettings.DefaultModel
                : _settings.Model;
        }
    }

    public string ModelTooltip
    {
        get
        {
            var active = ActiveModelProfile;
            if (active is not null)
                return $"{active.Model} · {active.BaseUrl}";
            return ModelName;
        }
    }

    public bool HasModelProfiles => ModelProfiles.Count > 0;
    public bool HasModelEditError => !string.IsNullOrWhiteSpace(ModelEditError);

    partial void OnModelEditErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasModelEditError));
    }

    public string AgentName => string.IsNullOrWhiteSpace(_settings.AgentName)
        ? AppSettings.DefaultAgentName
        : _settings.AgentName.Trim();

    public string AgentInitial => AgentName[..1].ToUpperInvariant();

    public string WindowTitle => $"{AgentName} — Agente Laravel";

    public string SettingsFilePath => _settingsService.SettingsFilePath;

    public bool HasSettingsStatus => !string.IsNullOrWhiteSpace(SettingsStatusMessage);

    public string CacheStatusText => ActiveProject is null
        ? "Caché: sin proyecto activo"
        : $"Caché: projects/{ActiveProject.Id}/state.cache.json";

    public bool IsChatEmpty => ActiveSession is null || ActiveSession.Messages.Count == 0;

    public string EmptyChatTitle
    {
        get
        {
            if (ActiveProject is null)
                return "Sin proyecto abierto";
            if (ActiveSession is null)
                return "Sin sesión activa";
            return "¿En qué trabajamos?";
        }
    }

    public string EmptyChatDescription
    {
        get
        {
            if (ActiveProject is null)
                return "Abre una carpeta de proyecto Laravel + Inertia Vue + Livewire con «＋ Abrir proyecto» en la barra lateral para empezar.";
            if (ActiveSession is null)
                return "Crea una nueva sesión en este proyecto para chatear con Emily.";
            return "Pide un desarrollo, un refactor o una auditoría de sanitización sobre tu proyecto Laravel + Inertia Vue + Livewire. Emily usará el modo, el stack y los adjuntos seleccionados como contexto.";
        }
    }

    public bool CanSend => !IsBusy &&
                           ActiveProject is not null &&
                           ActiveSession is not null &&
                           !string.IsNullOrWhiteSpace(ComposerText);

    public string ComposerHint
    {
        get
        {
            if (IsBusy)
                return "Emily está respondiendo…";
            if (ActiveProject is null)
                return "Abre un proyecto para empezar";
            if (ActiveSession is null)
                return "Crea una sesión para empezar";

            var count = Attachments.Count;
            var attachLabel = count switch
            {
                0 => "sin adjuntos",
                1 => "1 adjunto en contexto",
                _ => $"{count} adjuntos en contexto"
            };

            return $"Enter envía · Shift+Enter nueva línea · {attachLabel}";
        }
    }

    public ICommand SelectInspectionTabCommand { get; }
    public ICommand NewSessionInActiveProjectCommand { get; }
    public ICommand ToggleAttachMenuCommand { get; }
    public ICommand AttachCommand { get; }
    public ICommand ToggleSidebarCommand { get; }
    public ICommand ToggleInspectorCommand { get; }
    public ICommand ToggleSettingsCommand { get; }
    public ICommand OpenSettingsCommand { get; }
    public ICommand CloseSettingsCommand { get; }
    public ICommand SaveSettingsCommand { get; }
    public ICommand OpenChangeReviewCommand { get; }
    public ICommand OpenDashboardCommand { get; }
    public ICommand ApproveToolCommand { get; }
    public ICommand DenyToolCommand { get; }
    public ICommand SaveNameEditCommand { get; }
    public ICommand CancelNameEditCommand { get; }
    public ICommand AcceptConfirmCommand { get; }
    public ICommand CancelConfirmCommand { get; }

    // Constructor sin parámetros para el diseñador de XAML / vista previa.
    public MainViewModel()
        : this(new JsonAppSettingsService())
    {
    }

    private MainViewModel(IAppSettingsService settingsService)
        : this(
            CreateDefaultWorkspace(settingsService),
            settingsService,
            new PromptBuilder())
    {
    }

    public MainViewModel(
        IWorkspaceService workspace,
        IAppSettingsService settingsService,
        IPromptBuilder promptBuilder,
        IAgentService? agentService = null,
        IChangeProposalService? changeProposalService = null,
        IVerificationService? verificationService = null,
        ISecurityScanner? securityScanner = null,
        IMcpService? mcpService = null,
        IProjectToolService? projectToolService = null,
        IFolderPickerService? folderPickerService = null)
    {
        _workspace = workspace;
        _settingsService = settingsService;
        _promptBuilder = promptBuilder;
        _settings = settingsService.Load();
        _agentService = agentService ?? new OpenAiCompatibleAgentService(settingsService);

        var baseDirectory = settingsService.BaseDirectory;
        var stateStore = new JsonProjectStateStore(baseDirectory);
        _changeProposals = changeProposalService ?? new JsonChangeProposalService(baseDirectory);
        _verificationService = verificationService ?? new VerificationService(stateStore);
        _securityScanner = securityScanner ?? new SecurityScanner(stateStore);
        _mcpService = mcpService ?? new McpClientService(baseDirectory);
        _projectToolService = projectToolService ?? new ProjectToolFactory(
            _changeProposals,
            _verificationService,
            _securityScanner);
        _folderPickerService = folderPickerService ?? new AvaloniaFolderPickerService();

        SelectInspectionTabCommand = new RelayCommand<string>(SelectInspectionTab);
        NewSessionInActiveProjectCommand = new RelayCommand(StartNewSessionInActiveProject);
        ToggleAttachMenuCommand = new RelayCommand(() => IsAttachMenuOpen = !IsAttachMenuOpen);
        AttachCommand = new RelayCommand<string>(AttachByLabel);
        ToggleSidebarCommand = new RelayCommand(() => IsSidebarVisible = !IsSidebarVisible);
        ToggleInspectorCommand = new RelayCommand(() => IsInspectorVisible = !IsInspectorVisible);
        ToggleSettingsCommand = new RelayCommand(ToggleSettings);
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        CloseSettingsCommand = new RelayCommand(CloseSettings);
        SaveSettingsCommand = new RelayCommand(SaveSettings);
        OpenChangeReviewCommand = new RelayCommand(() => RequestReviewChanges(null));
        OpenDashboardCommand = new RelayCommand(RequestDashboard);
        ApproveToolCommand = new RelayCommand(() => CompleteToolApproval(true));
        DenyToolCommand = new RelayCommand(() => CompleteToolApproval(false));

        // Los modales de renombrar y confirmar se cierran antes que el resto si hay uno abierto.
        SaveNameEditCommand = new RelayCommand(SaveNameEdit);
        CancelNameEditCommand = new RelayCommand(CancelNameEdit);
        AcceptConfirmCommand = new RelayCommand(AcceptConfirm);
        CancelConfirmCommand = new RelayCommand(CancelConfirm);

        _mcpService.ToolApprovalHandler = RequestToolApprovalAsync;
        _mcpService.StateChanged += OnMcpServiceStateChanged;

        Attachments.CollectionChanged += (_, _) =>
        {
            UpdateContextFiles();
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(ActiveSessionSubtitle));
        };

        LoadWorkspace();
        _initializing = false;
        _ = RefreshMcpAsync();
    }

    private static IWorkspaceService CreateDefaultWorkspace(IAppSettingsService settingsService)
    {
        var baseDirectory = settingsService.BaseDirectory;
        return new WorkspaceService(
            new JsonSessionStore(baseDirectory),
            new JsonProjectRegistry(baseDirectory),
            new JsonProjectStateStore(baseDirectory));
    }

    partial void OnComposerTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanSend));
        SendMessageCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(SecurityButtonEnabled));
        SendMessageCommand.NotifyCanExecuteChanged();
    }

    partial void OnSettingsStatusMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasSettingsStatus));
    }

    [RelayCommand]
    private void SelectChangeFilter(string? filter)
    {
        if (filter is "Pending" or "Applied" or "History")
            ChangeFilter = filter;
    }

    partial void OnChangeFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsPendingFilterSelected));
        OnPropertyChanged(nameof(IsAppliedFilterSelected));
        OnPropertyChanged(nameof(IsHistoryFilterSelected));
        OnPropertyChanged(nameof(ChangeFilterEmptyText));
        ApplyChangeFilter();
    }

    partial void OnChangesStatusIsErrorChanged(bool value)
    {
        OnPropertyChanged(nameof(ChangesStatusForeground));
        OnPropertyChanged(nameof(ChangesStatusBackground));
        OnPropertyChanged(nameof(ChangesStatusBorderBrush));
    }

    partial void OnChangesStatusMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasChangesStatus));
    }

    partial void OnWorkspaceNoticeChanged(string value)
    {
        OnPropertyChanged(nameof(HasWorkspaceNotice));
    }

    partial void OnIsRunningVerificationChanged(bool value)
    {
        OnPropertyChanged(nameof(VerificationButtonLabel));
        OnPropertyChanged(nameof(VerificationButtonEnabled));
    }

    partial void OnIsScanningSecurityChanged(bool value)
    {
        OnPropertyChanged(nameof(SecurityButtonLabel));
        OnPropertyChanged(nameof(SecurityButtonEnabled));
    }

    partial void OnHasSecurityScanChanged(bool value)
    {
        OnPropertyChanged(nameof(SecurityEmptyText));
    }

    partial void OnMcpEditTransportChanged(string value)
    {
        OnPropertyChanged(nameof(IsMcpStdioTransport));
        OnPropertyChanged(nameof(IsMcpHttpTransport));
    }

    partial void OnMcpEditErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasMcpEditError));
    }

    partial void OnMcpManagerMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasMcpManagerMessage));
    }

    partial void OnNameEditorErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasNameEditorError));
    }

    private void NotifyChatChanged()
    {
        OnPropertyChanged(nameof(IsChatEmpty));
        OnPropertyChanged(nameof(ActiveSessionSubtitle));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(EmptyChatTitle));
        OnPropertyChanged(nameof(EmptyChatDescription));
        ChatUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void AttachByLabel(string? kindLabel)
    {
        var kind = kindLabel switch
        {
            "Archivo" => AttachmentKind.File,
            "Carpeta" => AttachmentKind.Folder,
            "Componente" => AttachmentKind.Component,
            _ => AttachmentKind.File
        };

        var candidates = AttachmentCandidates[kind];
        var cursor = _attachmentCursor[kind];

        for (var attempt = 0; attempt < candidates.Length; attempt++)
        {
            var candidate = candidates[(cursor + attempt) % candidates.Length];
            if (Attachments.Any(a => a.Kind == kind && a.Name == candidate))
                continue;

            _attachmentCursor[kind] = (cursor + attempt + 1) % candidates.Length;
            AddAttachment(kind, candidate);
            IsAttachMenuOpen = false;
            return;
        }

        var extraNumber = Attachments.Count(a => a.Kind == kind) + 1;
        AddAttachment(kind, $"{candidates[0]} #{extraNumber}");
        IsAttachMenuOpen = false;
    }

    private void AddAttachment(AttachmentKind kind, string name)
    {
        Attachments.Add(new AttachmentViewModel(kind, name, RemoveAttachment));
        PersistSessionAttachments();
    }

    private void RemoveAttachment(AttachmentViewModel attachment)
    {
        Attachments.Remove(attachment);
        PersistSessionAttachments();
    }

    /// <summary>Carga los adjuntos propios de la sesión activa; cada sesión tiene su contexto.</summary>
    private void LoadSessionAttachments()
    {
        _suppressAttachmentPersist = true;
        try
        {
            Attachments.Clear();

            if (ActiveProject is null || ActiveSession is null)
                return;

            IReadOnlyList<SessionAttachment> stored;
            try
            {
                stored = _workspace.GetSessionAttachments(ActiveProject.Id, ActiveSession.Id);
            }
            catch
            {
                stored = [];
            }

            foreach (var item in stored)
            {
                if (string.IsNullOrWhiteSpace(item.Name))
                    continue;

                Attachments.Add(new AttachmentViewModel(item.Kind, item.Name, RemoveAttachment));
            }
        }
        finally
        {
            _suppressAttachmentPersist = false;
            UpdateContextFiles();
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(ActiveSessionSubtitle));
        }
    }

    private void PersistSessionAttachments()
    {
        if (_suppressAttachmentPersist || ActiveProject is null || ActiveSession is null)
            return;

        try
        {
            var snapshot = Attachments
                .Select(a => new SessionAttachment(a.Kind, a.Name))
                .ToList();
            _workspace.SaveSessionAttachments(ActiveProject.Id, ActiveSession.Id, snapshot);
        }
        catch
        {
            // Si no se puede persistir el contexto de la sesión, se mantiene en memoria.
        }
    }

    private void LoadWorkspace()
    {
        foreach (var mode in _workspace.GetAgentModes())
            Modes.Add(new AgentModeViewModel(mode, SelectMode));

        foreach (var project in _workspace.GetProjects())
            Projects.Add(CreateProjectViewModel(project));

        OnPropertyChanged(nameof(ProjectsCountLabel));
        OnPropertyChanged(nameof(HasProjects));

        if (Projects.Count == 0)
        {
            ClearProjectPanels();
            SelectInspectionTab("Context");
            return;
        }

        ProjectViewModel? target = null;
        SessionViewModel? targetSession = null;
        DateTimeOffset latest = DateTimeOffset.MinValue;

        foreach (var candidate in Projects)
        {
            var state = TryLoadProjectState(candidate.Id);
            if (state.LastOpenedAt is { } openedAt && openedAt > latest)
            {
                latest = openedAt;
                target = candidate;
                targetSession = candidate.Sessions.FirstOrDefault(s =>
                                    string.Equals(s.Id, state.ActiveSessionId, StringComparison.Ordinal))
                                ?? candidate.Sessions.FirstOrDefault();
            }
        }

        if (target is null)
        {
            target = Projects.FirstOrDefault(p => p.Sessions.Count > 0) ?? Projects[0];
            targetSession = target.Sessions.FirstOrDefault();
        }

        if (targetSession is not null)
            SelectSession(target, targetSession);
        else
            SelectProjectOnly(target);
    }

    private ProjectViewModel CreateProjectViewModel(Project project) =>
        new(project,
            SelectSession,
            CreateSession,
            RequestRenameProject,
            RequestDeleteProject,
            RequestRenameSession,
            RequestDeleteSession,
            RepairSessions);

    private ProjectStateCache TryLoadProjectState(string projectId)
    {
        try
        {
            return _workspace.LoadProjectState(projectId);
        }
        catch
        {
            return new ProjectStateCache { ProjectId = projectId };
        }
    }

    private void EnsureSessionMessagesLoaded(SessionViewModel session)
    {
        if (session.IsHistoryLoaded || ActiveProject is null)
            return;

        IReadOnlyList<EmilyChatMessage> stored;
        try
        {
            stored = _workspace.LoadMessages(ActiveProject.Id, session.Id);
        }
        catch
        {
            stored = [];
        }

        session.Messages.Clear();
        foreach (var message in stored)
            session.Messages.Add(ChatMessageViewModel.FromModel(message, AgentName));

        session.IsHistoryLoaded = true;
    }

    private void SelectMode(AgentModeViewModel mode)
    {
        foreach (var candidate in Modes)
            candidate.IsSelected = ReferenceEquals(candidate, mode);

        _selectedMode = mode;

        if (ActiveSession is not null)
        {
            var changed = ActiveSession.Mode != mode.Kind;
            ActiveSession.Mode = mode.Kind;

            if (changed && ActiveProject is not null)
                _workspace.UpdateSessionMode(ActiveProject.Id, ActiveSession.Id, mode.Kind);
        }

        if (mode.Kind == AgentModeKind.Refactor && ActiveProject is not null &&
            _verificationService.GetBaseline(ActiveProject.Model) is null)
        {
            _ = EnsureRefactorBaselineAsync(ActiveProject);
        }
    }

    /// <summary>Captura automáticamente la línea base Refactor la primera vez que se usa el modo en el proyecto.</summary>
    private async Task EnsureRefactorBaselineAsync(ProjectViewModel project)
    {
        try
        {
            if (_verificationService.GetBaseline(project.Model) is not null)
                return;

            var sessionId = ReferenceEquals(ActiveProject, project) ? ActiveSession?.Id : null;
            var baseline = await _verificationService.CaptureBaselineAsync(project.Model, sessionId);
            if (!ReferenceEquals(ActiveProject, project))
                return;

            Verifications.Clear();
            foreach (var check in baseline.Checks)
                Verifications.Add(check);
            OnPropertyChanged(nameof(HasVerifications));
            if (string.IsNullOrWhiteSpace(ChangesStatusMessage))
            {
                ChangesStatusMessage = $"Línea base Refactor capturada: {baseline.Checks.Count} verificaciones.";
                ChangesStatusIsError = false;
            }
        }
        catch
        {
            // La captura automática de la línea base es best-effort.
        }
    }

    private void SelectSession(ProjectViewModel project, SessionViewModel session)
    {
        // Cierre limpio: al cambiar de sesión se fuerza un checkpoint incremental de la anterior.
        if (ActiveProject is not null && ActiveSession is not null &&
            (!ReferenceEquals(ActiveSession, session) || !ReferenceEquals(ActiveProject, project)))
        {
            _workspace.FlushSession(ActiveProject.Id, ActiveSession.Id);
        }

        var projectChanged = !ReferenceEquals(ActiveProject, project) || _loadedProjectId != project.Id;

        foreach (var candidate in Projects)
            candidate.IsActive = ReferenceEquals(candidate, project);

        foreach (var candidate in Projects.SelectMany(p => p.Sessions))
            candidate.IsSelected = ReferenceEquals(candidate, session);

        project.IsExpanded = true;

        if (projectChanged)
        {
            ActiveProject = project;
            _loadedProjectId = project.Id;
            LoadProjectState(project, restoreTab: true);
        }

        ActiveSession = session;

        var matchingMode = Modes.FirstOrDefault(m => m.Kind == session.Mode) ?? Modes.FirstOrDefault();
        if (matchingMode is not null)
            SelectMode(matchingMode);

        InitializeSessionTokens();
        LoadSessionAttachments();
        ReloadProposals(project);
        PersistActiveSelection(project, session.Id);
        NotifyChatChanged();
    }

    private void SelectProjectOnly(ProjectViewModel project)
    {
        var projectChanged = !ReferenceEquals(ActiveProject, project) || _loadedProjectId != project.Id;

        foreach (var candidate in Projects)
            candidate.IsActive = ReferenceEquals(candidate, project);

        foreach (var candidate in Projects.SelectMany(p => p.Sessions))
            candidate.IsSelected = false;

        project.IsExpanded = true;

        if (projectChanged)
        {
            ActiveProject = project;
            _loadedProjectId = project.Id;
            LoadProjectState(project, restoreTab: true);
        }

        ActiveSession = null;
        InitializeSessionTokens();
        LoadSessionAttachments();
        ReloadProposals(project);
        PersistActiveSelection(project, null);
        NotifyChatChanged();
    }

    private void InitializeSessionTokens()
    {
        _sessionTokensUsed = 0;
        if (ActiveProject is not null && ActiveSession is not null)
        {
            try
            {
                var state = _workspace.LoadProjectState(ActiveProject.Id);
                if (state.SessionTokensUsed.TryGetValue(ActiveSession.Id, out var used))
                    _sessionTokensUsed = used;
            }
            catch
            {
                // El contador de tokens es best-effort.
            }
        }

        UpdateTokenUsage();
    }

    private void UpdateTokenUsage()
    {
        var budget = Math.Max(1000, _settings.TokenBudgetPerSession);
        var used = _sessionTokensUsed;
        TokenUsageText = $"{used:N0} / {budget:N0} tokens";
        var ratio = (double)used / budget;
        HasTokenBudgetWarning = ratio >= 0.8;
        TokenBudgetExceeded = ratio >= 1.0;
        OnPropertyChanged(nameof(TokenBudgetWarningText));
    }

    private void RecordTokenUsage(AgentUsage usage)
    {
        if (ActiveProject is null || ActiveSession is null)
            return;

        var total = usage.TotalTokens;
        if (total <= 0)
            return;

        _sessionTokensUsed += total;
        var projectId = ActiveProject.Id;
        var sessionId = ActiveSession.Id;
        try
        {
            _workspace.UpdateProjectState(projectId, state => state.SessionTokensUsed[sessionId] = _sessionTokensUsed);
        }
        catch
        {
            // Si no se puede persistir el uso, el contador en memoria sigue activo.
        }

        UpdateTokenUsage();
    }

    private static string FormatProjectMemory(IReadOnlyList<ProjectMemoryEntry> entries)
    {
        if (entries.Count == 0)
            return "";

        var sb = new StringBuilder();
        foreach (var entry in entries.OrderByDescending(e => e.CreatedAt).Take(20))
            sb.AppendLine($"- [{entry.Kind}] {entry.Text}");
        return sb.ToString().Trim();
    }

    private static string FormatRefactorBaseline(RefactorBaseline? baseline)
    {
        if (baseline is null)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine($"Capturada {baseline.CapturedAt:yyyy-MM-dd HH:mm} ({baseline.Checks.Count} verificaciones):");
        foreach (var check in baseline.Checks)
            sb.AppendLine($"- {check.Name}: {check.Result}");
        return sb.ToString().Trim();
    }

    private void PersistActiveSelection(ProjectViewModel project, string? sessionId)
    {
        try
        {
            _workspace.UpdateProjectState(project.Id, state =>
            {
                state.LastOpenedAt = DateTimeOffset.Now;
                state.ActiveSessionId = sessionId;
            });
        }
        catch
        {
            // La selección activa no es crítica si no se puede persistir.
        }
    }

    private void LoadProjectState(ProjectViewModel project, bool restoreTab)
    {
        if (restoreTab)
        {
            var state = TryLoadProjectState(project.Id);
            var tab = state.ActiveInspectionTab;
            var hasTab = tab is "Context" or "Changes" or "Security";
            IsContextTabSelected = !hasTab || tab == "Context";
            IsChangesTabSelected = hasTab && tab == "Changes";
            IsSecurityTabSelected = hasTab && tab == "Security";
        }

        ReloadProposals(project);
        LoadVerifications(project);
        LoadSecurity(project);
    }

    private void ClearProjectPanels()
    {
        _allProposals.Clear();
        ChangeProposals.Clear();
        Verifications.Clear();
        SecurityFindings.Clear();
        HasSecurityScan = false;
        ChangesStatusMessage = "";
        ChangesStatusIsError = false;
        UpdateContextFiles();
        NotifyChangeCounters();
        OnPropertyChanged(nameof(HasVerifications));
        OnPropertyChanged(nameof(SecurityFindingsSummary));
        OnPropertyChanged(nameof(HasSecurityFindings));
        OnPropertyChanged(nameof(SecurityEmptyText));
    }

    private void EnsureLegacyChangesMigrated(ProjectViewModel project)
    {
        if (project.Sessions.Count == 0 || !_legacyChangesMigratedProjects.Add(project.Id))
            return;

        try
        {
            var activeId = ActiveSession is not null &&
                project.Sessions.Any(s => string.Equals(s.Id, ActiveSession.Id, StringComparison.Ordinal))
                    ? ActiveSession.Id
                    : null;
            var defaultSessionId = activeId ?? project.Sessions.FirstOrDefault()?.Id;
            _changeProposals.MigrateLegacy(project.Id, defaultSessionId);
        }
        catch
        {
            // La migración es best-effort; las propuestas existentes siguen en su archivo legado.
        }
    }

    private void ReloadProposals(ProjectViewModel? project)
    {
        _allProposals.Clear();

        if (project is not null)
        {
            EnsureLegacyChangesMigrated(project);

            var activeSessionId = ActiveSession is not null &&
                project.Sessions.Any(s => string.Equals(s.Id, ActiveSession.Id, StringComparison.Ordinal))
                    ? ActiveSession.Id
                    : null;

            IReadOnlyList<ChangeProposal> proposals;
            try
            {
                // Cada sesión lee solo su propia caché de cambios.
                proposals = activeSessionId is null
                    ? []
                    : _changeProposals.GetProposals(project.Id, activeSessionId);
            }
            catch
            {
                proposals = [];
            }

            foreach (var proposal in proposals)
            {
                if (!string.Equals(proposal.SessionId, activeSessionId, StringComparison.Ordinal))
                    continue;

                _allProposals.Add(new ChangeProposalViewModel(
                    proposal,
                    item => RequestReviewChanges(item.Id),
                    ApplyProposal,
                    DiscardProposal,
                    RequestRevertProposal));
            }
        }

        // Si la pestaña visible se quedó sin elementos, lleva al usuario a la que sí tiene contenido.
        if (ChangeFilter == "Pending" &&
            _allProposals.Count > 0 &&
            !_allProposals.Any(p => p.Model.Status == ChangeProposalStatus.Pending))
        {
            var nextFilter = _allProposals.Any(p => p.Model.Status == ChangeProposalStatus.Applied)
                ? "Applied"
                : "History";
            if (ChangeFilter != nextFilter)
                ChangeFilter = nextFilter;
        }

        ApplyChangeFilter();
    }

    private void ApplyChangeFilter()
    {
        ChangeProposals.Clear();

        IEnumerable<ChangeProposalViewModel> source = _allProposals;
        source = ChangeFilter switch
        {
            "Pending" => source.Where(p => p.Model.Status == ChangeProposalStatus.Pending),
            "Applied" => source.Where(p => p.Model.Status == ChangeProposalStatus.Applied),
            "History" => source.Where(p => p.Model.Status is ChangeProposalStatus.Discarded or ChangeProposalStatus.Reverted),
            _ => source
        };

        foreach (var proposal in source)
            ChangeProposals.Add(proposal);

        UpdateContextFiles();
        NotifyChangeCounters();
    }

    private void NotifyChangeCounters()
    {
        OnPropertyChanged(nameof(ChangedFilesSummary));
        OnPropertyChanged(nameof(HasChangeProposals));
        OnPropertyChanged(nameof(HasVisibleChangeProposals));
        OnPropertyChanged(nameof(CanApplyPendingChanges));
        OnPropertyChanged(nameof(CanRevertAppliedChanges));
        OnPropertyChanged(nameof(PendingFilterLabel));
        OnPropertyChanged(nameof(AppliedFilterLabel));
        OnPropertyChanged(nameof(HistoryFilterLabel));
        OnPropertyChanged(nameof(ApplyPendingLabel));
        OnPropertyChanged(nameof(RevertAppliedLabel));
        OnPropertyChanged(nameof(ChangeFilterEmptyText));
    }

    private void LoadVerifications(ProjectViewModel project)
    {
        Verifications.Clear();

        IReadOnlyList<VerificationCheck> checks;
        try
        {
            checks = _verificationService.GetChecks(project.Model);
        }
        catch (Exception ex)
        {
            checks = [new VerificationCheck("Verificaciones", ex.Message, true, false)];
        }

        foreach (var check in checks)
            Verifications.Add(check);

        OnPropertyChanged(nameof(HasVerifications));
    }

    private void LoadSecurity(ProjectViewModel project)
    {
        SecurityFindings.Clear();
        var snapshot = _securityScanner.GetCached(project.Id);
        SecurityDashboardReport? report = null;
        try
        {
            report = _securityScanner.GetPublishedReport(project.Id);
        }
        catch
        {
            // Sin informe publicado disponible.
        }

        var findings = new List<SecurityFinding>(snapshot.Findings);
        if (report is not null)
        {
            foreach (var vulnerability in report.Vulnerabilities)
            {
                var alreadyListed = findings.Any(f =>
                    string.Equals(f.Title, vulnerability.Title, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(f.Location, vulnerability.Location, StringComparison.OrdinalIgnoreCase));
                if (!alreadyListed)
                    findings.Add(ToSecurityFinding(vulnerability));
            }
        }

        foreach (var finding in findings.OrderBy(f => SeverityRank(f.Severity)))
            SecurityFindings.Add(finding);

        HasSecurityScan = snapshot.HasScanned || report is not null;

        OnPropertyChanged(nameof(SecurityFindingsSummary));
        OnPropertyChanged(nameof(HasSecurityFindings));
        OnPropertyChanged(nameof(SecurityEmptyText));
    }

    private static SecurityFinding ToSecurityFinding(SecurityReportVulnerability vulnerability)
    {
        var (severity, background, cardBackground, cardBorder) = vulnerability.Severity.ToUpperInvariant() switch
        {
            "ALTA" => ("ALTA", "#B62B25", "#1E1416", "#4A2424"),
            "MEDIA" => ("MEDIA", "#9A7418", "#1D1A12", "#4A3D1D"),
            _ => ("BAJA", "#2F6FA8", "#111A24", "#24405A")
        };

        return new SecurityFinding(
            severity,
            vulnerability.Title,
            vulnerability.Location,
            background,
            cardBackground,
            cardBorder,
            vulnerability.Evidence,
            vulnerability.Remediation,
            vulnerability.Description,
            "Informe IA",
            vulnerability.Importance);
    }

    private static int SeverityRank(string severity) => severity.ToUpperInvariant() switch
    {
        "ALTA" => 0,
        "MEDIA" => 1,
        _ => 2
    };

    private void UpdateContextFiles()
    {
        ContextFiles.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var attachment in Attachments)
        {
            if (!seen.Add(attachment.Name))
                continue;
            var color = attachment.Kind == AttachmentKind.File ? "#8FBFFF" : "#B7C0D3";
            ContextFiles.Add(new ContextFile(attachment.Name, color));
        }

        foreach (var proposal in _allProposals)
        {
            if (proposal.Model.Status is not (ChangeProposalStatus.Pending or ChangeProposalStatus.Applied))
                continue;

            if (!seen.Add(proposal.FilePath))
                continue;
            ContextFiles.Add(new ContextFile(proposal.FilePath, proposal.Model.Status == ChangeProposalStatus.Pending ? "#D29922" : "#3FB950"));
        }

        OnPropertyChanged(nameof(HasContextFiles));
    }

    private void CreateSession(ProjectViewModel project)
    {
        var mode = _selectedMode?.Kind ?? AgentModeKind.Development;
        var session = _workspace.CreateSession(project.Id, mode);
        var sessionViewModel = project.AddSession(session);
        sessionViewModel.IsHistoryLoaded = true;
        project.IsExpanded = true;
        SelectSession(project, sessionViewModel);
    }

    private void StartNewSessionInActiveProject()
    {
        if (ActiveProject is not null)
            CreateSession(ActiveProject);
    }

    private void SelectInspectionTab(string? tab)
    {
        IsContextTabSelected = tab == "Context";
        IsChangesTabSelected = tab == "Changes";
        IsSecurityTabSelected = tab == "Security";

        if (ActiveProject is not null && tab is "Context" or "Changes" or "Security")
        {
            try
            {
                _workspace.UpdateProjectState(ActiveProject.Id, state => state.ActiveInspectionTab = tab);
            }
            catch
            {
                // Preferencia no crítica.
            }
        }
    }

    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        WorkspaceNotice = "";
        try
        {
            var path = await _folderPickerService.PickFolderAsync("Selecciona la carpeta del proyecto");
            if (string.IsNullOrWhiteSpace(path))
                return;

            var project = _workspace.AddProject(path);
            var projectViewModel = Projects.FirstOrDefault(p => string.Equals(p.Id, project.Id, StringComparison.Ordinal));
            if (projectViewModel is null)
            {
                projectViewModel = CreateProjectViewModel(project);
                Projects.Insert(0, projectViewModel);
                OnPropertyChanged(nameof(ProjectsCountLabel));
                OnPropertyChanged(nameof(HasProjects));
            }

            projectViewModel.IsExpanded = true;
            if (projectViewModel.Sessions.Count == 0)
                CreateSession(projectViewModel);
            else
                SelectSession(projectViewModel, projectViewModel.Sessions[0]);
        }
        catch (Exception ex)
        {
            WorkspaceNotice = $"No se pudo abrir el proyecto: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RefreshMcpAsync()
    {
        string? error = null;
        try
        {
            await _mcpService.RefreshAsync(ActiveProject?.Model);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        UpdateMcpState(error);
    }

    private void UpdateMcpState(string? error)
    {
        McpTools.Clear();
        foreach (var tool in _projectToolService.GetBuiltInToolInfos())
            McpTools.Add(tool);
        foreach (var tool in _mcpService.GetToolInfos())
            McpTools.Add(tool);

        McpServers.Clear();
        foreach (var status in _mcpService.GetServerStatuses())
            McpServers.Add(new McpServerViewModel(status, ToggleMcpServer, EditMcpServer, DeleteMcpServer));
        OnPropertyChanged(nameof(HasMcpServers));

        var warnings = _mcpService.Warnings.ToList();
        if (!string.IsNullOrWhiteSpace(error))
            warnings.Insert(0, error);

        if (warnings.Count > 0)
        {
            McpStatusDetail = string.Join(" · ", warnings);
        }
        else if (_mcpService.ConfiguredServerCount == 0)
        {
            McpStatusDetail = "Sin servidores MCP configurados. Añade servidores a mcp.json y pulsa Recargar MCP.";
        }
        else
        {
            var activeTools = _mcpService.GetToolInfos().Count(t => t.IsActive);
            McpStatusDetail = $"{_mcpService.ConfiguredServerCount} servidor(es) MCP conectados · {activeTools} herramientas";
        }

        OnPropertyChanged(nameof(McpToolsCountLabel));
        OnPropertyChanged(nameof(McpStatusText));
    }

    private void OnMcpServiceStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            UpdateMcpState(null);
        else
            Dispatcher.UIThread.Post(() => UpdateMcpState(null));
    }

    private void ToggleMcpServer(string name)
    {
        var status = _mcpService.GetServerStatuses().FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
        if (status is null)
            return;

        _ = ToggleMcpServerAsync(name, !status.Enabled);
    }

    private async Task ToggleMcpServerAsync(string name, bool enabled)
    {
        try
        {
            await _mcpService.SetServerEnabledAsync(name, enabled, ActiveProject?.Model);
            McpManagerMessage = enabled ? $"Servidor '{name}' activado." : $"Servidor '{name}' desactivado.";
            UpdateMcpState(null);
        }
        catch (Exception ex)
        {
            McpManagerMessage = $"No se pudo actualizar {name}: {ex.Message}";
        }
    }

    private void EditMcpServer(string name)
    {
        var configs = _mcpService.GetServerConfigs();
        if (!configs.TryGetValue(name, out var server) || server is null)
            return;

        _mcpEditingOriginalName = name;
        IsEditingExistingMcpServer = true;
        McpEditorTitle = $"Editar servidor · {name}";
        McpEditName = name;
        McpEditTransport = NormalizeTransportForUi(server.Transport, server.Command, server.Url);
        McpEditCommand = server.Command ?? "";
        McpEditArgs = string.Join("\n", server.Args ?? []);
        McpEditUrl = server.Url ?? "";
        McpEditHeaders = string.Join("\n", (server.Headers ?? new Dictionary<string, string>())
            .Select(pair => $"{pair.Key}: {pair.Value}"));
        McpEditAutoApprove = server.AutoApprove;
        McpEditEnabled = server.Enabled;
        McpEditError = "";
        McpManagerMessage = "";
        IsMcpEditorOpen = true;
    }

    [RelayCommand]
    private void NewMcpServer()
    {
        _mcpEditingOriginalName = null;
        IsEditingExistingMcpServer = false;
        McpEditorTitle = "Nuevo servidor MCP";
        McpEditName = "";
        McpEditTransport = "stdio";
        McpEditCommand = "";
        McpEditArgs = "";
        McpEditUrl = "";
        McpEditHeaders = "";
        McpEditAutoApprove = false;
        McpEditEnabled = true;
        McpEditError = "";
        McpManagerMessage = "";
        IsMcpEditorOpen = true;
    }

    [RelayCommand]
    private void CancelMcpEdit()
    {
        IsMcpEditorOpen = false;
        McpEditError = "";
        _mcpEditingOriginalName = null;
    }

    [RelayCommand]
    private async Task SaveMcpServerAsync()
    {
        McpEditError = "";
        McpManagerMessage = "";

        var name = McpEditName.Trim();
        if (name.Length == 0)
        {
            McpEditError = "Indica un nombre para el servidor.";
            return;
        }

        var configs = _mcpService.GetServerConfigs();
        if (_mcpEditingOriginalName is null && configs.ContainsKey(name))
        {
            McpEditError = $"Ya existe un servidor llamado '{name}'.";
            return;
        }

        var transport = NormalizeTransportForUi(McpEditTransport, McpEditCommand, McpEditUrl);
        if (transport == "stdio" && string.IsNullOrWhiteSpace(McpEditCommand))
        {
            McpEditError = "Indica el comando a ejecutar (por ejemplo npx o node).";
            return;
        }

        if (transport != "stdio")
        {
            var url = McpEditUrl.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                McpEditError = "Indica una URL http:// o https:// válida.";
                return;
            }
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (transport != "stdio")
        {
            foreach (var line in McpEditHeaders.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = line.IndexOf(':');
                if (separator <= 0)
                {
                    McpEditError = $"Cabecera no válida: '{line}'. Usa el formato Clave: Valor.";
                    return;
                }

                var key = line[..separator].Trim();
                var value = line[(separator + 1)..].Trim();
                if (key.Length == 0)
                {
                    McpEditError = $"Cabecera no válida: '{line}'. Usa el formato Clave: Valor.";
                    return;
                }

                headers[key] = value;
            }
        }

        var args = transport == "stdio"
            ? McpEditArgs.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];

        var env = new Dictionary<string, string>();
        if (_mcpEditingOriginalName is not null &&
            configs.TryGetValue(_mcpEditingOriginalName, out var existing) &&
            existing?.Env is not null)
        {
            env = existing.Env;
        }

        var server = new McpServerConfig
        {
            Transport = transport,
            Command = transport == "stdio" ? McpEditCommand.Trim() : "",
            Args = args,
            Env = env,
            Url = transport == "stdio" ? "" : McpEditUrl.Trim(),
            Headers = headers,
            Enabled = McpEditEnabled,
            AutoApprove = McpEditAutoApprove
        };

        try
        {
            await _mcpService.SaveServerAsync(name, server, ActiveProject?.Model);
        }
        catch (Exception ex)
        {
            McpEditError = ex.Message;
            return;
        }

        IsMcpEditorOpen = false;
        _mcpEditingOriginalName = null;
        McpManagerMessage = $"Servidor '{name}' guardado y recargado.";
        UpdateMcpState(null);
    }

    private void DeleteMcpServer(string name) => _ = DeleteMcpServerAsync(name);

    [RelayCommand]
    private async Task DeleteMcpServerAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        try
        {
            await _mcpService.RemoveServerAsync(name, ActiveProject?.Model);
        }
        catch (Exception ex)
        {
            McpManagerMessage = $"No se pudo eliminar {name}: {ex.Message}";
            return;
        }

        if (string.Equals(_mcpEditingOriginalName, name, StringComparison.Ordinal))
        {
            IsMcpEditorOpen = false;
            McpEditError = "";
            _mcpEditingOriginalName = null;
        }

        McpManagerMessage = $"Servidor '{name}' eliminado.";
        UpdateMcpState(null);
    }

    private static string NormalizeTransportForUi(string? transport, string? command, string? url)
    {
        var value = (transport ?? "").Trim().ToLowerInvariant();
        if (value is "http" or "streamable-http" or "streamablehttp")
            return "http";
        if (value == "sse")
            return "sse";
        if (value is "stdio" or "local")
            return "stdio";
        if (value.Length == 0 && string.IsNullOrWhiteSpace(command) && !string.IsNullOrWhiteSpace(url))
            return "http";
        return "stdio";
    }

    private async Task<bool> RequestToolApprovalAsync(string serverName, string toolName, string argumentsJson)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(
                () => RequestToolApprovalAsync(serverName, toolName, argumentsJson));
        }

        await _toolApprovalGate.WaitAsync();
        try
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _toolApprovalCompletion = completion;
            IsSettingsOpen = false;
            ToolApprovalServer = serverName;
            ToolApprovalTool = toolName;
            ToolApprovalArguments = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
            IsToolApprovalOpen = true;
            return await completion.Task;
        }
        finally
        {
            _toolApprovalCompletion = null;
            IsToolApprovalOpen = false;
            _toolApprovalGate.Release();
        }
    }

    private void CompleteToolApproval(bool approved)
    {
        _toolApprovalCompletion?.TrySetResult(approved);
    }

    [RelayCommand]
    private async Task RunVerificationAsync()
    {
        var project = ActiveProject;
        if (project is null || IsRunningVerification)
            return;

        IsRunningVerification = true;
        try
        {
            var checks = await _verificationService.RunAsync(project.Model);
            if (ReferenceEquals(ActiveProject, project))
            {
                Verifications.Clear();
                foreach (var check in checks)
                    Verifications.Add(check);
                OnPropertyChanged(nameof(HasVerifications));
            }
        }
        catch (Exception ex)
        {
            Verifications.Add(new VerificationCheck("Verificaciones", $"Error: {ex.Message}", true, false));
            OnPropertyChanged(nameof(HasVerifications));
        }
        finally
        {
            IsRunningVerification = false;
        }
    }

    /// <summary>Pide a Emily que corrija una vulnerabilidad concreta del informe IA.</summary>
    public async Task<string?> RunSecurityFixAsync(SecurityReportVulnerability vulnerability)
    {
        var project = ActiveProject;
        if (project is null)
            return "No hay un proyecto activo.";

        if (IsBusy)
            return "Emily ya está respondiendo. Espera a que termine para corregir la vulnerabilidad.";

        if (ActiveSession is null)
            CreateSession(project);

        if (ActiveSession is null)
            return "No se pudo crear una sesión para la corrección.";

        var text = $"Corrige la vulnerabilidad «{vulnerability.Title}» ({vulnerability.Location}) del informe de seguridad.";
        return await SendMessageTextAsync(
            text,
            clearComposer: false,
            AgentModeKind.Sanitization,
            BuildSecurityFixSystemPrompt(vulnerability));
    }

    private static string BuildSecurityFixSystemPrompt(SecurityReportVulnerability vulnerability)
    {
        var sb = new StringBuilder();
        sb.AppendLine("El desarrollador eligió corregir esta vulnerabilidad del informe de seguridad del dashboard:");
        sb.AppendLine($"- Severidad: {vulnerability.Severity}");
        sb.AppendLine($"- Título: {vulnerability.Title}");
        sb.AppendLine($"- Ubicación: {vulnerability.Location}");
        if (!string.IsNullOrWhiteSpace(vulnerability.Description))
            sb.AppendLine($"- Descripción: {LimitText(vulnerability.Description, 1200)}");
        if (!string.IsNullOrWhiteSpace(vulnerability.Evidence))
            sb.AppendLine($"- Evidencia: {LimitText(vulnerability.Evidence, 800)}");
        if (!string.IsNullOrWhiteSpace(vulnerability.Remediation))
            sb.AppendLine($"- Corrección sugerida: {LimitText(vulnerability.Remediation, 1200)}");
        sb.AppendLine($"- Importancia asignada por el desarrollador: {ImportanceLabel(vulnerability.Importance)}");
        sb.AppendLine(string.IsNullOrWhiteSpace(vulnerability.DeveloperComment)
            ? "- Comentario del desarrollador: (sin comentario)."
            : $"- Comentario del desarrollador: {vulnerability.DeveloperComment.Trim()}");
        sb.AppendLine();
        sb.AppendLine("Corrige únicamente esta vulnerabilidad y respeta el comentario del desarrollador. No toques otras vulnerabilidades marcadas como «No importante». Propón los cambios con las herramientas, explica el riesgo mitigado y vuelve a verificar.");
        return sb.ToString().Trim();
    }

    private string BuildPublishedSecurityReportContext(string projectId)
    {
        SecurityDashboardReport? report;
        try
        {
            report = _securityScanner.GetPublishedReport(projectId);
        }
        catch
        {
            return "";
        }

        if (report is null || report.Vulnerabilities.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine($"Informe: {report.Title}");
        if (!string.IsNullOrWhiteSpace(report.Summary))
            sb.AppendLine(LimitText(report.Summary, 1200));

        for (var i = 0; i < report.Vulnerabilities.Count; i++)
        {
            var v = report.Vulnerabilities[i];
            sb.AppendLine($"- [{i + 1}] {v.Severity} · {ImportanceLabel(v.Importance)} · {v.Title} ({v.Location})");
            if (!string.IsNullOrWhiteSpace(v.Description))
                sb.AppendLine($"  Descripción: {LimitText(v.Description, 300)}");
            if (!string.IsNullOrWhiteSpace(v.Evidence))
                sb.AppendLine($"  Evidencia: {LimitText(v.Evidence, 200)}");
            if (!string.IsNullOrWhiteSpace(v.Remediation))
                sb.AppendLine($"  Corrección sugerida: {LimitText(v.Remediation, 300)}");
            if (!string.IsNullOrWhiteSpace(v.DeveloperComment))
                sb.AppendLine($"  Comentario del desarrollador: {LimitText(v.DeveloperComment, 500)}");
        }

        return sb.ToString().Trim();
    }

    private static string ImportanceLabel(string? importance) => importance switch
    {
        "Importante" => "Importante",
        "No importante" => "No importante",
        _ => "Sin decidir"
    };

    private static string LimitText(string value, int maxLength)
    {
        var text = (value ?? "").Trim();
        return text.Length <= maxLength ? text : text[..maxLength] + "…";
    }

    private const string SecurityAuditPrompt =
        "Analiza ahora la seguridad de este proyecto. Revisa el código y ejecuta las herramientas necesarias (incluye las auditorías de dependencias con ejecutar_verificacion) y publica el informe actualizado con publicar_dashboard_seguridad con todas las vulnerabilidades encontradas; si no hay hallazgos, publica un informe indicando que no se encontraron vulnerabilidades. En este paso solo analiza y publica el informe: no propongas ni apliques cambios.";

    [RelayCommand]
    private async Task ScanSecurityAsync()
    {
        var project = ActiveProject;
        if (project is null || IsScanningSecurity)
            return;

        IsScanningSecurity = true;
        try
        {
            await RunSecurityAnalysisAsync();
        }
        catch (Exception ex)
        {
            SecurityFindings.Clear();
            SecurityFindings.Add(new SecurityFinding(
                "MEDIA",
                $"No se pudo completar el análisis: {ex.Message}",
                project.Path,
                "#9A7418",
                "#1D1A12",
                "#4A3D1D"));
            OnPropertyChanged(nameof(SecurityFindingsSummary));
            OnPropertyChanged(nameof(HasSecurityFindings));
        }
        finally
        {
            IsScanningSecurity = false;
        }
    }

    /// <summary>
    /// Ejecuta el análisis de seguridad completo del proyecto activo: escaneo local y, después,
    /// una auditoría con la IA que publica el informe en el dashboard. Devuelve un mensaje de
    /// error para mostrar en la UI, o null si terminó correctamente.
    /// </summary>
    public async Task<string?> RunSecurityAnalysisAsync()
    {
        var project = ActiveProject;
        if (project is null)
            return "No hay un proyecto activo.";

        await Task.Run(() => _securityScanner.Scan(project.Model));
        if (ReferenceEquals(ActiveProject, project))
            LoadSecurity(project);

        if (!ReferenceEquals(ActiveProject, project))
            return null;

        if (IsBusy)
            return "Emily ya está respondiendo. Espera a que termine para completar el análisis con IA.";

        if (ActiveSession is null)
            CreateSession(project);

        if (ActiveSession is null)
            return "No se pudo crear una sesión para el análisis con IA.";

        return await SendMessageTextAsync(SecurityAuditPrompt, clearComposer: false, AgentModeKind.Sanitization);
    }

    private void RequestReviewChanges(string? proposalId)
    {
        if (ActiveProject is not null)
            ReviewChangesRequested?.Invoke(proposalId);
    }

    /// <summary>Crea el estado de la ventana de revisión para el proyecto activo.</summary>
    public ChangeReviewViewModel? CreateChangeReview(string? proposalId)
    {
        var project = ActiveProject;
        if (project is null)
            return null;

        return new ChangeReviewViewModel(
            project.Id,
            project.Name,
            project.Model.Path,
            _changeProposals,
            proposalId,
            ActiveSession?.Id);
    }

    /// <summary>Recarga las propuestas cuando cambiaron desde la ventana de revisión.</summary>
    public void RefreshProposalsFromStorage()
    {
        if (ActiveProject is not null)
            ReloadProposals(ActiveProject);
    }

    private void RequestDashboard()
    {
        if (ActiveProject is not null)
            DashboardRequested?.Invoke();
    }

    /// <summary>Crea el estado del dashboard del proyecto activo.</summary>
    public ProjectDashboardViewModel? CreateDashboard()
    {
        var project = ActiveProject;
        if (project is null)
            return null;

        EnsureLegacyChangesMigrated(project);
        return new ProjectDashboardViewModel(
            project.Model,
            _changeProposals,
            _securityScanner,
            _workspace);
    }

    /// <summary>Refresca el panel de seguridad tras un análisis lanzado desde el dashboard.</summary>
    public void RefreshSecurityFromStorage()
    {
        if (ActiveProject is not null)
            LoadSecurity(ActiveProject);
    }

    private void SetChangesStatus(string message, bool isError)
    {
        ChangesStatusIsError = isError;
        ChangesStatusMessage = message;
    }

    private void RequestRenameProject(ProjectViewModel project)
    {
        _nameEditProject = project;
        _nameEditSession = null;
        NameEditorTitle = "Renombrar proyecto";
        NameEditorValue = project.Name;
        NameEditorError = "";
        IsNameEditorOpen = true;
    }

    private void RequestRenameSession(ProjectViewModel project, SessionViewModel session)
    {
        _nameEditProject = project;
        _nameEditSession = session;
        NameEditorTitle = "Renombrar sesión";
        NameEditorValue = session.Title;
        NameEditorError = "";
        IsNameEditorOpen = true;
    }

    private void CancelNameEdit()
    {
        IsNameEditorOpen = false;
        NameEditorError = "";
        _nameEditProject = null;
        _nameEditSession = null;
    }

    private void SaveNameEdit()
    {
        NameEditorError = "";
        var value = NameEditorValue.Trim();
        if (value.Length == 0)
        {
            NameEditorError = "El nombre no puede estar vacío.";
            return;
        }

        if (value.Length > 80)
        {
            NameEditorError = "El nombre no puede superar los 80 caracteres.";
            return;
        }

        var project = _nameEditProject;
        var session = _nameEditSession;
        if (project is null)
        {
            CancelNameEdit();
            return;
        }

        try
        {
            if (session is not null)
            {
                _workspace.RenameSession(project.Id, session.Id, value);
                session.Rename(value);
                project.NotifySessionsChanged();
                if (ReferenceEquals(ActiveSession, session))
                    OnPropertyChanged(nameof(ActiveSessionTitle));
            }
            else
            {
                _workspace.RenameProject(project.Id, value);
                project.Rename(value);
                OnPropertyChanged(nameof(ActiveSessionSubtitle));
            }
        }
        catch (Exception ex)
        {
            NameEditorError = $"No se pudo guardar: {ex.Message}";
            return;
        }

        IsNameEditorOpen = false;
        _nameEditProject = null;
        _nameEditSession = null;
    }

    private void RequestDeleteProject(ProjectViewModel project)
    {
        _pendingConfirm = () => DeleteProject(project);
        ConfirmTitle = "Eliminar proyecto";
        ConfirmMessage = $"Se quitará «{project.Name}» de Emily y se borrará su caché local (sesiones, cambios propuestos y copias de seguridad). La carpeta del proyecto en disco no se modifica.";
        ConfirmAcceptLabel = "Eliminar proyecto";
        IsConfirmOpen = true;
    }

    private void RequestDeleteSession(ProjectViewModel project, SessionViewModel session)
    {
        _pendingConfirm = () => DeleteSession(project, session);
        ConfirmTitle = "Eliminar sesión";
        ConfirmMessage = $"Se eliminará la sesión «{session.Title}» y sus mensajes guardados. Esta acción no se puede deshacer.";
        ConfirmAcceptLabel = "Eliminar sesión";
        IsConfirmOpen = true;
    }

    private void CancelConfirm()
    {
        IsConfirmOpen = false;
        _pendingConfirm = null;
    }

    private void AcceptConfirm()
    {
        var action = _pendingConfirm;
        IsConfirmOpen = false;
        _pendingConfirm = null;
        action?.Invoke();
    }

    private void DeleteProject(ProjectViewModel project)
    {
        try
        {
            _workspace.RemoveProject(project.Id);
        }
        catch (Exception ex)
        {
            WorkspaceNotice = $"No se pudo eliminar el proyecto: {ex.Message}";
            return;
        }

        var wasActive = ReferenceEquals(ActiveProject, project);
        Projects.Remove(project);
        OnPropertyChanged(nameof(ProjectsCountLabel));
        OnPropertyChanged(nameof(HasProjects));

        if (!wasActive)
            return;

        if (Projects.Count == 0)
        {
            ActiveSession = null;
            ActiveProject = null;
            _loadedProjectId = null;
            ClearProjectPanels();
            SelectInspectionTab("Context");
            NotifyChatChanged();
            return;
        }

        var next = Projects.FirstOrDefault(p => p.Sessions.Count > 0) ?? Projects[0];
        if (next.Sessions.Count > 0)
            SelectSession(next, next.Sessions[0]);
        else
            SelectProjectOnly(next);
    }

    private void RepairSessions(ProjectViewModel project)
    {
        var activeId = ReferenceEquals(ActiveProject, project) ? ActiveSession?.Id : null;
        Emily.Services.Storage.SessionRecoveryReport report;
        try
        {
            report = _workspace.RepairSessions(project.Id);
        }
        catch (Exception ex)
        {
            WorkspaceNotice = $"No se pudieron reparar las sesiones: {ex.Message}";
            return;
        }

        project.ReloadSessions();
        OnPropertyChanged(nameof(ActiveSessionSubtitle));
        WorkspaceNotice = report.HasIssues
            ? $"Sesiones revisadas: {report.Summary}."
            : "Las sesiones ya estaban sanas.";

        if (!ReferenceEquals(ActiveProject, project))
            return;

        var target = activeId is null
            ? null
            : project.Sessions.FirstOrDefault(s => string.Equals(s.Id, activeId, StringComparison.Ordinal));
        if (target is not null)
            SelectSession(project, target);
        else if (project.Sessions.Count > 0)
            SelectSession(project, project.Sessions[0]);
        else
            SelectProjectOnly(project);
    }

    private void DeleteSession(ProjectViewModel project, SessionViewModel session)
    {
        try
        {
            _workspace.DeleteSession(project.Id, session.Id);
        }
        catch (Exception ex)
        {
            WorkspaceNotice = $"No se pudo eliminar la sesión: {ex.Message}";
            return;
        }

        var wasActive = ReferenceEquals(ActiveSession, session);
        project.RemoveSession(session);
        OnPropertyChanged(nameof(ActiveSessionSubtitle));

        if (!wasActive || !ReferenceEquals(ActiveProject, project))
            return;

        if (project.Sessions.Count > 0)
            SelectSession(project, project.Sessions[0]);
        else
            SelectProjectOnly(project);
    }

    private void ApplyProposal(ChangeProposalViewModel proposal)
    {
        var project = ActiveProject;
        if (project is null)
            return;

        string message;
        var isError = false;
        try
        {
            _changeProposals.Apply(project.Id, project.Model.Path, proposal.Id, ActiveSession?.Id);
            message = $"Cambio aplicado: {proposal.FilePath}";
        }
        catch (Exception ex)
        {
            isError = true;
            message = $"No se pudo aplicar {proposal.FilePath}: {ex.Message}";
        }

        var changedPath = proposal.FilePath;
        ReloadProposals(project);
        SetChangesStatus(message, isError);
        if (!isError)
            StartPostChangeChecks(project, [changedPath]);
    }

    private void DiscardProposal(ChangeProposalViewModel proposal)
    {
        var project = ActiveProject;
        if (project is null)
            return;

        string message;
        var isError = false;
        try
        {
            _changeProposals.Discard(project.Id, proposal.Id, ActiveSession?.Id);
            message = $"Cambio descartado: {proposal.FilePath}";
        }
        catch (Exception ex)
        {
            isError = true;
            message = $"No se pudo descartar {proposal.FilePath}: {ex.Message}";
        }

        ReloadProposals(project);
        SetChangesStatus(message, isError);
    }

    private void RequestRevertProposal(ChangeProposalViewModel proposal)
    {
        if (ActiveProject is null)
            return;

        var id = proposal.Id;
        var path = proposal.FilePath;
        _pendingConfirm = () => ExecuteRevertProposal(id);
        ConfirmTitle = "Revertir cambio";
        ConfirmMessage = proposal.Model.ExistedBefore
            ? $"Se restaurará el contenido anterior de «{path}» y se quitará lo aplicado."
            : $"Se eliminará «{path}», el archivo que se creó al aplicar este cambio.";
        ConfirmAcceptLabel = "Revertir";
        IsConfirmOpen = true;
    }

    private void ExecuteRevertProposal(string proposalId)
    {
        var project = ActiveProject;
        if (project is null)
            return;

        var proposal = _allProposals.FirstOrDefault(p => string.Equals(p.Id, proposalId, StringComparison.Ordinal));
        var filePath = proposal?.FilePath ?? proposalId;

        string message;
        var isError = false;
        try
        {
            _changeProposals.Revert(project.Id, project.Model.Path, proposalId, ActiveSession?.Id);
            message = $"Cambio revertido: {filePath}";
        }
        catch (Exception ex)
        {
            isError = true;
            message = $"No se pudo revertir {filePath}: {ex.Message}";
        }

        ReloadProposals(project);
        SetChangesStatus(message, isError);
        if (!isError)
            StartPostChangeChecks(project, [filePath]);
    }

    [RelayCommand]
    private void ApplyAllChanges()
    {
        var project = ActiveProject;
        if (project is null)
            return;

        var pending = _allProposals.Where(p => p.CanApply).ToList();
        if (pending.Count == 0)
        {
            SetChangesStatus("No hay cambios pendientes de aplicar.", false);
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
        var project = ActiveProject;
        if (project is null)
            return;

        var applied = 0;
        var errors = new List<string>();
        var changedPaths = new List<string>();
        foreach (var proposalId in proposalIds)
        {
            var filePath = _allProposals.FirstOrDefault(p => string.Equals(p.Id, proposalId, StringComparison.Ordinal))?.FilePath ?? proposalId;
            try
            {
                _changeProposals.Apply(project.Id, project.Model.Path, proposalId, ActiveSession?.Id);
                applied++;
                changedPaths.Add(filePath);
            }
            catch (Exception ex)
            {
                errors.Add($"{filePath}: {ex.Message}");
            }
        }

        ReloadProposals(project);
        if (errors.Count == 0)
        {
            SetChangesStatus(
                applied == 1 ? "1 cambio aplicado." : $"{applied} cambios aplicados.",
                false);
        }
        else
        {
            SetChangesStatus($"{applied} aplicados, {errors.Count} con error. {errors[0]}", true);
        }

        if (applied > 0)
            StartPostChangeChecks(project, changedPaths);
    }

    [RelayCommand]
    private void RevertAllChanges()
    {
        var project = ActiveProject;
        if (project is null)
            return;

        var applied = _allProposals.Where(p => p.CanRevert).ToList();
        if (applied.Count == 0)
        {
            SetChangesStatus("No hay cambios aplicados para revertir.", false);
            return;
        }

        var ids = applied.Select(p => p.Id).ToList();
        var fileList = string.Join("\n", applied.Select(p => "· " + p.FilePath));
        _pendingConfirm = () => ExecuteRevertAll(ids);
        ConfirmTitle = applied.Count == 1 ? "Revertir cambio aplicado" : $"Revertir {applied.Count} cambios aplicados";
        ConfirmMessage = $"Se restaurará el estado anterior de:\n{fileList}\n\nLos archivos modificados externamente no se tocarán.";
        ConfirmAcceptLabel = applied.Count == 1 ? "Revertir cambio" : "Revertir cambios";
        IsConfirmOpen = true;
    }

    private void ExecuteRevertAll(IReadOnlyList<string> proposalIds)
    {
        var project = ActiveProject;
        if (project is null)
            return;

        var reverted = 0;
        var errors = new List<string>();
        var changedPaths = new List<string>();
        for (var i = proposalIds.Count - 1; i >= 0; i--)
        {
            var proposalId = proposalIds[i];
            var filePath = _allProposals.FirstOrDefault(p => string.Equals(p.Id, proposalId, StringComparison.Ordinal))?.FilePath ?? proposalId;
            try
            {
                _changeProposals.Revert(project.Id, project.Model.Path, proposalId, ActiveSession?.Id);
                reverted++;
                changedPaths.Add(filePath);
            }
            catch (Exception ex)
            {
                errors.Add($"{filePath}: {ex.Message}");
            }
        }

        ReloadProposals(project);
        if (errors.Count == 0)
        {
            SetChangesStatus(
                reverted == 1 ? "1 cambio revertido." : $"{reverted} cambios revertidos.",
                false);
        }
        else
        {
            SetChangesStatus($"{reverted} revertidos, {errors.Count} con error. {errors[0]}", true);
        }

        if (reverted > 0)
            StartPostChangeChecks(project, changedPaths);
    }

    /// <summary>Tras aplicar o revertir cambios se ejecutan verificaciones y se re-escanea seguridad.</summary>
    private void StartPostChangeChecks(ProjectViewModel project, IReadOnlyList<string>? changedPaths = null)
    {
        if (!ReferenceEquals(ActiveProject, project))
            return;

        _ = RunPostChangeChecksAsync(project, changedPaths);
    }

    private async Task RunPostChangeChecksAsync(ProjectViewModel project, IReadOnlyList<string>? changedPaths = null)
    {
        try
        {
            var checks = await _verificationService.RunAsync(project.Model);
            if (!ReferenceEquals(ActiveProject, project))
                return;

            Verifications.Clear();
            foreach (var check in checks)
                Verifications.Add(check);
            OnPropertyChanged(nameof(HasVerifications));

            var comparison = _verificationService.CompareWithBaseline(project.Model);
            if (comparison is { HasRegressions: true })
            {
                var prefix = string.IsNullOrWhiteSpace(ChangesStatusMessage) ? "" : ChangesStatusMessage + " · ";
                ChangesStatusMessage = prefix + comparison.Format();
                ChangesStatusIsError = true;
            }

            var paths = changedPaths?.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var findings = await Task.Run(() => paths is { Count: > 0 }
                ? _securityScanner.ScanFiles(project.Model, paths)
                : _securityScanner.Scan(project.Model));
            if (!ReferenceEquals(ActiveProject, project))
                return;

            SecurityFindings.Clear();
            foreach (var finding in findings)
                SecurityFindings.Add(finding);
            HasSecurityScan = true;
            OnPropertyChanged(nameof(SecurityFindingsSummary));
            OnPropertyChanged(nameof(HasSecurityFindings));
            OnPropertyChanged(nameof(SecurityEmptyText));
        }
        catch
        {
            // Las comprobaciones posteriores no deben interrumpir la aplicación de cambios.
        }
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendMessageAsync()
    {
        if (IsBusy)
            return;

        await SendMessageTextAsync(ComposerText.Trim(), clearComposer: true);
    }

    private async Task<string?> SendMessageTextAsync(string text, bool clearComposer, AgentModeKind? modeOverride = null, string extraSystemPrompt = "")
    {
        if (IsBusy)
            return null;

        var project = ActiveProject;
        var session = ActiveSession;

        if (project is null || session is null || text.Length == 0)
            return null;

        var mode = modeOverride ?? _selectedMode?.Kind ?? session.Mode;
        var attachments = Attachments.Select(a => a.DisplayText).ToList();

        IsBusy = true;
        IsAttachMenuOpen = false;
        if (clearComposer)
            ComposerText = "";
        _responseCts?.Dispose();
        _responseCts = new CancellationTokenSource();
        var cancellationToken = _responseCts.Token;

        var userMessage = _workspace.AppendMessage(project.Id, session.Id, ChatMessageRole.User, text);
        session.Messages.Add(ChatMessageViewModel.FromModel(userMessage, AgentName));
        session.Refresh();
        project.NotifySessionsChanged();
        OnPropertyChanged(nameof(ActiveSessionTitle));
        NotifyChatChanged();

        var assistantMessage = new ChatMessageViewModel(ChatMessageRole.Assistant, "Pensando…", DateTimeOffset.Now, AgentName)
        {
            IsStreaming = true
        };
        session.Messages.Add(assistantMessage);
        NotifyChatChanged();

        SessionCheckpoint? checkpoint = null;
        IReadOnlyList<EmilyChatMessage> history;
        try
        {
            checkpoint = _workspace.GetSessionCheckpoint(project.Id, session.Id);
            // Contexto activo = últimos mensajes del journal posteriores al checkpoint (con presupuesto).
            history = _workspace.LoadContextMessages(project.Id, session.Id)
                .Where(m => !string.IsNullOrWhiteSpace(m.Text))
                .ToList();
        }
        catch
        {
            history = session.Messages
                .Where(m => !ReferenceEquals(m, assistantMessage) && !m.IsError && !string.IsNullOrWhiteSpace(m.Text))
                .Select(m => new EmilyChatMessage
                {
                    Role = m.Role,
                    Text = m.Text,
                    CreatedAt = m.CreatedAt
                })
                .ToList();
        }

        var promptContext = new PromptContext(
            mode,
            project.Name,
            project.Path,
            project.StackSummary,
            project.Info.Branch,
            attachments,
            checkpoint?.Summary ?? "",
            TryBuildProjectMap(project.Path),
            BuildSessionChangesSummary(project.Id, session.Id),
            AgentName,
            _settings.AgentDescription,
            _settings.AgentInstructions,
            BuildPublishedSecurityReportContext(project.Id),
            extraSystemPrompt,
            BuildProjectMemoryContext(project.Id),
            mode == AgentModeKind.Refactor ? TryBuildProjectMetrics(project.Path) : "",
            FormatRefactorBaseline(_verificationService.GetBaseline(project.Model)));

        var tools = new List<AITool>();
        tools.AddRange(_projectToolService.CreateTools(project.Model, session.Id));
        tools.AddRange(_mcpService.GetTools());

        var request = new AgentRequest
        {
            SystemPrompt = _promptBuilder.BuildSystemPrompt(promptContext),
            History = history,
            Tools = tools
        };

        var builder = new StringBuilder();
        var toolCallsById = new Dictionary<string, ToolCallViewModel>(StringComparer.Ordinal);
        var toolExchanges = new List<ToolExchange>();
        var exchangeById = new Dictionary<string, ToolExchange>(StringComparer.Ordinal);
        var toolExecuted = false;

        try
        {
            await foreach (var evt in _agentService.StreamReplyAsync(request, cancellationToken))
            {
                switch (evt)
                {
                    case AgentTextDelta delta:
                        if (string.IsNullOrEmpty(delta.Text))
                            break;

                        if (builder.Length == 0)
                            assistantMessage.Text = "";

                        builder.Append(delta.Text);
                        assistantMessage.Text = builder.ToString();
                        ChatUpdated?.Invoke(this, EventArgs.Empty);
                        break;

                    case AgentUsage usage:
                        RecordTokenUsage(usage);
                        break;

                    case AgentToolCall toolCall:
                        toolExecuted = true;
                        if (assistantMessage.Text == "Pensando…" || builder.Length == 0)
                            assistantMessage.Text = "";

                        var callVm = assistantMessage.AddToolCall(toolCall.CallId, toolCall.Name, toolCall.ArgumentsJson);
                        toolCallsById[toolCall.CallId] = callVm;
                        var exchange = new ToolExchange
                        {
                            CallId = toolCall.CallId,
                            Name = toolCall.Name,
                            Arguments = toolCall.ArgumentsJson
                        };
                        exchangeById[toolCall.CallId] = exchange;
                        toolExchanges.Add(exchange);
                        ChatUpdated?.Invoke(this, EventArgs.Empty);
                        break;

                    case AgentToolResult toolResult:
                        toolExecuted = true;
                        ToolCallViewModel? targetCall = null;
                        if (!string.IsNullOrEmpty(toolResult.CallId) &&
                            toolCallsById.TryGetValue(toolResult.CallId, out var byId))
                        {
                            targetCall = byId;
                        }
                        else
                        {
                            targetCall = assistantMessage.ToolCalls.LastOrDefault(t =>
                                t.IsRunning && (string.IsNullOrEmpty(toolResult.Name) || t.Name == toolResult.Name));
                        }

                        if (targetCall is null)
                        {
                            targetCall = assistantMessage.AddToolCall(
                                toolResult.CallId,
                                string.IsNullOrEmpty(toolResult.Name) ? "herramienta" : toolResult.Name,
                                "{}");
                        }

                        targetCall.Complete(toolResult.Result, toolResult.IsError);

                        if (!string.IsNullOrEmpty(toolResult.CallId) &&
                            exchangeById.TryGetValue(toolResult.CallId, out var matchedExchange))
                        {
                            matchedExchange.Result = toolResult.Result;
                            matchedExchange.IsError = toolResult.IsError;
                        }
                        else
                        {
                            var pendingExchange = toolExchanges.LastOrDefault(e =>
                                string.IsNullOrEmpty(e.Result) &&
                                (string.IsNullOrEmpty(toolResult.Name) || e.Name == toolResult.Name));
                            if (pendingExchange is not null)
                            {
                                pendingExchange.Result = toolResult.Result;
                                pendingExchange.IsError = toolResult.IsError;
                            }
                            else
                            {
                                toolExchanges.Add(new ToolExchange
                                {
                                    CallId = toolResult.CallId,
                                    Name = toolResult.Name,
                                    Result = toolResult.Result,
                                    IsError = toolResult.IsError
                                });
                            }
                        }

                        assistantMessage.NotifyToolCallStatusChanged();
                        RefreshAfterToolResult(project, toolResult.Name);
                        ChatUpdated?.Invoke(this, EventArgs.Empty);
                        break;
                }
            }

            var finalText = builder.ToString().Trim();
            if (finalText.Length == 0)
            {
                if (toolExecuted)
                {
                    finalText = "He ejecutado las herramientas solicitadas. Revisa el detalle de las llamadas y el panel de inspección.";
                    assistantMessage.Text = finalText;
                    _workspace.AppendMessage(project.Id, session.Id, ChatMessageRole.Assistant, finalText, toolExchanges);
                    session.Refresh();
                    project.NotifySessionsChanged();
                }
                else
                {
                    assistantMessage.IsError = true;
                    assistantMessage.Text =
                        "El proveedor no devolvió contenido. Revisa la URL base, el modelo y la API key en Ajustes (⚙).";
                }
            }
            else
            {
                assistantMessage.Text = finalText;
                _workspace.AppendMessage(project.Id, session.Id, ChatMessageRole.Assistant, finalText, toolExchanges);
                session.Refresh();
                project.NotifySessionsChanged();
            }
        }
        catch (OperationCanceledException)
        {
            // El usuario detuvo la respuesta: se conserva el texto parcial recibido.
            var partialText = builder.ToString().Trim();
            if (partialText.Length > 0)
            {
                assistantMessage.Text = partialText;
                _workspace.AppendMessage(project.Id, session.Id, ChatMessageRole.Assistant, partialText, toolExchanges);
                session.Refresh();
                project.NotifySessionsChanged();
            }
            else
            {
                assistantMessage.Text = "Respuesta detenida.";
            }
        }
        catch (Exception ex)
        {
            assistantMessage.IsError = true;
            assistantMessage.Text = $"No se pudo obtener respuesta: {ex.Message}";
            return ex.Message;
        }
        finally
        {
            assistantMessage.IsStreaming = false;
            _responseCts?.Dispose();
            _responseCts = null;
            IsBusy = false;
            NotifyChatChanged();
        }

        return null;
    }

    [RelayCommand]
    private void StopResponse()
    {
        // Libera una aprobación de herramienta pendiente (se rechaza) y cancela el stream.
        CompleteToolApproval(false);
        _responseCts?.Cancel();
    }

    /// <summary>Fuerza el checkpoint de la sesión activa (cierre de la app o cambio de proyecto).</summary>
    public void FlushActiveSession()
    {
        if (ActiveProject is null || ActiveSession is null)
            return;

        _workspace.FlushSession(ActiveProject.Id, ActiveSession.Id);
    }

    private void RefreshAfterToolResult(ProjectViewModel project, string toolName)
    {
        if (!ReferenceEquals(ActiveProject, project))
            return;

        try
        {
            if (string.IsNullOrEmpty(toolName) || toolName is
                "proponer_cambio" or "proponer_cambios" or "editar_archivo" or "borrar_archivo" or "mover_archivo")
            {
                ReloadProposals(project);
            }

            if (toolName == "ejecutar_verificacion")
                LoadVerifications(project);

            if (toolName is "analizar_seguridad" or "publicar_dashboard_seguridad")
                LoadSecurity(project);
        }
        catch
        {
            // El panel de inspección no debe interrumpir el streaming.
        }
    }

    private static string TryBuildProjectMap(string projectPath)
    {
        try
        {
            return ProjectMap.Build(projectPath);
        }
        catch
        {
            return "";
        }
    }

    private static string TryBuildProjectMetrics(string projectPath)
    {
        try
        {
            return ProjectMetrics.Build(projectPath);
        }
        catch
        {
            return "";
        }
    }

    private string BuildProjectMemoryContext(string projectId)
    {
        try
        {
            return FormatProjectMemory(_workspace.LoadProjectMemory(projectId));
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Resumen de los cambios propios de la sesión para incluirlo en el prompt.</summary>
    private string BuildSessionChangesSummary(string projectId, string sessionId)
    {
        try
        {
            var proposals = _changeProposals.GetProposals(projectId, sessionId)
                .Where(p => string.Equals(p.SessionId, sessionId, StringComparison.Ordinal))
                .OrderByDescending(p => p.CreatedAt)
                .Take(25)
                .ToList();

            if (proposals.Count == 0)
                return "";

            var sb = new StringBuilder();
            foreach (var proposal in proposals)
            {
                var status = proposal.Status switch
                {
                    ChangeProposalStatus.Pending => "pendiente",
                    ChangeProposalStatus.Applied => "aplicado",
                    ChangeProposalStatus.Discarded => "descartado",
                    ChangeProposalStatus.Reverted => "revertido",
                    _ => proposal.Status.ToString()
                };
                var kind = proposal.IsDeletion ? "borrado" : proposal.ExistedBefore ? "modificado" : "nuevo";
                sb.Append("- [").Append(status).Append("] ").Append(kind).Append(": ")
                  .Append(proposal.FilePath)
                  .Append($" (+{proposal.AddedLines} −{proposal.RemovedLines})");
                if (!string.IsNullOrWhiteSpace(proposal.Note))
                    sb.Append(" — ").Append(proposal.Note.Trim());
                sb.AppendLine();
            }

            var files = proposals
                .Select(p => p.FilePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            sb.Append("Archivos tocados en esta sesión: ").Append(string.Join(", ", files));
            return sb.ToString().Trim();
        }
        catch
        {
            return "";
        }
    }

    private void ToggleSettings()
    {
        if (IsSettingsOpen)
        {
            CloseSettings();
            return;
        }

        OpenSettings();
    }

    private void OpenSettings()
    {
        _editingModels = _settings.Models.Select(m => m.Clone()).ToList();
        if (_editingModels.Count == 0)
        {
            _editingModels.Add(new ModelProfile
            {
                Id = "default",
                BaseUrl = _settings.BaseUrl,
                Model = _settings.Model,
                ApiKey = _settings.ApiKey
            });
        }
        _editingActiveModelId = _settings.ActiveModelId;
        if (_editingModels.All(m => m.Id != _editingActiveModelId))
            _editingActiveModelId = _editingModels[0].Id;
        IsModelEditorOpen = false;
        ModelEditError = "";
        _editingModelId = null;
        RefreshModelProfiles();
        SettingsAgentName = AgentName;
        SettingsAgentDescription = string.IsNullOrWhiteSpace(_settings.AgentDescription)
            ? AppSettings.DefaultAgentDescription
            : _settings.AgentDescription;
        SettingsAgentInstructions = _settings.AgentInstructions;
        SettingsTokenBudget = _settings.TokenBudgetPerSession.ToString();
        SettingsStatusMessage = "";
        SettingsTestMessage = "";
        IsSettingsOpen = true;
    }

    private void CloseSettings()
    {
        IsSettingsOpen = false;
        SettingsStatusMessage = "";
        SettingsTestMessage = "";
    }

    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private async Task TestConnectionAsync()
    {
        IsTestingConnection = true;
        SettingsStatusMessage = "";
        SettingsTestMessage = "";
        try
        {
            var baseUrl = IsModelEditorOpen ? ModelEditBaseUrl.Trim() : "";
            var model = IsModelEditorOpen ? ModelEditModel.Trim() : "";
            var apiKey = IsModelEditorOpen ? ModelEditApiKey.Trim() : "";

            if (!IsModelEditorOpen)
            {
                var active = _editingModels.FirstOrDefault(m => m.Id == _editingActiveModelId)
                             ?? _editingModels.FirstOrDefault();
                if (active is null)
                {
                    SettingsStatusMessage = "No hay ningún modelo configurado para probar.";
                    return;
                }
                baseUrl = active.BaseUrl;
                model = active.Model;
                apiKey = active.ApiKey;
            }

            await _agentService.TestConnectionAsync(new AppSettings
            {
                BaseUrl = baseUrl,
                Model = model,
                ApiKey = apiKey
            });
            SettingsTestMessage = "Conexión correcta: la URL, la API key y el modelo funcionan.";
        }
        catch (Exception ex)
        {
            SettingsStatusMessage = $"Prueba fallida: {ex.Message}";
        }
        finally
        {
            IsTestingConnection = false;
        }
    }

    private bool CanTestConnection() => !IsTestingConnection;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestConnectionCommand))]
    private bool _isTestingConnection;

    [ObservableProperty]
    private string _settingsTestMessage = "";

    public bool HasSettingsTestMessage => !string.IsNullOrWhiteSpace(SettingsTestMessage);

    partial void OnSettingsTestMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasSettingsTestMessage));
    }

    private void RefreshModelProfiles()
    {
        ModelProfiles.Clear();
        foreach (var model in _editingModels)
        {
            ModelProfiles.Add(new ModelProfileViewModel(
                model,
                model.Id == _editingActiveModelId,
                UseModel,
                EditModel,
                DeleteModel));
        }
        OnPropertyChanged(nameof(HasModelProfiles));
    }

    [RelayCommand]
    private void NewModel()
    {
        _editingModelId = null;
        ModelEditorTitle = "Nuevo modelo";
        ModelEditLabel = "";
        ModelEditBaseUrl = AppSettings.DefaultBaseUrl;
        ModelEditModel = "";
        ModelEditApiKey = "";
        ModelEditError = "";
        IsModelEditorOpen = true;
    }

    [RelayCommand]
    private void EditModel(string? id)
    {
        var model = _editingModels.FirstOrDefault(m => m.Id == id);
        if (model is null)
            return;
        _editingModelId = model.Id;
        ModelEditorTitle = "Editar modelo";
        ModelEditLabel = model.Label;
        ModelEditBaseUrl = model.BaseUrl;
        ModelEditModel = model.Model;
        ModelEditApiKey = model.ApiKey;
        ModelEditError = "";
        IsModelEditorOpen = true;
    }

    private void UseModel(string id)
    {
        if (_editingModels.All(m => m.Id != id))
            return;
        _editingActiveModelId = id;
        RefreshModelProfiles();
    }

    private void DeleteModel(string id)
    {
        if (_editingModels.Count <= 1)
        {
            SettingsStatusMessage = "Debe haber al menos un modelo guardado.";
            return;
        }

        var model = _editingModels.FirstOrDefault(m => m.Id == id);
        if (model is null)
            return;
        _editingModels.Remove(model);
        if (_editingActiveModelId == id)
            _editingActiveModelId = _editingModels[0].Id;
        if (_editingModelId == id)
        {
            IsModelEditorOpen = false;
            _editingModelId = null;
            ModelEditError = "";
        }
        SettingsStatusMessage = "";
        RefreshModelProfiles();
    }

    [RelayCommand]
    private void CancelModelEdit()
    {
        IsModelEditorOpen = false;
        _editingModelId = null;
        ModelEditError = "";
    }

    [RelayCommand]
    private void SaveModel()
    {
        var label = ModelEditLabel.Trim();
        var baseUrl = ModelEditBaseUrl.Trim();
        var modelName = ModelEditModel.Trim();
        var apiKey = ModelEditApiKey.Trim();

        if (label.Length == 0)
        {
            ModelEditError = "Indica una etiqueta para identificar el modelo.";
            return;
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ModelEditError = "La URL base debe ser una URL http:// o https:// válida.";
            return;
        }

        if (modelName.Length == 0)
        {
            ModelEditError = "Indica el nombre del modelo.";
            return;
        }

        if (apiKey.Length == 0 && !IsLocalEndpoint(uri))
        {
            ModelEditError = "Indica la API Key. Solo puede quedar vacía con un proveedor local (localhost / 127.0.0.1).";
            return;
        }

        if (_editingModelId is not null)
        {
            var existing = _editingModels.FirstOrDefault(m => m.Id == _editingModelId);
            if (existing is not null)
            {
                existing.Label = label;
                existing.BaseUrl = baseUrl;
                existing.Model = modelName;
                existing.ApiKey = apiKey;
            }
        }
        else
        {
            var created = new ModelProfile
            {
                Id = Guid.NewGuid().ToString("N"),
                Label = label,
                BaseUrl = baseUrl,
                Model = modelName,
                ApiKey = apiKey
            };
            _editingModels.Add(created);
            if (string.IsNullOrWhiteSpace(_editingActiveModelId))
                _editingActiveModelId = created.Id;
        }

        IsModelEditorOpen = false;
        _editingModelId = null;
        ModelEditError = "";
        SettingsStatusMessage = "";
        RefreshModelProfiles();
    }

    private static bool IsLocalEndpoint(Uri endpoint)
    {
        var host = endpoint.Host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host == "127.0.0.1"
            || host == "::1"
            || host.Equals("0.0.0.0", StringComparison.OrdinalIgnoreCase);
    }

    private void SaveSettings()
    {
        if (IsModelEditorOpen)
        {
            SettingsStatusMessage = "Guarda o cancela el modelo en edición antes de guardar los ajustes.";
            return;
        }

        if (_editingModels.Count == 0)
        {
            SettingsStatusMessage = "Añade al menos un modelo.";
            return;
        }

        if (_editingModels.All(m => m.Id != _editingActiveModelId))
            _editingActiveModelId = _editingModels[0].Id;
        var active = _editingModels.First(m => m.Id == _editingActiveModelId);

        var budget = AppSettings.DefaultTokenBudgetPerSession;
        var budgetText = SettingsTokenBudget.Trim().Replace(",", "").Replace(".", "").Replace(" ", "");
        if (budgetText.Length > 0 && (!int.TryParse(budgetText, out budget) || budget < 1000))
        {
            SettingsStatusMessage = "El presupuesto de tokens por sesión debe ser un número entero mayor o igual que 1000.";
            return;
        }
        if (budgetText.Length == 0)
            budget = AppSettings.DefaultTokenBudgetPerSession;

        var settings = new AppSettings
        {
            BaseUrl = active.BaseUrl,
            Model = active.Model,
            ApiKey = active.ApiKey,
            ActiveModelId = _editingActiveModelId,
            Models = _editingModels.Select(m => m.Clone()).ToList(),
            AgentName = SettingsAgentName.Trim(),
            AgentDescription = SettingsAgentDescription.Trim(),
            AgentInstructions = SettingsAgentInstructions.Trim(),
            TokenBudgetPerSession = budget
        };

        try
        {
            _settingsService.Save(settings);
        }
        catch (Exception ex)
        {
            SettingsStatusMessage = $"No se pudo guardar: {ex.Message}";
            return;
        }

        _settings = settings;
        UpdateTokenUsage();
        SettingsStatusMessage = "";
        IsSettingsOpen = false;
        OnPropertyChanged(nameof(ModelName));
        OnPropertyChanged(nameof(ModelTooltip));
        OnPropertyChanged(nameof(AgentName));
        OnPropertyChanged(nameof(AgentInitial));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ComposerHint));
    }

    private void OnActiveSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionViewModel.ModeLabel) or nameof(SessionViewModel.Title))
        {
            OnPropertyChanged(nameof(ActiveSessionTitle));
            OnPropertyChanged(nameof(ActiveSessionModeLabel));
        }
    }
}
