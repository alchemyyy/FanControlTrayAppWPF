using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FanControlTrayAppWPF.Localization;
using FanControlTrayAppWPF.Models;
using FanControlTrayAppWPF.Services;
using FanControlTrayAppWPF.Visuals;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Point = System.Windows.Point;
using SettingsThemeMode = FanControlTrayAppWPF.Models.ThemeMode;

namespace FanControlTrayAppWPF.WPF;

/// <summary>
/// Tray-app shell. Owns settings, theme, tray icon, hotkeys, and the settings window.
/// Software rendering plus custom Win32 interop for the tray icon.
/// </summary>
public partial class App
{
    private TrayIconManager? _trayIconManager;
    private AppTheme? _theme;
    private AppSettings? _appSettings;
    private ContextMenu? _contextMenu;
    private CancellationTokenSource? _watcherMonitorCts;
    private SettingsWindow? _settingsWindow;
    private GlobalHotkeyService? _hotkeyService;
    private UpdateCheckService? _updateCheckService;
    private LHMService? _lhmService;
    private ProcessRunningService? _processRunningService;
    private FanFlyout? _fanFlyout;
    private TrayIconRenderer? _trayIconRenderer;

    // Highest version number we've already raised a tray balloon for this process lifetime.
    private int _lastNotifiedUpdateVersion;


    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Idempotent - Program.Main already called this.
        // Safe to repeat so any direct App entry (e.g. attached debugger) still gets a logger.
        WPFLog.Initialize();
        WPFLog.Log($"App.OnStartup: begin, args=[{string.Join(' ', e.Args)}]");

        // Seed the localization manager before any UI is built so the first XAML load
        // sees the right culture on every {loc:Loc ...} lookup.
        LocalizationManager.Instance.Initialize();

        if (Program.IsUninstallerMode)
        {
            RunUninstallerMode();
            return;
        }

