using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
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
using Emily.ViewModels;
using Emily.Views;

namespace Emily;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Composición de dependencias: único punto donde se instancian servicios reales.
            IAppSettingsService settingsService = new JsonAppSettingsService();
            var baseDirectory = settingsService.BaseDirectory;

            ISessionStore sessionStore = new JsonSessionStore(baseDirectory);
            var projectRegistry = new JsonProjectRegistry(baseDirectory);
            var projectStateStore = new JsonProjectStateStore(baseDirectory);
            IWorkspaceService workspaceService = new WorkspaceService(sessionStore, projectRegistry, projectStateStore);

            IChangeProposalService changeService = new JsonChangeProposalService(baseDirectory);
            IVerificationService verificationService = new VerificationService(projectStateStore);
            ISecurityScanner securityScanner = new SecurityScanner(projectStateStore);
            IMcpService mcpService = new McpClientService(baseDirectory);
            IProjectToolService toolService = new ProjectToolFactory(changeService, verificationService, securityScanner);
            IFolderPickerService folderPickerService = new AvaloniaFolderPickerService();
            IPromptBuilder promptBuilder = new PromptBuilder();
            IAgentService agentService = new OpenAiCompatibleAgentService(settingsService);

            desktop.MainWindow = new MainWindow
            {
                DataContext = new MainViewModel(
                    workspaceService,
                    settingsService,
                    promptBuilder,
                    agentService,
                    changeService,
                    verificationService,
                    securityScanner,
                    mcpService,
                    toolService,
                    folderPickerService),
            };

            desktop.Exit += (_, _) =>
            {
                try
                {
                    mcpService.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
                }
                catch
                {
                    // El proceso ya está terminando; se ignora cualquier error de cierre.
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
