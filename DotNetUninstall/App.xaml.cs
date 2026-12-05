using Uno.Resizetizer;
using DotNetUninstall.Core.Accounts;
using DotNetUninstall.Core.Interaction;
using DotNetUninstall.Core.Providers;
using DotNetUninstall.Dotnetup;
using DotNetUninstall.Infrastructure;
using DotNetUninstall.Presentation.Services;
using DotNetUninstall.Tooling;
#if DEBUG
using System.Diagnostics;
using LeXtudio.DevFlow.Agent.Uno;
using Microsoft.Maui.DevFlow.Agent.Core;
#endif

namespace DotNetUninstall;

public partial class App : Application
{
    /// <summary>
    /// Initializes the singleton application object. This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        this.InitializeComponent();
    }

    protected Window? MainWindow { get; private set; }
    protected IHost? Host { get; private set; }

    public static Window? CurrentMainWindow => (Current as App)?.MainWindow;

    protected async override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var builder = this.CreateBuilder(args)
            // Add navigation support for toolkit controls such as TabBar and NavigationView
            .UseToolkitNavigation()
            .Configure(host => host
#if DEBUG
                // Switch to Development environment when running in DEBUG
                .UseEnvironment(Environments.Development)
#endif
                .UseLogging(configure: (context, logBuilder) =>
                {
                    // Configure log levels for different categories of logging
                    logBuilder
                        .SetMinimumLevel(
                            context.HostingEnvironment.IsDevelopment() ?
                                LogLevel.Information :
                                LogLevel.Warning)

                        // Default filters for core Uno Platform namespaces
                        .CoreLogLevel(LogLevel.Warning);

                    // Uno Platform namespace filter groups
                    // Uncomment individual methods to see more detailed logging
                    //// Generic Xaml events
                    //logBuilder.XamlLogLevel(LogLevel.Debug);
                    //// Layout specific messages
                    //logBuilder.XamlLayoutLogLevel(LogLevel.Debug);
                    //// Storage messages
                    //logBuilder.StorageLogLevel(LogLevel.Debug);
                    //// Binding related messages
                    //logBuilder.XamlBindingLogLevel(LogLevel.Debug);
                    //// Binder memory references tracking
                    //logBuilder.BinderMemoryReferenceLogLevel(LogLevel.Debug);
                    // DevServer and HotReload related
                    logBuilder.HotReloadCoreLogLevel(LogLevel.Information);
                    //// Debug JS interop
                    //logBuilder.WebAssemblyLogLevel(LogLevel.Debug);

                }, enableUnoLogging: false)
                //.UseSerilog(consoleLoggingEnabled: true, fileLoggingEnabled: true)
                .UseConfiguration(configure: configBuilder =>
                    configBuilder
                        .EmbeddedSource<App>()
                        .Section<AppConfig>()
                )
                // Enable localization (see appsettings.json for supported languages)
                .UseLocalization()
                .ConfigureServices((context, services) =>
                {
                    // Confirmation prompts are resolved from the visual tree at call time, so a
                    // singleton is enough and keeps the prompt gate shared across view models.
                    services.AddSingleton<IUserConfirmation, DialogUserConfirmation>();

                    // Installation sources. The system/legacy source is the only writer today;
                    // user-scoped toolchain managers are added here as additional sources.
                    services.AddSingleton<IInstallationSource, LegacyInstallerSource>();

                    services.AddSingleton<ICliRunner, CliRunner>();

                    // Whose installations are we looking at? Under sudo, HOME belongs to root and a
                    // user-scoped toolchain manager would be invisible; redirect to the invoking user.
                    // SUDO_USER is absent when LaunchServices started the process, so the owner of the
                    // graphical session is the fallback.
                    var elevatedAccount = ResolveElevatedAccount();
                    var userContext = ElevatedUserContext.Resolve(
                        isElevated: elevatedAccount.IsElevated,
                        candidates:
                        [
                            new AccountCandidate(elevatedAccount.Source, elevatedAccount.UserName),
                            new AccountCandidate(ElevatedUserContext.SudoUserVariable,
                                Environment.GetEnvironmentVariable(ElevatedUserContext.SudoUserVariable)),
                            new AccountCandidate("the graphical session", ConsoleSession.CurrentUser()),
                        ],
                        currentHomeDirectory: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        resolveHomeDirectory: HomeDirectoryLookup.Resolve);

                    System.Diagnostics.Debug.WriteLine($"[DotUninstall] account context: {userContext}");

                    services.AddSingleton<IInstallationSource>(provider => new DotnetupSource(
                        new DotnetupExecutableLocator(homeDirectory: userContext.EffectiveHomeDirectory),
                        provider.GetRequiredService<ICliRunner>(),
                        // A neutral working directory: never let the tool infer configuration from
                        // wherever the app happened to be launched.
                        userContext.EffectiveHomeDirectory,
                        userContext.ChildEnvironment,
                        userContext.Describe()));

                    services.AddSingleton<InventoryService>();
                })
                .UseNavigation(RegisterRoutes)
            );
        MainWindow = builder.Window;

