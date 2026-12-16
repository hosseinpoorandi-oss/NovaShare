using System.Windows;
using System.Windows.Controls;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Extensions.DependencyInjection;
using System.Windows.Input;
using Microsoft.Win32;
using NovaShare.App.ViewModels;

namespace NovaShare.App;

public partial class App : Application
{
    public IServiceProvider Services { get; private set; } = null!;
    private Mutex? _mutex;
    private TaskbarIcon? _tray;
    private MainWindow? _main;
    private bool _exiting, _forceClose, _loginOpen, _skipAutoLogin, _idleLock;
    private DateTime _lastInput = DateTime.UtcNow;
    private LoginWindow? _login;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _mutex = new Mutex(true, @"Local\NovaShare.SingleInstance", out var created);
        if (!created) { Shutdown(); return; }
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += (_, a) =>
        {
            try { Services.GetRequiredService<ActivityLog>().Log("Error", a.Exception.Message); } catch { }
            a.Handled = true;
        };

        var sc = new ServiceCollection();
        sc.AddSingleton(new Database(AppPaths.DbPath));
        sc.AddSingleton<UserRepository>(); sc.AddSingleton<DeviceRepository>(); sc.AddSingleton<FileRepository>();
        sc.AddSingleton<ActivityRepository>(); sc.AddSingleton<SettingsRepository>();
        sc.AddSingleton<SettingsService>(); sc.AddSingleton<SessionContext>(); sc.AddSingleton<ActivityLog>();
        sc.AddSingleton<AuthService>(); sc.AddSingleton<FileService>(); sc.AddSingleton<DeviceDirectory>();
        sc.AddSingleton<NetworkHost>(); sc.AddSingleton<TransportRegistry>();
        sc.AddSingleton(sp => new LocalDeviceProvider(sp.GetRequiredService<SettingsService>(), DeviceTypeDetector.Detect()));
        sc.AddSingleton<IDeviceDiscovery, LanDiscoveryService>();
        // Internet route (store-and-forward through the web server) - used only when a device is not visible on the LAN
        sc.AddSingleton<OnlineClient>();
        sc.AddSingleton<IDeviceDiscovery, OnlinePresence>();
        sc.AddSingleton<OnlineTransferTransport>();
        sc.AddSingleton<ITransferTransport>(sp => sp.GetRequiredService<OnlineTransferTransport>());
        // Version 1: LAN only. A future online transport is just one more registration here:
        //   sc.AddSingleton<ITransferTransport, OnlineTransferTransport>();
        sc.AddSingleton<LanTransferTransport>();
        sc.AddSingleton<ITransferTransport>(sp => sp.GetRequiredService<LanTransferTransport>());
        sc.AddSingleton<IRemoteAuthClient>(sp => sp.GetRequiredService<LanTransferTransport>());
        sc.AddSingleton<IAuthHost>(sp => sp.GetRequiredService<AuthService>());
        sc.AddSingleton<SignInService>();
        sc.AddSingleton<RememberedLoginStore>();
        sc.AddSingleton<NetworkStatus>();
        sc.AddSingleton<IConnectionTester>(sp => sp.GetRequiredService<LanTransferTransport>());
        sc.AddTransient<DiagnosticsViewModel>();
        sc.AddSingleton<RemoteDesktopService>();
        sc.AddTransient<RemoteDesktopViewModel>();
        sc.AddSingleton<TrustRepository>(); sc.AddSingleton<TrustService>();
        sc.AddSingleton<IIncomingGate>(sp => sp.GetRequiredService<TrustService>());
        sc.AddSingleton<OutboxRepository>(); sc.AddSingleton<MessageRepository>(); sc.AddSingleton<MessageService>(); sc.AddTransient<MessagesViewModel>();
        sc.AddSingleton<LocalizationService>(); sc.AddSingleton<ThemeService>(); sc.AddSingleton<StartupService>();
        sc.AddSingleton<IDialogService, DialogService>();
        sc.AddTransient<MainViewModel>(); sc.AddTransient<LoginViewModel>(); sc.AddTransient<DashboardViewModel>();
        sc.AddTransient<SystemsViewModel>(); sc.AddTransient<FilesViewModel>(); sc.AddTransient<UsersViewModel>();
        sc.AddTransient<ActivitiesViewModel>(); sc.AddTransient<SettingsViewModel>(); sc.AddTransient<DeveloperViewModel>();
        sc.AddTransient<SendFileViewModel>();
        Services = sc.BuildServiceProvider();

