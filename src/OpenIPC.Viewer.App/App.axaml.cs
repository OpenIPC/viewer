using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.App.ViewModels;
using OpenIPC.Viewer.App.Views;
using OpenIPC.Viewer.Core.Access;

namespace OpenIPC.Viewer.App;

public sealed class App : Application
{
    // Set by the platform host (Desktop's Program.Main or Android's MainActivity)
    // before Avalonia hits OnFrameworkInitializationCompleted. A static slot is
    // the only way to thread IoC across the parameterless ctor that
    // AvaloniaMainActivity<App> requires on Android.
    public static IServiceProvider? Services { get; set; }

    // Held so the "Sign out / switch user" handler can swap the window back to
    // the login gate after startup. Only set on the desktop lifetime.
    private IClassicDesktopStyleApplicationLifetime? _desktop;

    // Desktop tray icon (null on mobile and until the main window first opens).
    // MainWindow consults ExitRequested to tell a tray "Exit" from a close.
    public static TrayIconService? Tray { get; private set; }

    // How long the mobile splash overlay stays before fading. The Android boot
    // is fast, so without a minimum beat the splash would just flicker.
    private static readonly TimeSpan MobileSplashMinDuration = TimeSpan.FromSeconds(1.6);
    private static readonly TimeSpan MobileSplashFadeDuration = TimeSpan.FromMilliseconds(400);
    private static bool _menuSpaceHandlerRegistered;

    public override void Initialize()
    {
        // Merge the theme tokens + the chosen Light/Dark palette BEFORE loading
        // App.axaml — the styles (Sidebar/Buttons/…) resolve {StaticResource} at
        // load time, so the palette must already be present. The theme is read
        // straight from usersettings.json (DI isn't built yet at this point).
        Resources.MergedDictionaries.Add(MakeInclude("avares://OpenIPC.Viewer.App/Themes/Theme.axaml"));
        Resources.MergedDictionaries.Add(MakeInclude(UseLightTheme()
            ? "avares://OpenIPC.Viewer.App/Themes/Colors.Light.axaml"
            : "avares://OpenIPC.Viewer.App/Themes/Colors.axaml"));

        AvaloniaXamlLoader.Load(this);
    }

    private static ResourceInclude MakeInclude(string uri)
    {
        var u = new Uri(uri);
        return new ResourceInclude(u) { Source = u };
    }