#if DEBUG
        MainWindow.UseStudio();
#endif
        MainWindow.SetWindowIcon();

        Host = await builder.NavigateAsync<Shell>();

#if DEBUG
        StartDevFlowAgent();
#endif
    }

#if DEBUG
    /// <summary>DevFlow listens here in debug builds. Deliberately not the agent default (9223).</summary>
    private const int DefaultDevFlowPort = 9224;

    /// <summary>
    /// Debug-only override that makes the app behave as if it had been started by another account with
    /// elevated privileges. Exercising that path otherwise requires <c>sudo</c>, which makes it easy to
    /// leave broken.
    /// </summary>
    /// <remarks>
    /// Set it to an account name to simulate elevation by that account, or to <c>auto</c> to simulate
    /// elevation with no account known — the case that occurs when LaunchServices starts the process
    /// and <c>SUDO_USER</c> is not carried over.
    /// </remarks>
    private const string ElevatedAccountOverrideVariable = "DOTUNINSTALL_ELEVATED_ACCOUNT";

    /// <summary>Value of the override that simulates elevation without a known invoking account.</summary>
    private const string ElevatedAccountAuto = "auto";
#endif

    /// <summary>Which account the app believes started it, and whether it is elevated.</summary>
    private readonly record struct ElevatedAccount(bool IsElevated, string Source, string? UserName);

    /// <summary>
    /// Determines whether the app is elevated and, if so, which account invoked it.
    /// </summary>
    private static ElevatedAccount ResolveElevatedAccount()
    {
#if DEBUG
        var overrideAccount = Environment.GetEnvironmentVariable(ElevatedAccountOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overrideAccount))
        {
            var trimmed = overrideAccount.Trim();
            return string.Equals(trimmed, ElevatedAccountAuto, StringComparison.OrdinalIgnoreCase)
                ? new ElevatedAccount(true, ElevatedAccountOverrideVariable, null)
                : new ElevatedAccount(true, ElevatedAccountOverrideVariable, trimmed);
        }
#endif

        var isElevated = !OperatingSystem.IsWindows() && Mono.Unix.Native.Syscall.geteuid() == 0;
        return new ElevatedAccount(
            isElevated,
            ElevatedUserContext.SudoUserVariable,
            Environment.GetEnvironmentVariable(ElevatedUserContext.SudoUserVariable));
    }

#if DEBUG
    /// <summary>
    /// Starts the DevFlow UI automation agent for debug builds so the running window can be
    /// inspected and driven over a local HTTP endpoint (default port 9223).
    /// </summary>
    /// <remarks>
    /// Opt out with the <c>DEVFLOW_DISABLE=1</c> environment variable, and override the port with
    /// <c>DEVFLOW_AGENT_PORT</c>. Failures are swallowed: a diagnostic helper must never be able to
    /// prevent the app from starting.
    /// </remarks>
    private void StartDevFlowAgent()
    {
        if (Environment.GetEnvironmentVariable("DEVFLOW_DISABLE") == "1")
        {
            return;
        }

        try
        {
            // Port 9224 rather than the agent default 9223: several Uno apps on this machine have
            // DevFlow enabled at once, and the first one to start would otherwise win the port.
            var options = new AgentOptions
            {
                Port = DefaultDevFlowPort,

                // The mutation lease coordinates several drivers fighting over one app through a
                // separate broker process. This is a single-developer desktop app, so requiring it
                // would only make local automation fail with "take control first".
                RequireMutationLease = false,
            };

            var configuredPort = Environment.GetEnvironmentVariable("DEVFLOW_AGENT_PORT");
            if (int.TryParse(configuredPort, out var port) && port > 0)
            {
                options.Port = port;
            }

            var agent = new UnoAgentService(options);

            if (MainWindow is not null)
            {
                // The agent needs the live window to walk the visual tree and take screenshots.
                UnoAgentService.RegisterWindow(MainWindow);
            }

            agent.Start();

            Debug.WriteLine($"DevFlow agent listening on http://localhost:{options.Port}/api/v1/");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"DevFlow agent failed to start: {ex}");
        }
    }
#endif

    private static void RegisterRoutes(IViewRegistry views, IRouteRegistry routes)
    {
        views.Register(
            new ViewMap(ViewModel: typeof(ShellViewModel)),
            new ViewMap<MainPage, MainViewModel>()
        );

        routes.Register(
            new RouteMap("", View: views.FindByViewModel<ShellViewModel>(),
                Nested:
                [
                    new ("Main", View: views.FindByViewModel<MainViewModel>(), IsDefault:true)
                ]
            )
        );
    }
}
