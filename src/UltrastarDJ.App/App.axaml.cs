using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using UltrastarDJ.App.Services;
using UltrastarDJ.App.ViewModels;
using UltrastarDJ.App.Views;
using UltrastarDJ.Audio;
using UltrastarDJ.Audio.PortAudio;
using UltrastarDJ.Core.Abstractions;
using UltrastarDJ.Infrastructure;
using UltrastarDJ.Infrastructure.Library;
using UltrastarDJ.Infrastructure.Settings;
using UltrastarDJ.Infrastructure.Usdb;
using UltrastarDJ.App.Localization;

namespace UltrastarDJ.App;

/// <summary>Composition root. The only place that knows every concrete type.</summary>
public sealed partial class App : Application
{
    private ServiceProvider? _services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    private void OnShortcuts(object? sender, EventArgs e)
    {
        if ((ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.DataContext is DjWindowViewModel vm)
        {
            vm.ShortcutsOpen = true;
        }
    }

    private void OnAbout(object? sender, EventArgs e) =>
        AboutWindow.Open((ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        AppPaths paths = new();
        ConfigureSerilog(paths);
        // A restore picked in Settings → Backup: into place before anything reads its settings.
        int restored = SettingsBackup.ApplyPending(paths.Settings);

        _services = BuildServices(paths);
        CatchUnexpectedErrors(_services);
        Diagnostics.MemoryLog.Start(_services.GetRequiredService<ILogger<App>>());
        Diagnostics.UiHangLog.Start(_services.GetRequiredService<ILogger<App>>());
#if DEBUG
        Diagnostics.SoakTest.StartIfAsked(_services);
        Diagnostics.UiInspector.Attach(paths.Logs, _services.GetRequiredService<ILogger<App>>(), _services.GetRequiredService<NotificationService>());
#endif
        desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        desktop.ShutdownRequested += OnShutdownRequested;
        desktop.Exit += (_, _) => Log.CloseAndFlush();

        // First: the UI language (and theme) before any window or view model reads a text.
        AppSettingsService appSettings = _services.GetRequiredService<AppSettingsService>();
        DjWindow window = new() { DataContext = _services.GetRequiredService<DjWindowViewModel>() };
        // Opens where it was when the app last closed (same screen, size, maximised / fullscreen).
        // First start (nothing saved, or its screen is gone): fitted to the main screen.
        if (!WindowMemory.Restore(window, appSettings.DjWindowPlacement))
        {
            WindowMemory.FitToScreen(window);
        }

        WindowMemory.Track(window, appSettings.SetDjWindowPlacement);
        _services.GetRequiredService<DisplayService>().AttachOwner(window);
        // Applies the persisted output routing to the media channels before anything plays, and the theme.
        _services.GetRequiredService<OutputsService>();
        _services.GetRequiredService<AppSettingsService>();
        desktop.MainWindow = window;
        _services.GetRequiredService<AudioInputService>().ReleaseMissingMicsAtStartup();
        // First connectivity probe, then USDB auto-login (skipped while offline; it reconnects when back online).
        _ = StartNetworkAsync(_services);
        _ = _services.GetRequiredService<SongbookService>().AutoStartAsync();
        // Song texts kept offline: downloads in the background while the app is open (Song Sources → USDB).
        _services.GetRequiredService<UsdbTextDownloader>();
        // A newer version on GitHub Releases is offered once no song is on (installed apps only).
        _ = _services.GetRequiredService<UpdateService>().CheckAfterStartAsync();

        _services.GetRequiredService<ILogger<App>>().LogInformation(
            "Ultrastar DJ {Version} started", BuildInfo.Version);
        if (restored > 0)
        {
            _services.GetRequiredService<ILogger<App>>().LogInformation("Backup restored: {Count} settings files", restored);
            _services.GetRequiredService<NotificationService>().Success(L.T("backup.restored"),
                L.T("backup.restored_detail"));
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Last line of defence for bugs: logged with stack trace and shown in the bug dialog. UI-thread and
    /// unobserved task exceptions are marked handled so a party keeps running; a crash on another thread
    /// cannot be stopped, but is logged and flushed first.
    /// </summary>
    private static void CatchUnexpectedErrors(ServiceProvider services)
    {
        ILogger<App> log = services.GetRequiredService<ILogger<App>>();
        NotificationService notifications = services.GetRequiredService<NotificationService>();

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            log.LogError(e.Exception, "Unhandled exception on the UI thread");
            notifications.ShowBug(e.Exception, "UI");
            e.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.LogError(e.Exception, "Unobserved task exception");
            notifications.ShowBug(e.Exception.InnerExceptions.Count == 1 ? e.Exception.InnerException! : e.Exception, "Background task");
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            log.LogCritical(e.ExceptionObject as Exception, "Fatal unhandled exception");
            Log.CloseAndFlush();
        };
    }

    private static async Task StartNetworkAsync(ServiceProvider services)
    {
        await services.GetRequiredService<ConnectivityService>().StartAsync();
        // Version check off the first YouTube song (and a quiet "newer yt-dlp" toast) — never an automatic update.
        _ = services.GetRequiredService<YtDlpService>().StartAsync();
        await services.GetRequiredService<UsdbService>().AutoConnectAsync();
    }

    private static ServiceProvider BuildServices(AppPaths paths)
    {
        ServiceCollection services = new();

        services.AddSingleton(paths);
        services.AddLogging(builder => builder.AddSerilog(dispose: false));

        // Infrastructure
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<SidecarLocator>();
        services.AddSingleton<ISongRepository, SqliteSongRepository>();
        services.AddSingleton<IUsdbCatalog, SqliteUsdbCatalog>();
        services.AddSingleton<IUsdbClient, UsdbClient>();
        services.AddSingleton<LocalFolderScanner>();
        services.AddSingleton<ILoadFailureStore, SqliteLoadFailureStore>();

        // App services
        services.AddSingleton<NotificationService>();
        services.AddSingleton<ConnectivityService>();
        services.AddSingleton<ThumbnailService>();
        services.AddSingleton<AppSettingsService>();
        services.AddSingleton<MediaService>();
        services.AddSingleton<YtDlpService>();
        services.AddSingleton<IAudioBackend, PortAudioBackend>();
        services.AddSingleton<PlayersService>();
        services.AddSingleton<AudioInputService>();
        services.AddSingleton<LibraryService>();
        services.AddSingleton<UsdbTextStore>();
        services.AddSingleton<UsdbService>();
        services.AddSingleton<UsdbTextDownloader>();
        services.AddSingleton<SongResolver>();
        services.AddSingleton<LoadFailureService>();
        services.AddSingleton<SongMarksService>();
        services.AddSingleton<SongbookService>();
        services.AddSingleton<OutputsService>();
        services.AddSingleton<PlaybackService>();
        services.AddSingleton<DjMicService>();
        services.AddSingleton<SyncTestService>();
        services.AddSingleton<DisplayService>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<IDisplayService>(sp => sp.GetRequiredService<DisplayService>());

        // ViewModels
        services.AddSingleton<DjWindowViewModel>();
        services.AddSingleton<Core.Queue.Playlist>();
        services.AddSingleton<NowPlayingViewModel>();
        services.AddSingleton<QueueViewModel>();
        services.AddSingleton<DjMicViewModel>();
        services.AddSingleton<PreviewViewModel>();
        services.AddSingleton<LibraryViewModel>();
        services.AddSingleton<SourcesPanelViewModel>();
        services.AddSingleton<PlayersPanelViewModel>();
        services.AddSingleton<AudioOutputPanelViewModel>();
        services.AddSingleton<SettingsPanelViewModel>();
        services.AddSingleton<LayoutPanelViewModel>();
        services.AddSingleton<SongbookPanelViewModel>();
        services.AddTransient<DisplaysPanelViewModel>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static void ConfigureSerilog(AppPaths paths)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss.fff} {Level:u3}] {SourceContext:l}: {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(
                Path.Combine(paths.Logs, "ultrastardj-.log"),
                rollingInterval: RollingInterval.Day,
                // At most 7 files of 10 MB: a day with an error repeating all night starts a new file
                // (…_001.log) instead of growing one without limit; the oldest file is deleted.
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 7,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext:l}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    private bool _shuttingDown;

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_shuttingDown || sender is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        // Who asked (the DJ window, the OS, a session manager): an app that "closed by itself" names its cause here.
        _services?.GetRequiredService<ILogger<App>>().LogInformation("Shutdown requested{NewLine}{Stack}", Environment.NewLine, Environment.StackTrace);

        // Native players and audio streams are torn down on a worker while the dispatcher keeps pumping:
        // frame/state callbacks post to the UI thread, so blocking it here would deadlock the teardown.
        _shuttingDown = true;
        e.Cancel = true;
        _ = DisposeServicesThenExitAsync(desktop);
    }

    private async Task DisposeServicesThenExitAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        ServiceProvider services = _services!;
        ILogger<App> log = services.GetRequiredService<ILogger<App>>();
        Task dispose = Task.Run(() => services.DisposeAsync().AsTask());
        Task finished = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5)));
        if (finished != dispose)
        {
            log.LogWarning("Shutdown: service teardown did not finish in time; exiting anyway");
        }
        else if (dispose.IsFaulted)
        {
            log.LogError(dispose.Exception, "Shutdown: service teardown failed");
        }

        desktop.Shutdown();
        // Hung native threads (mpv, PortAudio) must not keep the process alive.
        Log.CloseAndFlush();
        Environment.Exit(0);
    }
}
