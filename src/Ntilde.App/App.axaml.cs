using Ntilde.Shell;
using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Ntilde.Platform;
using Ntilde.Shell.Theming;
using Ntilde.VT;

namespace Ntilde;

public partial class App : Application
{
    public override void Initialize()
    {
        // Process-lifetime guards: framework text controls must refuse native clipboard
        // resolution too, including dialogs opened before a private fixture is bound.
        _ = Ntilde.Shell.Clipboard.PrivateClipboardQaMode.Process.InstallControlGuards();
        AvaloniaXamlLoader.Load(this);
        InstallMacAppMenu();

        // Before any window exists: the UI thread must never pump messages while it waits for a
        // terminal buffer's write lock, or a paint can deadlock against its own resize.
        Ntilde.Shell.Native.NonPumpingSynchronizationContext.Register();

        // Tokens must exist before any window is built. The Default theme is a placeholder:
        // MainWindow's first ApplyThemeToUI applies the saved theme before the window shows.
        ThemeService.Install(this, new TerminalTheme(), windowOpacity: 1.0);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var tracker = StartupPerformanceTracker.Current
                ?? throw new InvalidOperationException(
                    "StartupPerformanceTracker.StartNewCurrent must run before App init.");

            var services = AppServices.Build(
                tracker,
                schedule: action => Avalonia.Threading.Dispatcher.UIThread.Post(
                    action,
                    Avalonia.Threading.DispatcherPriority.Background));

            desktop.MainWindow = new MainWindow(services);
            services.Startup.Mark(StartupPhase.MainWindowConstructed);

            // Release hardening item 2: macOS Cmd+Q asks the first-close question, as closing the window does. The request
            // is cancelled while the window settles its close (asked, or a remembered answer applied); a close that went
            // through quits for real. An active Agent Arena also gets time to finish its cleanup. macOS only: Windows and
            // X11 raise this for the OS session ending, which is never held (R19), and so is a macOS logout, restart or
            // shutdown, told apart by its quit Apple event.
            if (OperatingSystem.IsMacOS())
            {
                desktop.ShutdownRequested += (_, e) =>
                {
                    if (desktop.MainWindow is MainWindow main
                        && HoldShutdownForWindow(main, MacQuitReason.IsSessionEnding(), () => desktop.Shutdown()))
                    {
                        e.Cancel = true;
                    }
                };
            }

            // Enable DevTools for debugging - Press F12 to open
#if DEBUG
            this.AttachDeveloperTools();
#endif
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal static bool HoldShutdownForWindow(MainWindow main, bool isOSShutdown, Action shutdown) =>
        !isOSShutdown && (main.HoldShutdownForFirstClose(isOSShutdown, shutdown) || main.HoldCloseForArena(shutdown));

    /// <summary>
    /// Without an explicit application menu, Avalonia's macOS default reads "About Avalonia"
    /// and opens Avalonia's own dialog. Supplying one swaps in our About window; Avalonia still
    /// appends the standard Services / Hide / Show All / Quit items after ours. It must be set
    /// during Initialize: the native menu exporter reads the application menu once, and installs
    /// its own default if none is present yet.
    /// </summary>
    private void InstallMacAppMenu()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var about = new NativeMenuItem("About Ntilde");
        about.Click += async (_, _) =>
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow main })
                await main.ShowAboutWindowAsync();
        };
        NativeMenu.SetMenu(this, new NativeMenu { Items = { about } });
    }
}
