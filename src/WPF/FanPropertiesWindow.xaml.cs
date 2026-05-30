using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using FanControlTrayAppWPF.Interop;
using FanControlTrayAppWPF.Models;
using FanControlTrayAppWPF.Visuals;
using ComboBox = System.Windows.Controls.ComboBox;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace FanControlTrayAppWPF.WPF;

public partial class FanPropertiesWindow : Window, INotifyPropertyChanged
{
    private readonly AppSettings _settings;
    private HwndSource? _hwndSource;
    private bool _forceClose;
    private bool _isPinned;

    public Fan Fan { get; }

    public bool IsPinned
    {
        get => _isPinned;
        private set => SetPinned(value);
    }

    public string PinGlyph => IsPinned ? GlyphCatalog.PINNED : GlyphCatalog.PIN;

    public event PropertyChangedEventHandler? PropertyChanged;

    public FanPropertiesWindow(Fan fan, AppSettings settings)
    {
        Fan = fan;
        _settings = settings;
        InitializeComponent();

        DataContext = this;
        UpdatePinButtonGlyph();
        LoadFromFan();
        ApplyOuterCornerRadius();

        Fan.PropertyChanged += OnFanPropertyChanged;
        _settings.Changed += OnSettingsChanged;
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    public bool HasFocus()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        return hwnd != IntPtr.Zero && hwnd == User32.GetForegroundWindow();
    }

    public bool RequestClose()
    {
        if (IsPinned)
        {
            if (IsVisible) Activate();
            return false;
        }

        Close();
        return true;
    }

    public void ForceClose()
    {
        _forceClose = true;
        try
        {
            Close();
        }
        catch
        {
            // non atomic close can break in-flight behavior. fix later.
        }
    }

    private void LoadFromFan()
    {
        UpdateTitle();
        FanIdText.Text = string.IsNullOrWhiteSpace(Fan.DataSourceKey) ? Fan.FansName : Fan.DataSourceKey;
        FanIdText.ToolTip = FanIdText.Text;
        SensorControllerText.Text = Fan.ControllerDisplayLabel;
        SensorControllerText.ToolTip = $"{Fan.FansName} - {Fan.ControllerModel}";

        NameBox.Text = Fan.UserDefinedName;
        PopulateGroupCombo();
        PopulateCurveCombo();

        SelectComboByTag(GroupCombo, Fan.Group ?? string.Empty);
        SelectComboByTag(CurveCombo, GetEffectiveCurveName(Fan));

        DetachedModeRadio.IsChecked = Fan.ForcedNonFunctioning;
        CurveModeRadio.IsChecked = !Fan.ForcedNonFunctioning && Fan.CurrentControlMode == FanControlMode.Curve;
        ManualModeRadio.IsChecked = !Fan.ForcedNonFunctioning && Fan.CurrentControlMode == FanControlMode.Manual;

        JumpstartBox.Value = Fan.StartupSpeed;
        ClampHighBox.Value = Fan.ClampHigh;
        ClampLowBox.Value = Fan.ClampLow;
        WarnLowBox.Value = Fan.WarnLow;
        WarnHighBox.Value = Fan.WarnHigh;
        DeltaMaxBox.Value = Fan.DeltaMax;
        OffsetBox.Value = Fan.Offset;
    }

    private void PopulateGroupCombo()
    {
        GroupCombo.Items.Clear();
        GroupCombo.Items.Add(new ComboBoxItem { Content = "None", Tag = string.Empty });

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (FanGroup group in _settings.FanGroups
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .OrderBy(g => g.DisplayOrder)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!names.Add(group.Name)) continue;
            GroupCombo.Items.Add(new ComboBoxItem { Content = group.Name, Tag = group.Name });
        }