    // Light only when the user explicitly chose it. "system"/"dark"/missing →
    // the dark palette (OS-follow for "system" is a follow-up — it needs a
    // platform theme probe that isn't available this early).
    private static bool UseLightTheme()
    {
        try
        {
            var path = Path.Combine(AppPaths.AppDataDir.FullName, "usersettings.json");
            if (!File.Exists(path))
                return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var prop in doc.RootElement.EnumerateObject())
                if (prop.NameEquals("Theme") || prop.Name.Equals("theme", StringComparison.OrdinalIgnoreCase))
                    return string.Equals(prop.Value.GetString(), "light", StringComparison.OrdinalIgnoreCase);
            return false;
        }
        catch
        {
            return false;
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // First, before any of the app's own work can start failing: a network fault on a
        // background continuation must end as a logged error, not as a killed process.
        CrashGuard.Install(Services);

        // Android TV maps the remote's OK button (DpadCenter) to Key.Space, while
        // Avalonia's menu interaction handler only activates MenuItems on Enter.
        // Forward Space as Enter on every MenuBase (MenuFlyoutPresenter, ContextMenu, Menu)
        // so D-pad OK triggers menu items and opens submenus across the whole app.
        if (!_menuSpaceHandlerRegistered)
        {
            _menuSpaceHandlerRegistered = true;
            InputElement.KeyDownEvent.AddClassHandler<MenuBase>(OnMenuKeyDown, RoutingStrategies.Bubble);
        }

        // A streq://pair link opened while the app runs (Android, macOS, iOS deliver it as an
        // activation). Desktop heads pass theirs in as an argument instead — see Program.Main.
        if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
        {
            activatable.Activated += (_, e) =>
            {
                if (e is ProtocolActivatedEventArgs { Kind: ActivationKind.OpenUri } uri)
                    PairingLinkInbox.Offer(uri.Uri.OriginalString);
            };
        }

        if (Services is not null)
        {
            // Appearance (Settings → Appearance): set the theme variant + custom
            // accent BEFORE any window is created, so the palette's StaticResource
            // lookups resolve to the chosen Light/Dark dictionary.
            var settings = Services.GetService<UserSettingsService>();
            if (settings is not null)
                ThemeService.Apply(this, settings.Current.Theme, settings.Current.AccentColor);

            // Load bundled OpenIPC artwork matching the chosen Light/Dark theme
            // BEFORE any window is created so window/tray icons pick it up.
            Services.GetService<BrandingService>()?.Initialize(this);

            // Settings → Appearance: the animated splash is our own feature (not
            // the OS launch screen), so the user can turn it off entirely.
            var showSplash = settings?.Current.ShowSplash ?? true;

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                _desktop = desktop;
                // Sign out / switch user (access-config): re-show the login gate.
                WeakReferenceMessenger.Default.Register<SignOutRequestedMessage>(
                    this, (r, _) => ((App)r).HandleSignOut());

                StartDesktop(desktop, showSplash);
            }
            else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            {
                StartSingleView(singleView, showSplash);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    // Desktop shows a splash that runs migrations + event ingestion with visible
    // progress, then swaps in the main window (or the access-config login gate).
    // With the splash disabled the same init runs window-less and the shell opens
    // straight away when it finishes — but a failure still needs the retry/exit
    // UI, so the StartupWindow is created lazily in that case instead of being
    // lost. (Android runs that bootstrap in MainApplication and uses the
    // single-view path below.)
    private void StartDesktop(IClassicDesktopStyleApplicationLifetime desktop, bool showSplash)
    {
        var startup = Services!.GetRequiredService<StartupViewModel>();

        if (showSplash)
        {
            var splash = new StartupWindow { DataContext = startup };
            ApplyWindowBranding(splash);

            // Once init (migrations) finishes, either go straight to the main
            // window or gate first behind the access.ovac sign-in.
            startup.Completed += () => ShowShellOrLogin(desktop, splash);

            desktop.MainWindow = splash;
            // Start init only once the splash is actually on screen.
            splash.Opened += (_, _) => _ = startup.RunAsync();
            return;
        }

        StartupWindow? errorWindow = null;
        startup.Completed += () => ShowShellOrLogin(desktop, errorWindow);
        startup.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(StartupViewModel.HasError) ||
                !startup.HasError || errorWindow is not null)
                return;
            errorWindow = new StartupWindow { DataContext = startup };
            ApplyWindowBranding(errorWindow);
            desktop.MainWindow = errorWindow;
            errorWindow.Show();
        };
        _ = startup.RunAsync();
    }

