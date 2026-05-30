using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FanControlTrayAppWPF.Localization;
using FanControlTrayAppWPF.Models;
using FanControlTrayAppWPF.WPF.Settings.Utils;
using CheckBox = System.Windows.Controls.CheckBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using UserControl = System.Windows.Controls.UserControl;

namespace FanControlTrayAppWPF.WPF.Settings.Pages;

public sealed class FanSettingsSlotEntry
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

public sealed class FanForceEntry : INotifyPropertyChanged
{
    private bool _isForcedNonFunctioning;

    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    public bool IsForcedNonFunctioning
    {
        get => _isForcedNonFunctioning;
        set
        {
            if (_isForcedNonFunctioning == value) return;
            _isForcedNonFunctioning = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

// Settings::Fan Properties page. Hosts defaults applied to newly-discovered fans plus
// per-live-fan tools for moving settings between physical fan slots and forcing a fan to
// display as non-functioning.
public partial class FanPropertiesPage : UserControl
{
    private const string NoneSentinel = "None";

    private readonly ObservableCollection<FanSettingsSlotEntry> _fanSettingsCards = [];
    private readonly ObservableCollection<FanForceEntry> _forcedFanRows = [];

    private AppSettings? _settings;
    private bool _suppressChangeEvents;
    private INotifyCollectionChanged? _subscribedFans;

    private SettingsDragController? _fanSettingsDrag;
    private SettingsDragController FanSettingsDrag => _fanSettingsDrag ??= new SettingsDragController(
        Window.GetWindow(this) ?? throw new InvalidOperationException("FanPropertiesPage requires a hosting Window"),
        FanSettingsSwapListPanel,
        () => _fanSettingsCards.Count,
        (s, t) => _fanSettingsCards.Move(s, t),
        fe => fe.DataContext is FanSettingsSlotEntry entry ? entry.Key : null);

    public FanPropertiesPage()
    {
        InitializeComponent();
        FanSettingsSwapListPanel.ItemsSource = _fanSettingsCards;
        ForcedNonFunctioningFanList.ItemsSource = _forcedFanRows;
    }

    public void LoadFromSettings(AppSettings settings)
    {
        _settings = settings;
        _suppressChangeEvents = true;
        try
        {
            DefaultJumpstartDutyCycleBox.Value = settings.DefaultJumpstartDutyCycle;
            DefaultDeltaMaxDutyCycleBox.Value = settings.DefaultDeltaMaxDutyCycle;
            RepopulateCurveDropdown(settings.DefaultAssignedCurve);
            SubscribeToLiveFans();
            PopulateLiveFanSections();
        }
        finally
        {
            _suppressChangeEvents = false;
        }

        // Wire spinner change events after seeding so the initial Value sets above don't fire
        // SaveAndNotify. Detach first so re-entry from a later LoadFromSettings doesn't stack.
        DefaultJumpstartDutyCycleBox.ValueChanged -= OnJumpstartChanged;
        DefaultJumpstartDutyCycleBox.ValueChanged += OnJumpstartChanged;
        DefaultDeltaMaxDutyCycleBox.ValueChanged -= OnDeltaMaxChanged;
        DefaultDeltaMaxDutyCycleBox.ValueChanged += OnDeltaMaxChanged;
    }

    public void RefreshOnShow()
    {
        // Curve list and live fans may have changed since the page last rendered.
        if (_settings == null) return;
        _suppressChangeEvents = true;
        try
        {
            RepopulateCurveDropdown(_settings.DefaultAssignedCurve);
            SubscribeToLiveFans();
            PopulateLiveFanSections();
        }
        finally { _suppressChangeEvents = false; }
    }

    // Build the dropdown from the static Curve.Curves registry plus a "None" sentinel at top.
    private void RepopulateCurveDropdown(string selectedName)
    {
        DefaultAssignedCurveCombo.Items.Clear();
        ComboBoxItem none = new() { Content = NoneSentinel, Tag = NoneSentinel };
        DefaultAssignedCurveCombo.Items.Add(none);

        foreach (Curve curve in Curve.Curves.Values.OrderBy(c => c.CurveName, StringComparer.OrdinalIgnoreCase))
        {
            ComboBoxItem item = new() { Content = curve.CurveName, Tag = curve.CurveName };
            DefaultAssignedCurveCombo.Items.Add(item);
        }

        string target = string.IsNullOrEmpty(selectedName) ? NoneSentinel : selectedName;
        foreach (object o in DefaultAssignedCurveCombo.Items)
        {
            if (o is ComboBoxItem item && string.Equals(item.Tag as string, target, StringComparison.OrdinalIgnoreCase))
            {
                DefaultAssignedCurveCombo.SelectedItem = item;
                return;
            }
        }
        DefaultAssignedCurveCombo.SelectedItem = none;
    }

    private void SubscribeToLiveFans()
    {
        if (_subscribedFans != null) _subscribedFans.CollectionChanged -= OnLiveFansChanged;

        _subscribedFans = AppServices.LHMService?.Fans;
        if (_subscribedFans != null) _subscribedFans.CollectionChanged += OnLiveFansChanged;
    }

    private void OnLiveFansChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_fanSettingsDrag?.IsDragging == true) _fanSettingsDrag.CancelDrag();
            bool wasSuppressed = _suppressChangeEvents;
            _suppressChangeEvents = true;
            try { PopulateLiveFanSections(); }
            finally { _suppressChangeEvents = wasSuppressed; }
        }));
    }

    private void PopulateLiveFanSections()
    {
        List<Fan> fans = GetLiveFans();
        _fanSettingsCards.Clear();
        _forcedFanRows.Clear();

        List<string> targetLabels = new(fans.Count);
        for (int i = 0; i < fans.Count; i++)
        {
            Fan fan = fans[i];
            string key = GetFanKey(fan, i);
            string name = GetFanDisplayName(fan);

            targetLabels.Add(GetFanTargetLabel(fan, name));
            _fanSettingsCards.Add(new FanSettingsSlotEntry
            {
                Key = key,
                DisplayName = name,
                Detail = fan.ControllerDisplayLabel,
            });

            bool forced = fan.ForcedNonFunctioning;
            if (forced) fan.CurrentState = FanState.Detached;
            _forcedFanRows.Add(new FanForceEntry
            {
                Key = key,
                DisplayName = name,
                Description = string.Format(
                    LocalizationManager.Instance["Settings_FanProperties_NonFunctioning_DescriptionFormat"],
                    fan.ControllerDisplayLabel),
                IsForcedNonFunctioning = forced,
            });
        }

        FanTargetLabels.ItemsSource = targetLabels;
        bool hasFans = fans.Count > 0;
        FanReassignGrid.Visibility = hasFans ? Visibility.Visible : Visibility.Collapsed;
        FanReassignEmptyText.Visibility = hasFans ? Visibility.Collapsed : Visibility.Visible;
        ForcedNonFunctioningFanList.Visibility = hasFans ? Visibility.Visible : Visibility.Collapsed;
        ForcedNonFunctioningEmptyText.Visibility = hasFans ? Visibility.Collapsed : Visibility.Visible;
        ApplyFanSettingSwapsButton.IsEnabled = fans.Count > 1;
    }

    private static List<Fan> GetLiveFans() => AppServices.LHMService?.Fans.ToList() ?? [];

    private static string GetFanKey(Fan fan, int index)
    {
        if (!string.IsNullOrWhiteSpace(fan.DataSourceKey)) return fan.DataSourceKey;
        string fallback = $"{fan.ControllerModel}.{fan.ControlsName}.{fan.FansName}";
        return string.IsNullOrWhiteSpace(fallback.Replace(".", string.Empty)) ? $"index:{index}" : fallback;
    }

    private static string GetFanDisplayName(Fan fan) =>
        string.IsNullOrWhiteSpace(fan.DisplayName) ? fan.FansName : fan.DisplayName;

    private static string GetFanTargetLabel(Fan fan, string displayName)
    {
        if (string.IsNullOrWhiteSpace(fan.ControllerModel)) return displayName;
        return $"{displayName} ({fan.ControllerModel})";
    }

    private void OnJumpstartChanged(object? sender, int newValue)
    {
        if (_suppressChangeEvents) return;
        if (_settings == null) return;
        _settings.DefaultJumpstartDutyCycle = newValue;
        SaveAndNotify();
    }

    private void OnDeltaMaxChanged(object? sender, int newValue)
    {
        if (_suppressChangeEvents) return;
        if (_settings == null) return;
        _settings.DefaultDeltaMaxDutyCycle = newValue;
        SaveAndNotify();
    }

    private void DefaultAssignedCurve_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressChangeEvents) return;
        if (_settings == null) return;
        if (DefaultAssignedCurveCombo.SelectedItem is not ComboBoxItem item) return;
        _settings.DefaultAssignedCurve = item.Tag as string ?? NoneSentinel;
        SaveAndNotify();
    }

    private void FanSettingsCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => FanSettingsDrag.OnGripperMouseDown(sender, e);

    private void FanSettingsCard_PreviewMouseMove(object sender, MouseEventArgs e)
        => FanSettingsDrag.OnGripperMouseMove(sender, e);

    private void FanSettingsCard_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FanSettingsSlotEntry entry }) return;
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key is not (Key.Up or Key.Down)) return;

        int idx = _fanSettingsCards.IndexOf(entry);
        int target = e.Key == Key.Up ? idx - 1 : idx + 1;
        if (idx >= 0 && target >= 0 && target < _fanSettingsCards.Count)
        {
            _fanSettingsCards.Move(idx, target);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (FanSettingsSwapListPanel.ItemContainerGenerator.ContainerFromItem(entry)
                    is FrameworkElement container)
                {
                    FindNamedDescendant<Border>(container, "DragCardContent")?.Focus();
                }
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        e.Handled = true;
    }

    private static T? FindNamedDescendant<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T typed && typed.Name == name) return typed;

            T? found = FindNamedDescendant<T>(child, name);
            if (found != null) return found;
        }
        return null;
    }

    private void ApplyFanSettingSwaps_Click(object sender, RoutedEventArgs e)
    {
        List<Fan> fans = GetLiveFans();
        int count = fans.Count;
        if (count < 2 || _fanSettingsCards.Count != count) return;

        Dictionary<string, FanUserSettings> snapshots = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string key = GetFanKey(fans[i], i);
            snapshots[key] = fans[i].SnapshotUserSettings();
        }

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (FanSettingsSlotEntry entry in _fanSettingsCards)
        {
            if (!snapshots.ContainsKey(entry.Key) || !seen.Add(entry.Key)) return;
        }

        for (int i = 0; i < count; i++)
        {
            Fan target = fans[i];
            FanSettingsSlotEntry sourceEntry = _fanSettingsCards[i];
            target.ApplyUserSettings(snapshots[sourceEntry.Key]);
        }

        AppServices.LHMService?.PersistLiveState(save: false);
        SaveAndNotify();
        PopulateLiveFanSections();
    }

    private void ForcedNonFunctioning_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressChangeEvents) return;
        if (sender is not FrameworkElement { DataContext: FanForceEntry entry }) return;

        bool forced = sender is CheckBox { IsChecked: true };
        entry.IsForcedNonFunctioning = forced;

        List<Fan> fans = GetLiveFans();
        for (int i = 0; i < fans.Count; i++)
        {
            if (!string.Equals(GetFanKey(fans[i], i), entry.Key, StringComparison.OrdinalIgnoreCase)) continue;
            fans[i].ForcedNonFunctioning = forced;
            fans[i].CurrentState = forced || (fans[i].CurrentDutyCycle > 0.001 && fans[i].CurrentRPM <= 0)
                ? FanState.Detached
                : FanState.Normal;
            break;
        }

        AppServices.LHMService?.PersistLiveState(save: false);
        SaveAndNotify();
    }

    private void SaveAndNotify()
    {
        if (_settings == null) return;
        _settings.Save();
        _settings.RaiseChanged();
    }

}