        foreach (FanGroup group in FanGroup.FanGroups.Values
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .OrderBy(g => g.DisplayOrder)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!names.Add(group.Name)) continue;
            GroupCombo.Items.Add(new ComboBoxItem { Content = group.Name, Tag = group.Name });
        }

        if (!string.IsNullOrWhiteSpace(Fan.Group) && names.Add(Fan.Group))
            GroupCombo.Items.Add(new ComboBoxItem { Content = Fan.Group, Tag = Fan.Group });
    }

    private void PopulateCurveCombo()
    {
        CurveCombo.Items.Clear();
        CurveCombo.Items.Add(new ComboBoxItem { Content = "None", Tag = string.Empty });

        foreach (Curve curve in Curve.Curves.Values
            .Where(c => !string.IsNullOrWhiteSpace(c.CurveName))
            .OrderBy(c => c.CurveName, StringComparer.OrdinalIgnoreCase))
        {
            CurveCombo.Items.Add(new ComboBoxItem { Content = curve.CurveName, Tag = curve.CurveName });
        }

        string effectiveCurve = GetEffectiveCurveName(Fan);
        if (!string.IsNullOrWhiteSpace(effectiveCurve) && Curve.Find(effectiveCurve) == null)
            CurveCombo.Items.Add(new ComboBoxItem { Content = effectiveCurve, Tag = effectiveCurve });
    }

    private static string GetEffectiveCurveName(Fan fan)
    {
        if (!string.IsNullOrWhiteSpace(fan.Group) && fan.AssignedGroup is { } group)
            return group.AssignedCurveName ?? string.Empty;

        return fan.AssignedCurveName ?? string.Empty;
    }

    private static void SelectComboByTag(ComboBox combo, string? tag)
    {
        string normalized = tag ?? string.Empty;
        foreach (object item in combo.Items)
        {
            if (item is not ComboBoxItem comboItem) continue;
            string itemTag = comboItem.Tag as string ?? string.Empty;
            if (!string.Equals(itemTag, normalized, StringComparison.OrdinalIgnoreCase)) continue;

            combo.SelectedItem = comboItem;
            return;
        }

        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private string SelectedGroupName =>
        GroupCombo.SelectedItem is ComboBoxItem item ? item.Tag as string ?? string.Empty : string.Empty;

    private string SelectedCurveName =>
        CurveCombo.SelectedItem is ComboBoxItem item ? item.Tag as string ?? string.Empty : string.Empty;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ApplyControlsToFan();
        PersistAndNotify();
        LoadFromFan();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        NameBox.Text = string.Empty;
        SelectComboByTag(GroupCombo, string.Empty);

        string defaultCurve = NormalizeCurveName(_settings.DefaultAssignedCurve);
        SelectComboByTag(CurveCombo, defaultCurve);
        CurveModeRadio.IsChecked = !string.IsNullOrEmpty(defaultCurve);
        ManualModeRadio.IsChecked = string.IsNullOrEmpty(defaultCurve);
        DetachedModeRadio.IsChecked = false;

        JumpstartBox.Value = _settings.DefaultJumpstartDutyCycle;
        ClampHighBox.Value = 100;
        ClampLowBox.Value = 0;
        WarnLowBox.Value = 0;
        WarnHighBox.Value = 100;
        DeltaMaxBox.Value = _settings.DefaultDeltaMaxDutyCycle;
        OffsetBox.Value = 0;

        ApplyControlsToFan();
        PersistAndNotify();
        LoadFromFan();
    }

    private void ApplyControlsToFan()
    {
        string groupName = SelectedGroupName;
        string curveName = SelectedCurveName;
        int clampLow = Math.Min(ClampLowBox.Value, ClampHighBox.Value);
        int clampHigh = Math.Max(ClampLowBox.Value, ClampHighBox.Value);
        int warnLow = Math.Min(WarnLowBox.Value, WarnHighBox.Value);
        int warnHigh = Math.Max(WarnLowBox.Value, WarnHighBox.Value);

        Fan.UserDefinedName = NameBox.Text.Trim();
        Fan.Group = string.IsNullOrWhiteSpace(groupName) ? null : groupName;
        Fan.StartupSpeed = JumpstartBox.Value;
        Fan.ClampLow = clampLow;
        Fan.ClampHigh = clampHigh;
        Fan.WarnLow = warnLow;
        Fan.WarnHigh = warnHigh;
        Fan.DeltaMax = DeltaMaxBox.Value;
        Fan.Offset = OffsetBox.Value;

        if (DetachedModeRadio.IsChecked == true)
        {
            Fan.ForcedNonFunctioning = true;
        }
        else
        {
            Fan.ForcedNonFunctioning = false;
            Fan.CurrentControlMode = CurveModeRadio.IsChecked == true
                ? FanControlMode.Curve
                : FanControlMode.Manual;
        }

        ApplyCurveSelection(curveName);
    }

    private void ApplyCurveSelection(string curveName)
    {
        if (!string.IsNullOrWhiteSpace(Fan.Group) && FanGroup.Find(Fan.Group) is { } group)
        {
            group.AssignedCurveName = curveName;
            FanGroup.Register(group);
            return;
        }

        Fan.AssignedCurveName = curveName;
    }

    private void PersistAndNotify()
    {
        AppServices.LHMService?.PersistLiveState(save: false);
        _settings.SyncFanControlRegistriesForSave();
        _settings.Save();
        _settings.RaiseChanged();
    }

    private static string NormalizeCurveName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        return string.Equals(name, "None", StringComparison.OrdinalIgnoreCase) ? string.Empty : name;
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        SetPinned(!_isPinned);
        e.Handled = true;
    }

    private void SetPinned(bool value)
    {
        if (_isPinned == value) return;
        _isPinned = value;
        UpdatePinButtonGlyph();
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(PinGlyph));
    }

    private void UpdatePinButtonGlyph()
    {
        if (PinButton == null) return;
        PinButton.Content = PinGlyph;
        if (PinToolTipText != null)
            PinToolTipText.Text = IsPinned ? "Unpin" : "Pin";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => RequestClose();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        if (IsInsideElement(e.OriginalSource as DependencyObject, PinButton)
            || IsInsideElement(e.OriginalSource as DependencyObject, CloseButton))
            return;

        try { DragMove(); }
        catch (InvalidOperationException) { }
    }

    private static bool IsInsideElement(DependencyObject? source, DependencyObject target)
    {
        while (source != null)
        {
            if (ReferenceEquals(source, target)) return true;
            source = GetTreeParent(source);
        }
        return false;
    }

    private static DependencyObject? GetTreeParent(DependencyObject source) =>
        source is Visual or Visual3D
            ? VisualTreeHelper.GetParent(source)
            : LogicalTreeHelper.GetParent(source);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forceClose && IsPinned)
        {
            e.Cancel = true;
            if (!IsVisible) Show();
            Activate();
            return;
        }

        base.OnClosing(e);
    }

    private void OnFanPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(Fan.DisplayName)
            || e.PropertyName == nameof(Fan.UserDefinedName))
        {
            Dispatcher.BeginInvoke(UpdateTitle);
        }
    }

    private void OnSettingsChanged() => Dispatcher.BeginInvoke(ApplyOuterCornerRadius);

    private void UpdateTitle()
    {
        string title = $"Fan Properties: {Fan.DisplayName}";
        Title = title;
        TitleText.Text = title;
    }

    private void ApplyOuterCornerRadius()
    {
        double r = _settings.EnableRoundedCorners ? 8 : 0;
        CornerRadius radius = new(r);

        RootBorder.CornerRadius = radius;
        ApplyDwmRoundedCorners();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        ApplyDwmDarkMode();
        ApplyDwmRoundedCorners();

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WindowProcHook);
    }

    private IntPtr WindowProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == User32.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(User32.MA_ACTIVATE);
        }
        return IntPtr.Zero;
    }

    private void ApplyDwmDarkMode()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            bool isLight = _settings.ThemeMode switch
            {
                Models.ThemeMode.Light => true,
                Models.ThemeMode.Dark => false,
                _ => AppServices.Theme?.IsLightTheme ?? false,
            };
            int value = isLight ? 0 : 1;
            DWMAPI.DwmSetWindowAttribute(hwnd, DWMAPI.DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
        }
        catch
        {
            // DWM calls are best-effort.
        }
    }

    private void ApplyDwmRoundedCorners()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int value = _settings.EnableRoundedCorners ? DWMAPI.DWMWCP_ROUND : DWMAPI.DWMWCP_DONOTROUND;
            DWMAPI.DwmSetWindowAttribute(hwnd, DWMAPI.DWMWA_WINDOW_CORNER_PREFERENCE, ref value, sizeof(int));
        }
        catch
        {
            // DWM calls are best-effort.
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WindowProcHook);
            _hwndSource = null;
        }

        Fan.PropertyChanged -= OnFanPropertyChanged;
        _settings.Changed -= OnSettingsChanged;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