        Services.GetRequiredService<Database>().Initialize();
        var settings = Services.GetRequiredService<SettingsService>();
        var loc = Services.GetRequiredService<LocalizationService>();
        var theme = Services.GetRequiredService<ThemeService>();
        // Upgrade from the first release: a device that already has an administrator account is the administrator's PC.
        if (settings.Get("IsHost", "") == "" && Services.GetRequiredService<AuthService>().HasUsers) settings.IsHost = true;
        loc.Apply(settings.Language);
        theme.Apply(settings.Theme);
        theme.ApplyAccent(settings.Accent);
        // "Follow Windows": react when the user switches Windows between light and dark
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (theme.Mode == "System" && e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
                Dispatcher.InvokeAsync(() => theme.Apply("System"));
        };
        Services.GetRequiredService<StartupService>().Apply(settings.StartWithWindows);

        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is not Window w) return;
            w.FlowDirection = loc.FlowDirection;
            theme.StyleWindow(w);
        }));

        // question shown before a new device (or every file) is accepted
        Services.GetRequiredService<TrustService>().Prompt = (req, ct) => Dispatcher.InvokeAsync(() => AskApproval(req, ct, settings, loc)).Task;

        // sign out automatically after a period without any keyboard/mouse input
        InputManager.Current.PreProcessInput += (_, e) =>
        {
            if (e.StagingItem.Input is MouseEventArgs or KeyboardEventArgs) _lastInput = DateTime.UtcNow;
        };
        var idleTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        idleTimer.Tick += (_, _) => CheckIdle();
        idleTimer.Start();

        try { Directory.CreateDirectory(settings.StorageLocation); } catch { }
        Services.GetRequiredService<NetworkHost>().Start();
        var remoteDesktop = Services.GetRequiredService<RemoteDesktopService>();
        remoteDesktop.Start();
        ScreenBannerWindow? banner = null;
        remoteDesktop.ViewersChanged += viewers => Dispatcher.InvokeAsync(() =>
        {
            if (viewers.Count == 0) { banner?.Close(); banner = null; return; }
            var names = string.Join(", ", viewers.Select(v => v.Name).Distinct());
            if (banner == null) { banner = new ScreenBannerWindow(settings); banner.Show(); }
            banner.SetText(string.Format(loc.T("RD_BannerText"), names));
        });
        Services.GetRequiredService<FileService>().FileReceived += f => Dispatcher.InvokeAsync(() =>
        {
            if (settings.Notifications) _tray?.ShowBalloonTip(loc.T("Msg_Received"), $"{f.FileName} — {f.Sender}", BalloonIcon.Info);
        });

        Services.GetRequiredService<MessageService>().MessageReceived += m => Dispatcher.InvokeAsync(() =>
        {
            if (settings.Notifications) _tray?.ShowBalloonTip($"{loc.T("Msg_NewMessage")} — {m.PeerName}", m.Text.Length > 120 ? m.Text[..120] + "…" : m.Text, BalloonIcon.Info);
        });

        CreateTray(loc);
        loc.LanguageChanged += () => { if (_tray != null) _tray.ContextMenu = BuildMenu(loc); };
        if (!e.Args.Contains("--minimized")) ShowShell();
    }

    private void CreateTray(LocalizationService loc)
    {
        var stream = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico")).Stream;
        _tray = new TaskbarIcon { Icon = new System.Drawing.Icon(stream), ToolTipText = "NovaShare", ContextMenu = BuildMenu(loc) };
        _tray.TrayLeftMouseUp += (_, _) => ShowShell();
    }

    private ContextMenu BuildMenu(LocalizationService loc)
    {
        var menu = new ContextMenu { FlowDirection = loc.FlowDirection };
        var open = new MenuItem { Header = loc.T("Tray_Open"), FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => ShowShell();
        var exit = new MenuItem { Header = loc.T("Tray_Exit") };
        exit.Click += async (_, _) => await ExitAppAsync();
        menu.Items.Add(open); menu.Items.Add(new Separator()); menu.Items.Add(exit);
        return menu;
    }

    /// <summary>Tray click: show login if nobody is signed in, otherwise bring the main window forward.</summary>
    private void ShowShell()
    {
        var session = Services.GetRequiredService<SessionContext>();
        if (!session.IsAuthenticated)
        {
            if (_loginOpen) { _login?.Activate(); return; }
            _loginOpen = true;
            _login = new LoginWindow(Services.GetRequiredService<LoginViewModel>(), !_skipAutoLogin, !_idleLock);
            var ok = _login.ShowDialog();
            _loginOpen = false; _login = null;
            if (ok != true) return;
            _skipAutoLogin = false; _idleLock = false; _lastInput = DateTime.UtcNow;
        }
        if (_main == null)
        {
            var vm = Services.GetRequiredService<MainViewModel>();
            vm.LogoutRequested += () => OnLogout();
            _main = new MainWindow(vm, Services.GetRequiredService<SettingsService>());
            _main.Closing += (_, a) =>
            {
                if (_exiting || _forceClose) return;
                a.Cancel = true; _main.Hide(); // minimize to tray instead of quitting
            };
        }
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    private void OnLogout(bool idle = false)
    {
        bool wasVisible = _main?.IsVisible == true;
        Services.GetRequiredService<AuthService>().Logout();
        _forceClose = true; _main?.Close(); _forceClose = false; _main = null;
        _skipAutoLogin = true;  // after a sign-out, do not sign straight back in
        _idleLock = idle;       // after an idle sign-out the saved password is not filled in either
        if (!idle || wasVisible) ShowShell();
    }

    private void CheckIdle()
    {
        var minutes = Services.GetRequiredService<SettingsService>().IdleLogoutMinutes;
        if (minutes <= 0 || _loginOpen || !Services.GetRequiredService<SessionContext>().IsAuthenticated) return;
        // not while a transfer dialog, preview or question is open (a long upload needs no keyboard input)
        if (Windows.OfType<Window>().Any(w => w.IsVisible && w != _main && w is not LoginWindow)) return;
        if ((DateTime.UtcNow - _lastInput).TotalMinutes >= minutes) OnLogout(idle: true);
    }

    private ApprovalResult AskApproval(IncomingRequest req, CancellationToken ct, SettingsService settings, LocalizationService loc)
    {
        if (settings.Notifications) _tray?.ShowBalloonTip(loc.T("Appr_Title"), req.DeviceName, BalloonIcon.Info);
        var window = new NovaShare.App.Dialogs.ApprovalWindow(req);
        using var reg = ct.Register(() => window.Dispatcher.BeginInvoke(new Action(window.Close)));
        window.ShowDialog();
        return window.Result;
    }

    private async Task ExitAppAsync()
    {
        _exiting = true;
        try { Services.GetRequiredService<RemoteDesktopService>().Stop(); } catch { }
        try { Services.GetRequiredService<AuthService>().Logout(); } catch { }
        try { await Services.GetRequiredService<NetworkHost>().StopAsync(); } catch { }
        _tray?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e) { _tray?.Dispose(); base.OnExit(e); }
}
