using System.Windows;
using FanControlTrayAppWPF.Models;
using FanControlTrayAppWPF.WPF.Settings.Utils;
using UserControl = System.Windows.Controls.UserControl;

namespace FanControlTrayAppWPF.WPF.Settings.Pages;

/// <summary>
/// Flyout settings page. Hosts the toggles that gate flyout behavior - shipped here as a
/// minimal scaffold (Restore-undocked-on-startup + Allow-undock) that fork apps with an actual
/// flyout window can extend with visibility, layout, and per-flyout interaction settings.
/// The shell calls <see cref="LoadFromSettings"/> after construction to inject AppSettings and
/// seed control values. Generic Tag-based mutations route through <see cref="SettingsBindings"/>.
/// </summary>
public partial class FlyoutPage : UserControl
{
    private AppSettings? _settings;
    private bool _suppressChangeEvents;

    public FlyoutPage() => InitializeComponent();

    public void LoadFromSettings(AppSettings settings)
    {
        _settings = settings;
        _suppressChangeEvents = true;
        try
        {
            RestoreFlyoutUndockedOnStartupToggle.IsChecked = settings.RestoreFlyoutUndockedOnStartup;
            AllowFlyoutUndockToggle.IsChecked = settings.AllowFlyoutUndock;
        }
        finally
        {
            _suppressChangeEvents = false;
        }
    }

    private void BoolToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        SettingsBindings.HandleBoolToggle(sender, _settings, SaveAndNotify, () => _suppressChangeEvents);
    }

    private void SaveAndNotify() => SettingsBindings.SaveAndNotify(_settings);
}