        // Crash-path shutdown handlers. Cap each best-effort cleanup so a hung op can't block the exit.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            WPFLog.Log($"FATAL UnhandledException: {args.ExceptionObject}");
            WPFLog.Flush();
            Environment.Exit(1);
        };
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            WPFLog.Log($"FATAL DispatcherUnhandledException: {args.Exception}");
            WPFLog.Flush();
            Environment.Exit(1);
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            // Last handler to fire on every exit path - tear the logger down here, not earlier.
            WPFLog.Shutdown();
        };
        SessionEnding += (_, args) =>
        {
            WPFLog.Log($"SessionEnding: reason={args.ReasonSessionEnding}");
            WPFLog.Flush();
        };

        // Detect first-run before LoadOrDefault writes the default file
        // so we can reconcile OS state (e.g. startup registration) with the defaults that just got persisted.
        try
        {
            string settingsPath = AppSettings.GetDefaultPath();
            bool firstRun = !File.Exists(settingsPath);
            _appSettings = AppSettings.LoadOrDefault(settingsPath);
            if (firstRun) StartupManager.SetRunOnStartup(_appSettings.RunOnStartup);
        }
        catch (Exception ex)
        {
            WPFLog.Log($"App.OnStartup: settings load failed: {ex.Message}");
            _appSettings = new AppSettings();
        }

        // Drop the legacy HKCU\...\Run autostart entry (older builds wrote one)
        // and revalidate the shell:startup shortcut.
        // Without these, an upgraded user could end up running the app twice at sign-in,
        // or worse, having the shortcut point at a no-longer-existing exe path that silently does nothing.
        StartupManager.RemoveLegacyRunKey();
        StartupManager.RepairShortcutIfStale();
        _appSettings.Changed += OnSettingsChanged;
        AppServices.Settings = _appSettings;

        try
        {
            _theme = AppTheme.LoadOrDefault(AppTheme.GetDefaultPath());
            _theme.ThemeChanged += OnThemeChanged;
            AppServices.Theme = _theme;
            UpdateThemeResources(ResolveEffectiveIsLightTheme());
        }
        catch (Exception ex)
        {
            WPFLog.Log($"App.OnStartup: theme init failed: {ex.Message}");
        }

        try { CreateTrayIcon(); }
        catch (Exception ex) { WPFLog.Log($"App.OnStartup: CreateTrayIcon failed: {ex.Message}"); }

        try { RequestTrayRefresh(); }
        catch (Exception ex) { WPFLog.Log($"App.OnStartup: RequestTrayRefresh failed: {ex.Message}"); }

        // Global hotkeys. Owns its own message-only window for WM_HOTKEY;
        // created on the UI thread so RegisterHotKey's thread-affinity contract is satisfied
        // and hotkey events fire back here without Dispatcher marshaling.
        try
        {
            _hotkeyService = new GlobalHotkeyService();
            _hotkeyService.Initialize();
            _hotkeyService.Fired += OnHotkeyFired;
            if (_appSettings != null) _hotkeyService.Apply(_appSettings.Hotkeys);

            AppServices.HotkeyService = _hotkeyService;
        }
        catch (Exception ex) { WPFLog.Log($"App.OnStartup: GlobalHotkeyService init failed: {ex.Message}"); }

        // Background poller for GitHub releases. Always started so manual "Check for updates"
        // from the About page has a service to talk to even when CheckForUpdatesEnabled is off
        // (the periodic tick is gated on the setting; manual checks bypass it).
        if (_appSettings != null)
        {
            try
            {
                _updateCheckService = new UpdateCheckService(_appSettings);
                _updateCheckService.StateChanged += OnUpdateStateChanged;
                _updateCheckService.Start();
                AppServices.UpdateCheckService = _updateCheckService;
            }
            catch (Exception ex)
            {
                WPFLog.Log($"App.OnStartup: UpdateCheckService init failed: {ex.Message}");
            }
        }

        // Fan-control domain services. LHM polls hardware on a timer and populates DataSource +
        // Fan instances; ProcessRunningService maintains a live snapshot of running processes
        // for future trigger evaluation. Both are best-effort: a failed init logs and continues.
        try
        {
            _lhmService = new LHMService(Dispatcher, _appSettings);
            _lhmService.Start();
            // Refresh the tray icon after each poll tick so the temperature tooltip stays
            // current. TrayIconManager throttles internally so this won't saturate Shell_NotifyIconW.
            _lhmService.PollTickCompleted += RequestTrayRefresh;
            AppServices.LHMService = _lhmService;
        }
        catch (Exception ex) { WPFLog.Log($"App.OnStartup: LHMService init failed: {ex.Message}"); }

        try
        {
            _processRunningService = new ProcessRunningService(Dispatcher);
            _processRunningService.Start();
            AppServices.ProcessRunningService = _processRunningService;
        }
        catch (Exception ex) { WPFLog.Log($"App.OnStartup: ProcessRunningService init failed: {ex.Message}"); }

        try { StartWatcherMonitor(); }
        catch (Exception ex) { WPFLog.Log($"App.OnStartup: StartWatcherMonitor failed: {ex.Message}"); }
    }

    // Called by FanFlyout's settings header button. Exposes the existing private overload so the
    // flyout doesn't need to reach into AppServices for the SettingsWindow.
    public void OpenSettingsFromFlyout(SettingsTab? tab = null) => OpenSettings(tab);

    // Opens the fan flyout near the tray. FanFlyout.Show() does the position math + activation;
    // we always Redock first so a tray click re-anchors an undocked window to the tray corner
    // (matching VolumeFlyout's expected gesture).
    public void ShowFanFlyout()
    {
        if (_fanFlyout == null)
        {
            _fanFlyout = new FanFlyout(_lhmService, _appSettings);
            _fanFlyout.Closed += (_, _) => _fanFlyout = null;
        }

        _fanFlyout.Redock();
        _fanFlyout.Show();
    }

    /// <summary>
    /// Shows an optional tray balloon when a newer release is detected. One notification per
    /// version per process lifetime, so periodic polling does not repeatedly nag for the same build.
    /// </summary>
    private void OnUpdateStateChanged()
    {
        UpdateCheckService? svc = _updateCheckService;
        UpdateInfo? info = svc?.AvailableUpdate;
        if (info == null) return;

        if (_appSettings?.ShowUpdateNotificationsEnabled != true) return;
        if (info.Version <= _lastNotifiedUpdateVersion) return;

        _lastNotifiedUpdateVersion = info.Version;
        string title = LocalizationManager.Instance["UpdateNotification_Title"];
        string body = string.Format(
            LocalizationManager.Instance["UpdateNotification_BodyFormat"], info.ReleaseName);
        _trayIconManager?.ShowBalloon(title, body);
    }

    private void OnUpdateBalloonClicked() => OpenSettings(SettingsTab.About);

    /// <summary>
    /// Stripped-down startup for <c>--uninstall</c> mode:
    /// load settings purely so the theme follows the user's preference, init theme resources,
    /// then show <see cref="UninstallerWindow"/> as the only window.
    /// No tray icon, no hotkeys, no watcher.
    /// </summary>
    private void RunUninstallerMode()
    {
        try { _appSettings = AppSettings.LoadOrDefault(); }
        catch { _appSettings = new AppSettings(); }

        try
        {
            _theme = AppTheme.LoadOrDefault(AppTheme.GetDefaultPath());
            UpdateThemeResources(ResolveEffectiveIsLightTheme());
        }
        catch (Exception ex)
        {
            WPFLog.Log($"App.RunUninstallerMode: theme init failed: {ex.Message}");
        }

        ShutdownMode = ShutdownMode.OnLastWindowClose;

        UninstallerWindow window = new(
            Program.UninstallerInstallDir ?? string.Empty,
            Program.UninstallerScope);
        MainWindow = window;
        window.Show();
    }

    /// <summary>
    /// Returns the theme to apply (light=true) after considering the user's ThemeMode override.
    /// </summary>
    private bool ResolveEffectiveIsLightTheme()
    {
        if (_appSettings == null || _theme == null) return _theme?.IsLightTheme ?? false;

        return _appSettings.ThemeMode switch
        {
            SettingsThemeMode.Light => true,
            SettingsThemeMode.Dark => false,
            _ => _theme.IsLightTheme,
        };
    }

    /// <summary>
    /// Polls the watcher process and exits the app when it dies, so we don't run orphaned.
    /// </summary>
    private void StartWatcherMonitor()
    {
        if (Program.WatcherPID is not { } watcherPID) return;

        _watcherMonitorCts = new CancellationTokenSource();
        CancellationToken token = _watcherMonitorCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                using Process watcherProcess = Process.GetProcessById(watcherPID);

                while (!token.IsCancellationRequested)
                {
                    if (watcherProcess.HasExited)
                    {
                        await Dispatcher.InvokeAsync(ExitApplication);
                        return;
                    }

                    await Task.Delay(TimeConstants.WatcherLivenessPollIntervalMs, token);
                }
            }
            catch (ArgumentException)
            {
                // Watcher PID already gone - exit immediately.
                await Dispatcher.InvokeAsync(ExitApplication);
            }
            catch (OperationCanceledException)
            {
                // Normal cancellation during shutdown.
            }
            catch
            {
                // ignore
            }
        }, token);
    }

    private void CreateTrayIcon()
    {
        if (_theme == null) return;

        _contextMenu = CreateContextMenu();

        // Renderer instance lives for the process lifetime; CreateIcon() is internally cached so
        // repeated RequestTrayRefresh calls with no state change collapse into a single GDI alloc.
        _trayIconRenderer = new TrayIconRenderer(_theme)
        {
            Glyph = GlyphCatalog.FAN,
            IsLightTheme = ResolveEffectiveIsLightTheme(),
        };

        _trayIconManager = new TrayIconManager();
        _trayIconManager.IsScrollEnabled = _appSettings?.TrayScrollEnabled ?? true;
        _trayIconManager.LeftMouseDown += OnTrayLeftMouseDown;
        _trayIconManager.LeftClick += OnTrayLeftClick;
        _trayIconManager.LeftDoubleClick += OnTrayLeftDoubleClick;
        _trayIconManager.RightClick += OnTrayRightClick;
        _trayIconManager.RefreshNeeded += RequestTrayRefresh;
        _trayIconManager.BalloonClicked += OnUpdateBalloonClicked;

        RequestTrayRefresh();
        _trayIconManager.IsVisible = true;
    }

    private ContextMenu CreateContextMenu()
    {
        ContextMenu contextMenu = new();

        MenuItem settingsItem = new() { Header = LocalizationManager.Instance["Tray_Settings"] };
        settingsItem.Click += (_, _) => OpenSettings();

        MenuItem exitItem = new() { Header = LocalizationManager.Instance["Tray_Exit"] };
        exitItem.Click += (_, _) => ExitApplication();

        contextMenu.Items.Add(settingsItem);
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(exitItem);

        ApplyContextMenuTheme(contextMenu);

        // Dissolve every Separator:
        // tag the preceding item HasBottomRule (it now paints the 1px rule inside its own ControlTemplate),
        // and the following item HasTopRule (it gets a 2px extra top gap so the rule stays visually centred
        // between pills). The Separator itself is removed.
        // Result: each rule is owned by the adjacent MenuItems' hit-test regions, eliminating the dead band
        // that a real Separator sibling created.
        DissolveSeparatorsIntoNeighbors(contextMenu);

        return contextMenu;
    }

    private const string MenuItemTagHasTopRule = "HasTopRule";
    private const string MenuItemTagHasBottomRule = "HasBottomRule";

    private static void DissolveSeparatorsIntoNeighbors(ContextMenu menu)
    {
        // Walk back-to-front so RemoveAt doesn't shift indices we still need to read.
        for (int i = menu.Items.Count - 1; i >= 0; i--)
        {
            if (menu.Items[i] is not Separator) continue;

            if (i > 0 && menu.Items[i - 1] is MenuItem prev)
                prev.Tag = MenuItemTagHasBottomRule;

            if (i + 1 < menu.Items.Count && menu.Items[i + 1] is MenuItem next)
                next.Tag = MenuItemTagHasTopRule;

            menu.Items.RemoveAt(i);
        }
    }

    private void OnHotkeyFired(object? sender, HotkeyFiredEventArgs e)
    {
        try { HandleHotkey(e.Action); }
        catch (Exception ex) { WPFLog.Log($"App.OnHotkeyFired: {ex.Message}"); }
    }

    /// <summary>
    /// Translates a fired hotkey into the matching app action.
    /// Runs on the UI thread (WM_HOTKEY arrives on the message-only window's thread,
    /// which we created on the UI thread), so direct calls into UI services are safe.
    /// Skeleton wires only the generic actions; brightness / monitor / night-light handlers
    /// are reintroduced by the hosting app.
    /// </summary>
    private void HandleHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.OpenSettings:
                OpenSettings();
                break;
        }
    }

    // Tray-click flow mirrors VolumeFlyout: a down-press on the tray icon while a docked, focused
    // flyout is open hides it and suppresses the subsequent Click that would otherwise re-open it.
    private bool _suppressNextTrayClick;

    private void OnTrayLeftMouseDown()
    {
        if (_fanFlyout is { IsUndocked: false, IsVisible: true } && _fanFlyout.IsActive)
        {
            _fanFlyout.Hide();
            _suppressNextTrayClick = true;
        }
    }

    private void OnTrayLeftClick()
    {
        if (_suppressNextTrayClick) { _suppressNextTrayClick = false; return; }
        ShowFanFlyout();
    }

    private void OnTrayLeftDoubleClick() => OpenSettings();

    private void OnTrayRightClick(Point point)
    {
        Dispatcher.BeginInvoke(() =>
        {
            // Rebuild every time so settings-driven changes take effect.
            _contextMenu = CreateContextMenu();
            ContextMenuPosition placement = _appSettings?.ContextMenuPosition ?? ContextMenuPosition.Classic;
            _trayIconManager?.ShowContextMenu(_contextMenu, point, placement);
        });
    }

    private void OnThemeChanged(bool isLightTheme)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool effective = ResolveEffectiveIsLightTheme();
            UpdateThemeResources(effective);
            if (_trayIconManager != null) RequestTrayRefresh();
        });
    }

    private void OnSettingsChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool effective = ResolveEffectiveIsLightTheme();
            UpdateThemeResources(effective);

            if (_trayIconManager != null && _appSettings != null)
            {
                _trayIconManager.IsScrollEnabled = _appSettings.TrayScrollEnabled;
                RequestTrayRefresh();
            }

            // Re-apply hotkeys so edits in Settings take effect immediately.
            if (_hotkeyService != null && _appSettings != null) _hotkeyService.Apply(_appSettings.Hotkeys);

            _contextMenu = CreateContextMenu();
        });
    }

    private void ApplyContextMenuTheme(ContextMenu menu)
    {
        if (_theme == null) return;

        bool isLight = ResolveEffectiveIsLightTheme();

        menu.Background = new SolidColorBrush(_theme.ResolveBackground(_appSettings, isLight));
        menu.Foreground = new SolidColorBrush(_theme.ResolveForeground(_appSettings, isLight));
        menu.BorderBrush = new SolidColorBrush(_theme.Border.For(isLight));

        int fontSize = _appSettings?.ContextMenuFontSize ?? 15;

        foreach (object item in menu.Items)
        {
            switch (item)
            {
                case MenuItem menuItem:
                    menuItem.Foreground = menu.Foreground;
                    menuItem.FontSize = fontSize;
                    break;
                case Separator separator:
                    separator.Background = new SolidColorBrush(_theme.Separator.For(isLight));
                    break;
            }
        }
    }

    private void UpdateThemeResources(bool isLightTheme)
    {
        if (_theme == null) return;

        // Core colors (user overrides win).
        Resources["ThemeBackground"] = new SolidColorBrush(_theme.ResolveBackground(_appSettings, isLightTheme));
        Resources["ThemeForeground"] = new SolidColorBrush(_theme.ResolveForeground(_appSettings, isLightTheme));
        Resources["ThemeBorder"] = new SolidColorBrush(_theme.Border.For(isLightTheme));
        Resources["ThemeHover"] = new SolidColorBrush(_theme.Hover.For(isLightTheme));
        Resources["ThemePressed"] = new SolidColorBrush(_theme.Pressed.For(isLightTheme));
        Resources["ThemeSeparator"] = new SolidColorBrush(_theme.Separator.For(isLightTheme));
        Resources["ThemeDisabledForeground"] = new SolidColorBrush(_theme.DisabledForeground.For(isLightTheme));
        Resources["ThemeAccent"] = new SolidColorBrush(_theme.Accent.For(isLightTheme));

        Resources["ThemeSecondaryForeground"] = new SolidColorBrush(_theme.SecondaryForeground.For(isLightTheme));
        Resources["ThemeFooterBackground"] = new SolidColorBrush(_theme.FooterBackground.For(isLightTheme));
        Resources["ThemeFlyoutBackground"] = new SolidColorBrush(_theme.ResolveFlyoutBackground(_appSettings, isLightTheme));
        Resources["ThemeFlyoutTitleBarBackground"] = new SolidColorBrush(_theme.ResolveFlyoutTitleBarBackground(_appSettings, isLightTheme));
        var fanCardBackground = _theme.ResolveFanCardBackground(_appSettings, isLightTheme);
        var groupCardBackground = _theme.ResolveGroupCardBackground(_appSettings, isLightTheme);
        Resources["ThemeFanCardBackground"] = new SolidColorBrush(fanCardBackground);
        Resources["ThemeGroupCardBackground"] = new SolidColorBrush(groupCardBackground);
        Resources["ThemeGroupedFanCardBackground"] = new SolidColorBrush(
            (_appSettings?.UseGroupBackgroundForGroupedFanCards ?? false) ? groupCardBackground : fanCardBackground);
        Resources["ThemeFlyoutCardBorder"] = new SolidColorBrush(_theme.ResolveFlyoutCardBorder(_appSettings, isLightTheme));

        // Win11 Settings card background (slightly lighter than body).
        Resources["ThemeCardBackground"] = new SolidColorBrush(_theme.CardBackground.For(isLightTheme));

        // Win11 input control background (text boxes, combo boxes, buttons).
        Resources["ThemeControlBackground"] = new SolidColorBrush(_theme.ControlBackground.For(isLightTheme));

        // Focused TextBox: a shade darker than ThemeControlBackground so the focused state stays visible
        // without collapsing toward the window bg.
        Resources["ThemeTextBoxFocused"] = new SolidColorBrush(_theme.TextBoxFocused.For(isLightTheme));
        Resources["ThemeSliderTrack"] = new SolidColorBrush(_theme.SliderTrack.For(isLightTheme));
        Resources["ThemeSliderProgress"] = new SolidColorBrush(_theme.SliderProgress.For(isLightTheme));
        Resources["ThemeSliderThumb"] = new SolidColorBrush(_theme.SliderThumb.For(isLightTheme));
        Resources["ThemeButtonHover"] = new SolidColorBrush(_theme.ButtonHover.For(isLightTheme));
        Resources["ThemeButtonPressed"] = new SolidColorBrush(_theme.ButtonPressed.For(isLightTheme));
        Resources["ThemeIconForeground"] = new SolidColorBrush(_theme.IconForeground.For(isLightTheme));

        // Chrome brushes for control templates whose triggers used to hardcode hex literals in App.xaml.
        // These are theme-agnostic single-color values
        // promoting to per-theme is a one-line lift (.For(isLightTheme)) if visual design ever requires it.
        Resources["ToggleSwitchOnTrackBrush"] = new SolidColorBrush(_theme.ToggleSwitchOnTrack.Light);
        Resources["ToggleSwitchOnThumbBrush"] = new SolidColorBrush(_theme.ToggleSwitchOnThumb.Light);
        Resources["CloseButtonHoverBrush"] = new SolidColorBrush(_theme.CloseButtonHover.Light);
        Resources["CloseButtonPressedBrush"] = new SolidColorBrush(_theme.CloseButtonPressed.Light);
        Resources["CloseButtonGlyphActiveBrush"] = new SolidColorBrush(_theme.CloseButtonGlyphActive.Light);
        Resources["FlyoutOverlayBackdropBrush"] = new SolidColorBrush(_theme.FlyoutOverlayBackdrop.For(isLightTheme));

        Resources["GlyphSettings"] = _theme.GlyphSettings;

        // Rounded-corners toggle:
        // map every literal radius in XAML to a resource that evaluates to 0 when disabled,
        // and the original visual value when on.
        bool rounded = _appSettings?.EnableRoundedCorners ?? true;
        Resources["CornerRadiusTiny"] = new CornerRadius(rounded ? 1.5 : 0);
        Resources["CornerRadiusSmall"] = new CornerRadius(rounded ? 2 : 0);
        Resources["CornerRadiusScrollThumb"] = new CornerRadius(rounded ? 3 : 0);
        Resources["CornerRadiusScrollThumbExpanded"] = new CornerRadius(rounded ? 7 : 0);
        Resources["CornerRadiusMedium"] = new CornerRadius(rounded ? 4 : 0);
        Resources["CornerRadiusLarge"] = new CornerRadius(rounded ? 6 : 0);
        Resources["CornerRadiusFlyout"] = new CornerRadius(rounded ? 8 : 0);
        Resources["CornerRadiusFlyoutTitleBar"] = new CornerRadius(rounded && !(_appSettings?.SquareFlyoutTitleBarCorners ?? false) ? 8 : 0);
        Resources["CornerRadiusHuge"] = new CornerRadius(rounded ? 16 : 0);
        Resources["CornerRadiusFooterBottom"] = new CornerRadius(0, 0, rounded ? 8 : 0, rounded ? 8 : 0);
        bool cardBorders = _appSettings?.EnableCardBorders ?? false;
        bool hoveredCardBorders = !cardBorders && (_appSettings?.EnableHoveredCardBorders ?? false);
        bool hideGroupedFanCardBorders = _appSettings?.HideGroupedFanCardBorders ?? true;
        Resources["ThemeFlyoutCardBorderThickness"] = new Thickness(cardBorders ? 1.5 : 0);
        Resources["ThemeFlyoutCardHoverBorderThickness"] = new Thickness(cardBorders || hoveredCardBorders ? 1.5 : 0);
        Resources["ThemeGroupedFanCardBorderThickness"] = new Thickness(!hideGroupedFanCardBorders && cardBorders ? 1.5 : 0);
        Resources["ThemeGroupedFanCardHoverBorderThickness"] = new Thickness(!hideGroupedFanCardBorders && (cardBorders || hoveredCardBorders) ? 1.5 : 0);
        int cardSpacing = Math.Clamp(_appSettings?.FlyoutCardSpacing ?? 1, 0, 48);
        int cardHorizontalInset = Math.Clamp(_appSettings?.FlyoutCardHorizontalInset ?? 1, 0, 48);
        int titleBarCardSpacing = Math.Clamp(_appSettings?.FlyoutTitleBarCardSpacing ?? 2, 0, 48);
        Resources["ThemeFlyoutCardSpacingMargin"] = new Thickness(0, 0, 0, cardSpacing);
        Resources["ThemeFlyoutRootCardMargin"] = new Thickness(cardHorizontalInset, 0, cardHorizontalInset, cardSpacing);
        Resources["ThemeFlyoutTitleBarCardSpacingMargin"] = new Thickness(0, titleBarCardSpacing, 0, 0);

        // Slider thumb: resolve the user's selected option (or default) and push every part of
        // its shape onto DynamicResource keys the flyout's thumb template binds against. Capsule
        // corner radius = half the smaller dimension -> semicircular ends, straight sides.
        SliderThumbGlyphOption thumb = ResolveSliderThumbOption(_appSettings);
        Resources["SliderThumbGlyph"] = thumb.Glyph;
        Resources["SliderThumbGlyphFont"] = new System.Windows.Media.FontFamily(thumb.FontFamily);
        Resources["SliderThumbGlyphSize"] = thumb.FontSize;
        Resources["SliderThumbGlyphWidth"] = thumb.Width;
        Resources["SliderThumbGlyphHeight"] = thumb.Height;
        Resources["SliderThumbGlyphScaleX"] = thumb.XScale;
        Resources["SliderThumbGlyphVisibility"] = thumb.IsGlyph ? Visibility.Visible : Visibility.Collapsed;
        Resources["SliderThumbCapsuleVisibility"] = thumb.IsCapsule ? Visibility.Visible : Visibility.Collapsed;
        double capsuleRadius = rounded ? Math.Min(thumb.Width, thumb.Height) / 2.0 : 0;
        Resources["CornerRadiusCapsule"] = new CornerRadius(capsuleRadius);
    }

    private static SliderThumbGlyphOption ResolveSliderThumbOption(AppSettings? settings)
    {
        List<SliderThumbGlyphOption> options =
            settings?.SliderThumbOptions is { Count: > 0 } list
                ? list
                : SliderThumbGlyphOption.CreateDefaults();
        string name = settings?.SliderThumbGlyph ?? "Capsule";
        return options.FirstOrDefault(o => o.Name == name) ?? options[0];
    }

    private void RequestTrayRefresh() => _trayIconManager?.Update(GetTrayIconAndTooltip);

    private (Icon? icon, string tooltip) GetTrayIconAndTooltip()
    {
        Icon? icon = null;
        if (_trayIconRenderer != null)
        {
            _trayIconRenderer.IsLightTheme = ResolveEffectiveIsLightTheme();
            _trayIconRenderer.CustomColor = _appSettings?.TrayIconColor.Resolve(_trayIconRenderer.IsLightTheme);
            icon = _trayIconRenderer.CreateIcon();
        }

        string tooltip = BuildTrayTooltip();
        return (icon, tooltip);
    }

    // Tooltip composition: app name on line 1, then optional CPU and GPU temperature lines. Each
    // temperature line is gated by its own toggle on AppSettings; when neither toggle is on the
    // tooltip is just the app name (LocalizationManager["Tray_Tooltip_Default"]).
    private string BuildTrayTooltip()
    {
        string header = LocalizationManager.Instance["Tray_Tooltip_Default"];
        List<string> lines = [header];

        bool showCPU = _appSettings?.ShowCPUTempInTooltip ?? true;
        bool showGPU = _appSettings?.ShowGPUTempInTooltip ?? true;

        if (showCPU && TryGetTempC(controllerHint: "CPU") is { } cpuC)
        {
            lines.Add(string.Format(
                LocalizationManager.Instance["Tray_Tooltip_CPUTemp_Format"], cpuC));
        }
        if (showGPU && TryGetTempC(controllerHint: "GPU") is { } gpuC)
        {
            lines.Add(string.Format(
                LocalizationManager.Instance["Tray_Tooltip_GPUTemp_Format"], gpuC));
        }
        return string.Join('\n', lines);
    }

    // Picks a representative temperature reading for the given controller hint. Looks for a
    // DataSource of type Temperature whose ControllerName contains the hint; for CPU we prefer
    // a "Package" sensor when present (it's the manufacturer's headline temperature) and fall
    // back to the first matching reading. Returns null when LHM hasn't surfaced a match yet.
    private static int? TryGetTempC(string controllerHint)
    {
        DataSource? best = null;
        foreach (DataSource source in DataSource.DataSources.Values)
        {
            if (source.DataSourceType != DataSourceTypeEnum.Temperature) continue;
            if (source.ControllerName.IndexOf(controllerHint, StringComparison.OrdinalIgnoreCase) < 0) continue;

            if (best == null) best = source;
            else if (source.UserDefinedName.Contains("Package", StringComparison.OrdinalIgnoreCase)
                  || source.DataSourceKey.Contains("Package", StringComparison.OrdinalIgnoreCase))
                best = source;
        }
        if (best == null) return null;

        // DataSource stores value scaled by 1000 (LHMService.PushSensorReadings). Round trip back
        // to integer Celsius for the tooltip.
        return (int)Math.Round(best.Value / 1000.0);
    }

    private void OpenSettings(SettingsTab? tab = null)
    {
        if (_appSettings == null) return;

        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(_appSettings);
            _settingsWindow.Closed += OnSettingsWindowClosed;
        }

        _settingsWindow.Show();
        if (tab.HasValue) _settingsWindow.SelectTab(tab.Value);
        _settingsWindow.Activate();
    }

    private void OnSettingsWindowClosed(object? sender, EventArgs e)
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Closed -= OnSettingsWindowClosed;
            _settingsWindow = null;
        }

        // Aggressive GC after the heavy settings UI is torn down
        // to reclaim memory that would otherwise linger in gen2 for a long-running tray app.
        _ = Task.Delay(TimeConstants.PostSettingsCloseGCDelayMs).ContinueWith(_ =>
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }, TaskScheduler.Default);
    }

    private void ExitApplication()
    {
        // Tear down the global hotkey service first to unregister all WM_HOTKEY bindings
        // so they can't fire into an app that's mid-shutdown.
        if (_hotkeyService != null)
        {
            _hotkeyService.Fired -= OnHotkeyFired;
            try { _hotkeyService.Dispose(); } catch { /* ignore */ }
            _hotkeyService = null;
        }

        _watcherMonitorCts?.Cancel();
        _watcherMonitorCts?.Dispose();
        _watcherMonitorCts = null;

        if (_updateCheckService != null)
        {
            _updateCheckService.StateChanged -= OnUpdateStateChanged;
            try { _updateCheckService.Dispose(); } catch { /* ignore */ }
            _updateCheckService = null;
            AppServices.UpdateCheckService = null;
        }

        if (_appSettings != null) _appSettings.Changed -= OnSettingsChanged;

        // Fan-control services own native handles (LHM kernel driver, WMI subscriptions); dispose
        // before window teardown so the timers stop firing into half-torn-down state.
        if (_lhmService != null)
        {
            _lhmService.PollTickCompleted -= RequestTrayRefresh;
            try { _lhmService.Dispose(); } catch { /* ignore */ }
            _lhmService = null;
            AppServices.LHMService = null;
        }
        if (_processRunningService != null)
        {
            try { _processRunningService.Dispose(); } catch { /* ignore */ }
            _processRunningService = null;
            AppServices.ProcessRunningService = null;
        }

        // Close child windows; unsubscribe handlers first so they don't fire mid-shutdown.
        if (_fanFlyout != null)
        {
            try { _fanFlyout.Close(); } catch { /* ignore */ }
            _fanFlyout = null;
        }
        if (_settingsWindow != null)
        {
            _settingsWindow.Closed -= OnSettingsWindowClosed;
            try { _settingsWindow.Close(); } catch { /* ignore */ }
            _settingsWindow = null;
        }

        if (_theme != null)
        {
            _theme.ThemeChanged -= OnThemeChanged;
            _theme.Dispose();
            _theme = null;
        }

        if (_trayIconManager != null)
        {
            _trayIconManager.LeftMouseDown -= OnTrayLeftMouseDown;
            _trayIconManager.LeftClick -= OnTrayLeftClick;
            _trayIconManager.LeftDoubleClick -= OnTrayLeftDoubleClick;
            _trayIconManager.RightClick -= OnTrayRightClick;
            _trayIconManager.RefreshNeeded -= RequestTrayRefresh;
            _trayIconManager.BalloonClicked -= OnUpdateBalloonClicked;
            _trayIconManager.Dispose();
            _trayIconManager = null;
        }

        if (_trayIconRenderer != null)
        {
            try { _trayIconRenderer.Dispose(); } catch { /* ignore */ }
            _trayIconRenderer = null;
        }

        _contextMenu = null;

        WPFLog.Log("App.ExitApplication: clean exit");
        WPFLog.Flush();
        Shutdown(0);
    }
}