    // Best-effort: some Linux desktops have no tray support, and a missing tray
    // must never take the app down with it.
    private static void ShowTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (Tray is not null)
            return;
        try
        {
            Tray = new TrayIconService(desktop, Services!);
            Tray.Show();
            desktop.Exit += (_, _) =>
            {
                Tray?.Dispose();
                Tray = null;
            };
        }
        catch (Exception ex)
        {
            Services!.GetService<ILoggerFactory>()?.CreateLogger(nameof(App))
                .LogWarning(ex, "Tray icon unavailable on this platform");
            Tray = null;
        }
    }

    // Android/iOS: migrations already ran in the platform host, so the splash is
    // a purely visual overlay — MainView initializes underneath, and after a
    // minimum beat the overlay fades out and leaves the tree.
    private static void StartSingleView(ISingleViewApplicationLifetime singleView, bool showSplash)
    {
        var vm = Services!.GetRequiredService<MainWindowViewModel>();
        var main = new MainView { DataContext = vm };

        if (!showSplash)
        {
            singleView.MainView = main;
            return;
        }

        var splash = new MobileSplashView();
        var host = new Panel();
        host.Children.Add(main);
        host.Children.Add(splash);
        singleView.MainView = host;

        // Count the minimum beat from the splash's first layout pass, not from
        // here — Avalonia's first Android frame lands well after lifetime setup,
        // and a timer started now can remove the splash before it's ever drawn.
        splash.Loaded += (_, _) => DispatcherTimer.RunOnce(() =>
        {
            splash.Opacity = 0; // MobileSplashView carries the Opacity transition
            DispatcherTimer.RunOnce(() => host.Children.Remove(splash), MobileSplashFadeDuration);
        }, MobileSplashMinDuration);
    }

    // Access-config (interim RBAC) gate. With no access.ovac the run stays
    // unrestricted and the main window opens immediately — every existing single
    // -operator install is unaffected. When the file is present we mark the
    // session governed and show the sign-in window; only after a successful
    // login does the shell open, scoped to the user's cameras. toClose is the
    // splash window, or null when the splash is disabled (window-less init).
    private void ShowShellOrLogin(IClassicDesktopStyleApplicationLifetime desktop, Window? toClose)
    {
        var access = Services!.GetService<IAccessConfigService>();
        var session = Services!.GetService<ICurrentUserSession>();

        if (access is null || session is null ||
            !access.ExistsAsync(CancellationToken.None).GetAwaiter().GetResult())
        {
            ShowMainWindow(desktop, toClose);
            return;
        }

        session.SetGoverned();
        var loginVm = Services!.GetRequiredService<LoginViewModel>();
        var login = new LoginWindow { DataContext = loginVm };
        ApplyWindowBranding(login);

        loginVm.Authenticated += () => ShowMainWindow(desktop, login);
        // Quit from the login screen: hard-exit. desktop.Shutdown() runs the
        // graceful teardown path, which hangs the UI before any main window /
        // services exist (see the prior shutdown-process-hang fix). At the gate
        // there's nothing to flush, so an immediate exit is correct and reliable.
        loginVm.Cancelled += () => Environment.Exit(0);

        desktop.MainWindow = login;
        login.Show();
        toClose?.Close();
        _ = loginVm.LoadAsync();
    }

    private void ShowMainWindow(IClassicDesktopStyleApplicationLifetime desktop, Window? toClose)
    {
        var vm = Services!.GetRequiredService<MainWindowViewModel>();
        var main = new MainWindow { DataContext = vm };
        ApplyWindowBranding(main);
        desktop.MainWindow = main;
        main.Show();
        toClose?.Close();
        ShowTrayIcon(desktop);
    }

    // Sign out / switch user → relaunch the process. Swapping back to the login
    // window in-process is unsafe: closing the live main window tears down video
    // + analytics on the UI thread (it hangs), and the page view-models are
    // singletons that would keep the previous user's filtered lists. A clean
    // relaunch re-runs startup → sees the access.ovac → shows the login gate with
    // fresh, correctly-scoped state.
    private void HandleSignOut()
    {
        if (_desktop is null) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is not null)
            {
                var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
                // `dotnet App.dll`: ProcessPath is the host, args[0] is the dll →
                // pass it through. Single-file exe: ProcessPath == args[0] → skip
                // it so we don't feed the exe its own path as an argument.
                var args = Environment.GetCommandLineArgs();
                var skipFirst = args.Length > 0 &&
                    string.Equals(exe, args[0], StringComparison.OrdinalIgnoreCase);
                for (var i = skipFirst ? 1 : 0; i < args.Length; i++)
                    psi.ArgumentList.Add(args[i]);
                Process.Start(psi);
            }
        }
        catch (Exception ex)
        {
            Services!.GetService<ILoggerFactory>()?.CreateLogger("App")
                .LogError(ex, "Failed to relaunch for sign-out");
        }
        // Hard-exit the old process now that the fresh one is launching — avoids
        // the graceful-shutdown hang and any window/teardown race between the two.
        // Environment.Exit skips desktop.Exit, so drop the tray icon by hand —
        // otherwise a ghost icon lingers in the Windows tray until hovered.
        Tray?.Dispose();
        Tray = null;
        Environment.Exit(0);
    }

    // Window title + icon from branding (Phase 19.4). The XAML defaults stand
    // when no branding.json is present (AppName falls back to "OpenIPC Viewer",
    // Icon stays null → the bundled openipc-logo).
    private static void ApplyWindowBranding(Window window)
    {
        window.Title = Branding.Instance.AppNameWithVersion;
        if (Branding.Instance.Icon is { } icon)
            window.Icon = icon;

        // Paint the native title bar to match the app theme (Windows leaves it white
        // otherwise, hiding our light icon). Dark unless the user chose the light theme.
        var dark = Current?.ActualThemeVariant != Avalonia.Styling.ThemeVariant.Light;
        WindowChrome.ApplyTitleBarTheme(window, dark);
    }

    private static void OnMenuKeyDown(MenuBase menu, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None)
            return;

        e.Handled = true;
        var target = e.Source as Interactive ?? menu;
        target.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Source = target,
            Key = Key.Enter,
            PhysicalKey = PhysicalKey.Enter,
        });
    }
}
