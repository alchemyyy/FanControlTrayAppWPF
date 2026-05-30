using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FanControlTrayAppWPF.Interop;
using FanControlTrayAppWPF.Localization;
using FanControlTrayAppWPF.Models;
using FanControlTrayAppWPF.Services;
using FanControlTrayAppWPF.Visuals;
using FanControlTrayAppWPF.WPF.Settings.Utils;
using FanControlTrayAppWPF.WPF.Utils;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Panel = System.Windows.Controls.Panel;
using Point = System.Windows.Point;
using TextBox = System.Windows.Controls.TextBox;

namespace FanControlTrayAppWPF.WPF;

// Cell host window for FanControlTrayAppWPF. Lifecycle ported from VolumeFlyout: docked-by-default,
// auto-hide on focus loss (deferred so the SettingsWindow can pull focus without dismissing the
// flyout mid-handoff), undock toggle that switches between tray-anchored and free-floating modes.
//
// Drag mechanics:
//   * Undock button: PreviewMouseDown captures and arms the helper; PreviewMouseMove repositions
//     (with snap-to-docked-corner inside the snap zone); PreviewMouseUp commits.
//   * Root card background: only active when already undocked, so a click on the card chrome
//     doesn't unexpectedly drag a docked flyout.
//
// Cell building: groups by Fan.Group, ungrouped fans get their own cells, and group cells share
// the same top-level order space as standalone fan cells.
public partial class FanFlyout : Window, INotifyPropertyChanged
{
    private const double DragThreshold = 4;
    private const double SnapTolerancePercent = 0.02;
    private const double EdgePadding = 8;
    private const double FanPropertiesGap = 2;
    private const int FanPropertiesRowsPerColumn = 2;
    private const string NewGroupBaseName = "New_Fan_Group";

    private readonly LHMService? _lhmService;
    private readonly AppSettings? _appSettings;
    private readonly ObservableCollection<FanFlyoutCell> _cells = [];
    private readonly ReadOnlyObservableCollection<FanFlyoutCell> _cellsReadOnly;
    private readonly List<string> _groupNames = [];
    private readonly Dictionary<string, FanGroup> _groupSettingsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Fan, FanPropertiesWindow> _fanPropertiesWindows = new();
    private readonly List<Fan> _fanPropertiesOrder = [];
    private readonly HashSet<Fan> _subscribedFans = [];
    private readonly WindowDragHelper _dragHelper;

    private bool _isUndocked;
    private bool _showNonFunctioningFans = true;
    private bool _undockButtonDragOccurred;
    private bool _isDraggingFromBackground;
    private bool _isFanCardDragging;
    private bool _isGroupCardDragging;
    private bool _suppressFanRebuild;
    private Point? _fanDragStartPoint;
    private Fan? _fanDragCandidate;
    private FrameworkElement? _fanDragCandidateRoot;
    private Fan? _draggedFan;
    private DragGhostAdorner? _fanDragGhost;
    private FrameworkElement? _fanDragGhostSource;
    private double _fanDragGhostY;
    private UIElement? _fanDragSlotCover;
    private UIElement? _fanDragDropSlotCover;
    private FanDragTarget[] _fanDragTargets = [];
    private FanDropCell[] _fanDropCells = [];
    private List<FanFlyoutCell> _fanDragOriginalCells = [];
    private FanDropTarget? _fanDragPreviewTarget;
    private int _fanDragSourceIndex = -1;
    private string? _fanDragSourceGroupName;
    private double _fanDragSourceTop;
    private double _fanDragSourceHeight;
    private double _fanDragPointerOffsetY;
    private Point? _groupDragStartPoint;
    private FanFlyoutCell? _groupDragCandidate;
    private FrameworkElement? _groupDragCandidateRoot;
    private FanFlyoutCell? _draggedGroupCell;
    private DragGhostAdorner? _groupDragGhost;
    private FrameworkElement? _groupDragGhostSource;
    private double _groupDragGhostY;
    private UIElement? _groupDragSlotCover;
    private CellDragTarget[] _groupDragTargets = [];
    private List<FanFlyoutCell> _groupDragOriginalCells = [];
    private int _groupDragSourceIndex = -1;
    private int _groupDragCurrentIndex = -1;
    private double _groupDragSourceHeight;
    private double _groupDragPointerOffsetY;
    private TaskCompletionSource<bool>? _confirmDialogTcs;
    private int? _lastRequestedProfile;
    private double _dockedLeft;
    private double _dockedTop;

    public ReadOnlyObservableCollection<FanFlyoutCell> Cells => _cellsReadOnly;
    public bool HasCells => _cells.Count > 0;
    public Visibility EmptyStateVisibility => HasCells ? Visibility.Collapsed : Visibility.Visible;
    public bool ShowNonFunctioningFans => _showNonFunctioningFans;
    public string NonFunctioningFansGlyph => _showNonFunctioningFans ? GlyphCatalog.VIEW : GlyphCatalog.HIDE;
    public int? LastRequestedProfile => _lastRequestedProfile;
    public bool IsProfile1Selected => SelectedFanProfileIndex == 0;
    public bool IsProfile2Selected => SelectedFanProfileIndex == 1;
    public bool IsProfile3Selected => SelectedFanProfileIndex == 2;

    private int SelectedFanProfileIndex =>
        Math.Clamp(_appSettings?.SelectedFanProfileIndex ?? 0, 0, 2);

    public bool IsUndocked
    {
        get => _isUndocked;
        private set
        {
            if (_isUndocked == value) return;
            _isUndocked = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? FlyoutDeactivated;

    public FanFlyout() : this(null, null) { }

    public FanFlyout(LHMService? lhmService, AppSettings? appSettings)
    {
        _lhmService = lhmService;
        _appSettings = appSettings;
        _showNonFunctioningFans = appSettings?.ShowNonFunctioningFans ?? true;
        _cellsReadOnly = new ReadOnlyObservableCollection<FanFlyoutCell>(_cells);
        _dragHelper = new WindowDragHelper(this);
        InitializeComponent();
        if (Resources[GlyphCatalog.GROUP_ADD] is ImageBrush groupAddBrush)
            groupAddBrush.ImageSource = GroupAddIconRenderer.RenderBitmap(64, Colors.White);

        RootCardContent.SizeChanged += RootCardContent_SizeChanged;
        DependencyPropertyDescriptor.FromProperty(Border.CornerRadiusProperty, typeof(Border))
            ?.AddValueChanged(RootCard, RootCardCornerRadiusChanged);
        LocationChanged += (_, _) => PositionFanPropertiesWindows();
        LoadGroupCatalog();
        _appSettings?.EnsureFanProfileCount(3);

        // Restore undocked state only when every gate agrees: master switch is on, a saved
        // position exists, AND the user asked us to restore on startup. Three-way and is the
        // same check VolumeFlyout uses so the feature behaves identically.
        IsUndocked = _appSettings is
        {
            FlyoutUndocked: true,
            FlyoutHasSavedPosition: true,
            AllowFlyoutUndock: true,
            RestoreFlyoutUndockedOnStartup: true,
        };

        if (_lhmService != null)
        {
            ((INotifyCollectionChanged)_lhmService.Fans).CollectionChanged += OnFansChanged;
            WireFanPropertySubscriptions();
            RebuildCells();
        }
    }

    // Shows the flyout at the docked corner (or saved undocked position) and takes focus so the
    // first WM_KILLFOCUS event auto-dismisses when the user clicks anywhere else.
    public new void Show()
    {
        ApplyWorkAreaMaxHeight();
        base.Show();
        UpdateLayout();
        PositionNearTray();
        ShowPinnedFanPropertiesWindows();
        Activate();
        Focus();
    }

    public new void Hide()
    {
        CancelFanCardDrag();
        CancelGroupCardDrag();
        CancelConfirmOverlay();
        HideFanPropertiesWindowsForFlyoutHide();
        base.Hide();
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        CommitActiveInlineEditForOutsideClick(e.OriginalSource as DependencyObject);
        base.OnPreviewMouseDown(e);
    }

    // VolumeFlyout deferred-hide pattern: on Deactivated, if no SettingsWindow is in play OR the
    // SettingsWindow doesn't end up with focus, dismiss the flyout. Undocked stays open across
    // focus loss - user dismisses it by explicit redock.
    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_isUndocked) return;

        List<Window> keepAliveWindows = [];
        foreach (Window window in Application.Current.Windows)
            if (IsFlyoutKeepAliveWindow(window)) keepAliveWindows.Add(window);

        if (keepAliveWindows.Count == 0)
        {
            HideAndNotify();
            return;
        }

        if (keepAliveWindows.Any(WindowHasForegroundFocus)) return;

        // Race against a focus transition that hasn't completed yet (a companion just spawned). If
        // a companion gets focus inside the Input-priority dispatcher tick, stay open; otherwise hide.
        bool keep = false;
        EventHandler? onActivated = null;
        onActivated = (_, _) =>
        {
            keep = true;
        };
        foreach (Window window in keepAliveWindows)
            window.Activated += onActivated;

        Dispatcher.BeginInvoke(() =>
        {
            foreach (Window window in keepAliveWindows)
                window.Activated -= onActivated;
            if (keep || keepAliveWindows.Any(WindowHasForegroundFocus)) return;
            HideAndNotify();
        }, DispatcherPriority.Input);
    }

    private static bool IsFlyoutKeepAliveWindow(Window window) =>
        window is SettingsWindow or FanPropertiesWindow;

    private static bool WindowHasForegroundFocus(Window window) => window switch
    {
        SettingsWindow settings => settings.HasFocus(),
        FanPropertiesWindow properties => properties.HasFocus(),
        _ => false,
    };

    private void HideAndNotify()
    {
        Hide();
        FlyoutDeactivated?.Invoke();
    }

    private void ApplyWorkAreaMaxHeight()
    {
        MaxHeight = SystemParameters.WorkArea.Height - 2 * EdgePadding;
    }

    public void PositionNearTray()
    {
        Rect workArea = SystemParameters.WorkArea;
        _dockedLeft = workArea.Right - Width - EdgePadding;
        _dockedTop = workArea.Bottom - ActualHeight - EdgePadding;

        double targetLeft;
        double targetTop;
        if (_isUndocked && _appSettings?.FlyoutHasSavedPosition == true)
        {
            targetLeft = _appSettings.FlyoutLeft;
            targetTop = _appSettings.FlyoutTop;
        }
        else
        {
            targetLeft = _dockedLeft;
            targetTop = _dockedTop;
        }

        Left = targetLeft;
        Top = ClampTopForCriticalElement(targetTop, SettingsButton, workArea, EdgePadding);
        PositionFanPropertiesWindows();
    }

    // Keeps the named child inside the work area even when the cell list grows taller than the
    // screen. Lower bound wins on conflict so the upper edge stays on-screen.
    private static double ClampTopForCriticalElement(double proposedTop, FrameworkElement critical,
        Rect workArea, double padding)
    {
        if (critical == null || !critical.IsLoaded || critical.ActualHeight <= 0) return proposedTop;
        Point offset = critical.TranslatePoint(new Point(0, 0), critical.FindAncestorWindow() ?? critical);
        double criticalHeight = critical.ActualHeight;
        double minTopAllowed = workArea.Top + padding - offset.Y;
        double maxTopAllowed = workArea.Bottom - criticalHeight - padding - offset.Y;
        if (maxTopAllowed < minTopAllowed) maxTopAllowed = minTopAllowed;
        return Math.Clamp(proposedTop, minTopAllowed, maxTopAllowed);
    }

    private double CaptureDockedPosition()
    {
        Rect workArea = SystemParameters.WorkArea;
        _dockedLeft = workArea.Right - Width - EdgePadding;
        _dockedTop = workArea.Bottom - ActualHeight - EdgePadding;
        return Math.Min(workArea.Width, workArea.Height) * SnapTolerancePercent;
    }

    public void Redock()
    {
        IsUndocked = false;
        if (_appSettings != null)
        {
            _appSettings.FlyoutUndocked = false;
            _appSettings.Save();
        }
        PositionNearTray();
    }

    private void UndockToSavedPosition()
    {
        IsUndocked = true;
        if (_appSettings != null)
        {
            _appSettings.FlyoutUndocked = true;
            _appSettings.Save();
        }
        if (_appSettings?.FlyoutHasSavedPosition == true)
        {
            Left = _appSettings.FlyoutLeft;
            Top = _appSettings.FlyoutTop;
        }
    }

    private void SaveUndockedPosition()
    {
        if (_appSettings == null) return;
        _appSettings.FlyoutUndocked = true;
        _appSettings.FlyoutHasSavedPosition = true;
        _appSettings.FlyoutLeft = Left;
        _appSettings.FlyoutTop = Top;
        _appSettings.Save();
        IsUndocked = true;
    }

    private void OnFansChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        WireFanPropertySubscriptions();
        CloseFanPropertiesForMissingFans();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    // Naive full rebuild on every change. A later pass should diff to preserve scroll position.
    private void RebuildCells()
    {
        if (_isFanCardDragging) CancelFanCardDrag();
        if (_isGroupCardDragging) CancelGroupCardDrag();

        _cells.Clear();
        if (_lhmService == null)
        {
            OnPropertyChanged(nameof(HasCells));
            OnPropertyChanged(nameof(EmptyStateVisibility));
            return;
        }

        List<Fan> visibleFans = [.. _lhmService.Fans.Where(IsFanVisibleInFlyout)];
        List<FanFlyoutCell> built = BuildCellsForVisualOrder(
            OrderFansForFlyout(visibleFans),
            fan => fan.Group);

        foreach (FanFlyoutCell cell in built) _cells.Add(cell);

        OnPropertyChanged(nameof(HasCells));
        OnPropertyChanged(nameof(EmptyStateVisibility));
    }

    private bool IsFanVisibleInFlyout(Fan fan) =>
        _showNonFunctioningFans || fan.CurrentState == FanState.Normal;

    private static List<Fan> OrderFansForFlyout(IEnumerable<Fan> fans) =>
        [.. fans
            .OrderBy(f => f.FlyoutDisplayOrder < 0 ? int.MaxValue : f.FlyoutDisplayOrder)
            .ThenBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase)];

    private List<FanFlyoutCell> BuildCellsForVisualOrder(
        IEnumerable<Fan> orderedFans,
        Func<Fan, string?> groupSelector)
    {
        Dictionary<string, List<Fan>> groups = new(StringComparer.OrdinalIgnoreCase);
        List<(Fan Fan, int Sequence)> ungrouped = [];
        Dictionary<string, int> groupFirstSequence = new(StringComparer.OrdinalIgnoreCase);
        int sequence = 0;

        foreach (Fan fan in orderedFans)
        {
            string? group = NormalizeGroupName(groupSelector(fan));
            if (group == null)
            {
                ungrouped.Add((fan, sequence++));
                continue;
            }

            if (!groupFirstSequence.ContainsKey(group))
                groupFirstSequence[group] = sequence;

            if (!groups.TryGetValue(group, out List<Fan>? list))
            {
                list = [];
                groups[group] = list;
            }
            list.Add(fan);
            sequence++;
        }

        List<(FanFlyoutCell Cell, int Order, int Sequence, string Tie)> slots = [];
        for (int groupIndex = 0; groupIndex < _groupNames.Count; groupIndex++)
        {
            string groupName = _groupNames[groupIndex];
            groups.TryGetValue(groupName, out List<Fan>? fansInGroup);
            FanGroup group = GetOrCreateGroupSettings(groupName);
            int slotSequence = groupFirstSequence.TryGetValue(groupName, out int firstSequence) ? firstSequence : groupIndex;
            slots.Add((
                new FanFlyoutCell(group, fansInGroup ?? []),
                NormalizeDisplayOrder(group.DisplayOrder),
                slotSequence,
                groupName));
            if (fansInGroup != null) groups.Remove(groupName);
        }

        foreach (KeyValuePair<string, List<Fan>> kv in groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            FanGroup group = GetOrCreateGroupSettings(kv.Key);
            int slotSequence = groupFirstSequence.TryGetValue(kv.Key, out int firstSequence) ? firstSequence : sequence++;
            slots.Add((
                new FanFlyoutCell(group, kv.Value),
                NormalizeDisplayOrder(group.DisplayOrder),
                slotSequence,
                kv.Key));
        }

        foreach ((Fan fan, int fanSequence) in ungrouped)
            slots.Add((
                new FanFlyoutCell(null, [fan]),
                NormalizeDisplayOrder(fan.FlyoutDisplayOrder),
                fanSequence,
                fan.DisplayName));

        return [.. slots
            .OrderBy(s => s.Order)
            .ThenBy(s => s.Sequence)
            .ThenBy(s => s.Tie, StringComparer.OrdinalIgnoreCase)
            .Select(s => s.Cell)];
    }

    private static int NormalizeDisplayOrder(int displayOrder) =>
        displayOrder < 0 ? int.MaxValue : displayOrder;

    private static string? NormalizeGroupName(string? groupName) =>
        string.IsNullOrWhiteSpace(groupName) ? null : groupName;

    private FanGroup GetOrCreateGroupSettings(string groupName)
    {
        if (_groupSettingsByName.TryGetValue(groupName, out FanGroup? group)) return group;
        if (FanGroup.Find(groupName) is { } registeredGroup)
        {
            _groupSettingsByName[groupName] = registeredGroup;
            return registeredGroup;
        }

        group = new FanGroup
        {
            Name = groupName,
            DisplayOrder = _groupNames.FindIndex(g => string.Equals(g, groupName, StringComparison.OrdinalIgnoreCase)),
        };
        if (group.DisplayOrder < 0) group.DisplayOrder = _groupSettingsByName.Count;
        _groupSettingsByName[groupName] = group;
        FanGroup.Register(group);
        return group;
    }

    private void WireFanPropertySubscriptions()
    {
        if (_lhmService == null) return;

        HashSet<Fan> liveFans = [.. _lhmService.Fans];
        foreach (Fan fan in _subscribedFans.ToArray())
        {
            if (liveFans.Contains(fan)) continue;
            fan.PropertyChanged -= OnFanPropertyChanged;
            _subscribedFans.Remove(fan);
        }

        foreach (Fan fan in liveFans)
        {
            if (!_subscribedFans.Add(fan)) continue;
            fan.PropertyChanged += OnFanPropertyChanged;
        }
    }

    private void OnFanPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Fan.Group)
            && e.PropertyName != nameof(Fan.CurrentState)
            && e.PropertyName != nameof(Fan.DisplayName)
            && e.PropertyName != nameof(Fan.FlyoutDisplayOrder)) return;
        if (_suppressFanRebuild) return;
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) app.OpenSettingsFromFlyout();
    }

    private void FanManagerButton_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) app.OpenSettingsFromFlyout(SettingsTab.FanProperties);
    }

    private void FanButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Fan fan }) return;
        ToggleFanPropertiesWindow(fan);
        e.Handled = true;
    }

    private void ToggleFanPropertiesWindow(Fan fan)
    {
        if (_fanPropertiesWindows.TryGetValue(fan, out FanPropertiesWindow? existing))
        {
            if (!existing.IsVisible)
            {
                existing.Show();
                PositionFanPropertiesWindows();
                existing.Activate();
                return;
            }

            if (!existing.RequestClose())
                existing.Activate();
            return;
        }

        AppSettings? settings = _appSettings ?? AppServices.Settings;
        if (settings == null) return;

        FanPropertiesWindow window = new(fan, settings)
        {
            Owner = this,
        };
        window.Closed += FanPropertiesWindow_Closed;
        window.Deactivated += FanPropertiesWindow_Deactivated;
        _fanPropertiesWindows[fan] = window;
        _fanPropertiesOrder.Add(fan);
        window.Show();
        PositionFanPropertiesWindows();
        window.Activate();
    }

    private void FanPropertiesWindow_Deactivated(object? sender, EventArgs e)
    {
        if (_isUndocked || !IsVisible) return;

        FocusOwnership ownership = GetForegroundOwnership();
        if (ownership == FocusOwnership.OutsideApp)
        {
            HideAndNotify();
            return;
        }
        if (ownership == FocusOwnership.InsideApp) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_isUndocked || !IsVisible) return;
            if (GetForegroundOwnership() == FocusOwnership.InsideApp) return;
            HideAndNotify();
        }, DispatcherPriority.Input);
    }

    private void FanPropertiesWindow_Closed(object? sender, EventArgs e)
    {
        if (sender is not FanPropertiesWindow window) return;
        window.Closed -= FanPropertiesWindow_Closed;
        window.Deactivated -= FanPropertiesWindow_Deactivated;

        Fan? fanToRemove = null;
        foreach (KeyValuePair<Fan, FanPropertiesWindow> kv in _fanPropertiesWindows)
        {
            if (!ReferenceEquals(kv.Value, window)) continue;
            fanToRemove = kv.Key;
            break;
        }

        if (fanToRemove != null)
        {
            _fanPropertiesWindows.Remove(fanToRemove);
            _fanPropertiesOrder.Remove(fanToRemove);
        }

        PositionFanPropertiesWindows();
    }

    private enum FocusOwnership
    {
        Unknown,
        InsideApp,
        OutsideApp,
    }

    private static FocusOwnership GetForegroundOwnership()
    {
        IntPtr foreground = User32.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return FocusOwnership.Unknown;

        foreach (Window window in Application.Current.Windows)
        {
            if (!window.IsVisible) continue;
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && hwnd == foreground) return FocusOwnership.InsideApp;
        }

        return FocusOwnership.OutsideApp;
    }

    private void PositionFanPropertiesWindows()
    {
        if (!IsVisible) return;

        List<FanPropertiesWindow> visibleWindows = [];
        foreach (Fan fan in _fanPropertiesOrder)
        {
            if (!_fanPropertiesWindows.TryGetValue(fan, out FanPropertiesWindow? window)) continue;
            if (!window.IsVisible) continue;
            visibleWindows.Add(window);
        }
        if (visibleWindows.Count == 0) return;

        double flyoutHeight = ActualHeight > 0 ? ActualHeight : Height;
        double flyoutBottom = Top + flyoutHeight;
        int rows = Math.Min(FanPropertiesRowsPerColumn, visibleWindows.Count);
        double windowHeight = visibleWindows[0].Height;
        double stackHeight = rows * windowHeight + Math.Max(0, rows - 1) * FanPropertiesGap;
        double stackTop = Math.Min(Top, flyoutBottom - stackHeight);

        for (int i = 0; i < visibleWindows.Count; i++)
        {
            FanPropertiesWindow window = visibleWindows[i];
            int column = i / FanPropertiesRowsPerColumn;
            int row = i % FanPropertiesRowsPerColumn;
            double windowWidth = window.Width;

            window.Left = Left - FanPropertiesGap - (column + 1) * windowWidth - column * FanPropertiesGap;
            window.Top = stackTop + row * (windowHeight + FanPropertiesGap);
        }
    }

    private void ShowPinnedFanPropertiesWindows()
    {
        bool showedAny = false;
        foreach (Fan fan in _fanPropertiesOrder.ToArray())
        {
            if (!_fanPropertiesWindows.TryGetValue(fan, out FanPropertiesWindow? window)) continue;
            if (!window.IsPinned) continue;
            if (!window.IsVisible)
            {
                window.Show();
                showedAny = true;
            }
        }

        if (showedAny) PositionFanPropertiesWindows();
    }

    private void HideFanPropertiesWindowsForFlyoutHide()
    {
        foreach (FanPropertiesWindow window in _fanPropertiesWindows.Values.ToArray())
        {
            if (window.IsPinned)
            {
                window.Hide();
                continue;
            }

            window.ForceClose();
        }
    }

    private void ForceCloseAllFanPropertiesWindows()
    {
        foreach (FanPropertiesWindow window in _fanPropertiesWindows.Values.ToArray())
            window.ForceClose();

        _fanPropertiesWindows.Clear();
        _fanPropertiesOrder.Clear();
    }

    private void CloseFanPropertiesForMissingFans()
    {
        if (_lhmService == null) return;
        HashSet<Fan> liveFans = [.. _lhmService.Fans];
        foreach (Fan fan in _fanPropertiesWindows.Keys.ToArray())
        {
            if (liveFans.Contains(fan)) continue;
            if (_fanPropertiesWindows.TryGetValue(fan, out FanPropertiesWindow? window))
                window.ForceClose();
        }
    }

    private void ShowNonFunctioningFansButton_Click(object sender, RoutedEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SortFansByLhmName();
            e.Handled = true;
            return;
        }

        _showNonFunctioningFans = !_showNonFunctioningFans;
        if (_appSettings != null)
        {
            _appSettings.ShowNonFunctioningFans = _showNonFunctioningFans;
            _appSettings.Save();
            _appSettings.RaiseChanged();
        }
        OnPropertyChanged(nameof(ShowNonFunctioningFans));
        OnPropertyChanged(nameof(NonFunctioningFansGlyph));
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private void SortFansByLhmName()
    {
        if (_lhmService == null) return;

        List<Fan> sorted = BuildLhmNameSortedFanOrder(_lhmService.Fans);
        if (sorted.Count == 0) return;

        bool changed = false;
        _suppressFanRebuild = true;
        try
        {
            for (int i = 0; i < sorted.Count; i++)
            {
                if (sorted[i].FlyoutDisplayOrder == i) continue;
                sorted[i].FlyoutDisplayOrder = i;
                changed = true;
            }
        }
        finally
        {
            _suppressFanRebuild = false;
        }

        if (!changed) return;

        _lhmService.PersistLiveState();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private List<Fan> BuildLhmNameSortedFanOrder(IEnumerable<Fan> fans)
    {
        Dictionary<string, List<Fan>> groups = new(StringComparer.OrdinalIgnoreCase);
        List<Fan> ungrouped = [];

        foreach (Fan fan in fans)
        {
            string? group = NormalizeGroupName(fan.Group);
            if (group == null)
            {
                ungrouped.Add(fan);
                continue;
            }

            if (!groups.TryGetValue(group, out List<Fan>? groupedFans))
            {
                groupedFans = [];
                groups[group] = groupedFans;
            }
            groupedFans.Add(fan);
        }

        List<Fan> sorted = [];
        foreach (string groupName in _groupNames)
        {
            if (!groups.Remove(groupName, out List<Fan>? groupedFans)) continue;
            sorted.AddRange(OrderFansByLhmName(groupedFans));
        }

        foreach (KeyValuePair<string, List<Fan>> kv in groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            sorted.AddRange(OrderFansByLhmName(kv.Value));

        sorted.AddRange(OrderFansByLhmName(ungrouped));
        return sorted;
    }

    private static IOrderedEnumerable<Fan> OrderFansByLhmName(IEnumerable<Fan> fans) =>
        fans
            .OrderBy(f => string.IsNullOrWhiteSpace(f.FansName) ? f.DataSourceKey : f.FansName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.DataSourceKey, StringComparer.OrdinalIgnoreCase);

    private void AddGroupButton_Click(object sender, RoutedEventArgs e)
    {
        string groupName = CreateUniqueGroupName();
        OffsetTopLevelDisplayOrders(1);
        _groupNames.Insert(0, groupName);
        GetOrCreateGroupSettings(groupName).DisplayOrder = 0;
        SaveGroupChanges();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private void OffsetTopLevelDisplayOrders(int offset)
    {
        if (offset == 0) return;

        _suppressFanRebuild = true;
        try
        {
            foreach (string groupName in _groupNames)
            {
                FanGroup group = GetOrCreateGroupSettings(groupName);
                if (group.DisplayOrder >= 0) group.DisplayOrder += offset;
            }

            if (_lhmService == null) return;
            foreach (Fan fan in _lhmService.Fans)
                if (string.IsNullOrWhiteSpace(fan.Group) && fan.FlyoutDisplayOrder >= 0)
                    fan.FlyoutDisplayOrder += offset;
        }
        finally
        {
            _suppressFanRebuild = false;
        }
    }

    private void ProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string profile } && int.TryParse(profile, out int profileNumber))
        {
            _lastRequestedProfile = profileNumber;
            OnPropertyChanged(nameof(LastRequestedProfile));
            SelectFanProfile(profileNumber - 1);
        }
    }

    private void FanControlModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Fan fan }) return;
        fan.CurrentControlMode = fan.CurrentControlMode == FanControlMode.Manual
            ? FanControlMode.Curve
            : FanControlMode.Manual;
        AppServices.LHMService?.PersistLiveState();
    }

    private void GroupControlModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FanFlyoutCell cell }) return;
        if (!cell.HasGroupHeader) return;

        cell.GroupCurrentControlMode = cell.GroupCurrentControlMode == FanControlMode.Manual
            ? FanControlMode.Curve
            : FanControlMode.Manual;

        foreach (Fan fan in cell.Fans)
            fan.CurrentControlMode = cell.GroupCurrentControlMode;

        if (cell.GroupCurrentControlMode == FanControlMode.Manual)
            ApplyGroupManualValueToFans(cell);

        SaveGroupChanges();
    }

    private void GroupSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider { IsLoaded: true } slider) return;
        if (slider.DataContext is not FanFlyoutCell cell) return;
        if (!cell.HasGroupHeader) return;

        cell.GroupFanDisplayedValue = Math.Clamp((int)Math.Round(e.NewValue, MidpointRounding.AwayFromZero), 0, cell.GroupFanSliderMaximum);
        if (cell.GroupCurrentControlMode == FanControlMode.Manual)
            ApplyGroupManualValueToFans(cell);

        SaveGroupChanges();
    }

    private void GroupSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not FanFlyoutCell cell) return;
        if (!cell.HasGroupHeader) return;

        int next = Math.Clamp(
            cell.GroupFanDisplayedValue + (e.Delta > 0 ? 2 : -2),
            0,
            cell.GroupFanSliderMaximum);
        cell.GroupFanDisplayedValue = next;
        if (cell.GroupCurrentControlMode == FanControlMode.Manual)
            ApplyGroupManualValueToFans(cell);

        SaveGroupChanges();
        e.Handled = true;
    }

    private static void ApplyGroupManualValueToFans(FanFlyoutCell cell)
    {
        foreach (Fan fan in cell.Fans)
            ApplyGroupManualValueToFan(fan, cell.GroupFanDisplayedValue);
    }

    private static void ApplyGroupManualValueToFan(Fan fan, int groupFanDisplayedValue)
    {
        int max = fan.RPMMode ? fan.FanSliderMaximum : 100;
        int value = Math.Clamp(
            (int)Math.Round(ConvertToCurrentFanUnits(fan, groupFanDisplayedValue, FanValueUnit.Percent), MidpointRounding.AwayFromZero),
            0,
            max);
        fan.FanDisplayedValue = value;
    }

    private void SelectFanProfile(int targetIndex)
    {
        if (_appSettings == null || _lhmService == null) return;
        _appSettings.EnsureFanProfileCount(3);
        if (targetIndex < 0 || targetIndex >= _appSettings.FanProfiles.Count) return;

        int currentIndex = Math.Clamp(_appSettings.SelectedFanProfileIndex, 0, _appSettings.FanProfiles.Count - 1);
        if (_appSettings.Autosave) SaveFanProfileSlot(currentIndex);

        FanProfile target = _appSettings.FanProfiles[targetIndex];
        if (target.Fans.Count > 0) target.ApplyTo(_lhmService.Fans);
        else SaveFanProfileSlot(targetIndex);

        _appSettings.SelectedFanProfileIndex = targetIndex;
        AppServices.LHMService?.PersistLiveState(save: false);
        _appSettings.Save();
        _appSettings.RaiseChanged();
        OnPropertyChanged(nameof(IsProfile1Selected));
        OnPropertyChanged(nameof(IsProfile2Selected));
        OnPropertyChanged(nameof(IsProfile3Selected));
        RebuildCells();
    }

    private void SaveFanProfileSlot(int index)
    {
        if (_appSettings == null || _lhmService == null) return;
        if (index < 0 || index >= _appSettings.FanProfiles.Count) return;

        string name = string.IsNullOrWhiteSpace(_appSettings.FanProfiles[index].Name)
            ? $"Profile {index + 1}"
            : _appSettings.FanProfiles[index].Name;
        _appSettings.FanProfiles[index] = FanProfile.FromFans(name, _lhmService.Fans);
    }

    private string CreateUniqueGroupName(string baseName = NewGroupBaseName, string? ignoredName = null)
    {
        string normalizedBase = string.IsNullOrWhiteSpace(baseName) ? NewGroupBaseName : baseName.Trim();
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (string groupName in _groupNames)
        {
            if (!string.IsNullOrWhiteSpace(ignoredName)
                && string.Equals(groupName, ignoredName, StringComparison.OrdinalIgnoreCase))
                continue;
            used.Add(groupName);
        }

        if (_lhmService != null)
            foreach (Fan fan in _lhmService.Fans)
            {
                if (string.IsNullOrWhiteSpace(fan.Group)) continue;
                if (!string.IsNullOrWhiteSpace(ignoredName)
                    && string.Equals(fan.Group, ignoredName, StringComparison.OrdinalIgnoreCase))
                    continue;
                used.Add(fan.Group);
            }

        if (!used.Contains(normalizedBase)) return normalizedBase;

        int suffix = 2;
        while (used.Contains($"{normalizedBase}_{suffix}")) suffix++;
        return $"{normalizedBase}_{suffix}";
    }

    private void SaveGroupChanges()
    {
        if (_appSettings == null) return;

        _appSettings.FanGroups = [.. _groupNames.Select(name =>
        {
            FanGroup group = GetOrCreateGroupSettings(name);
            group.Name = name;
            FanGroup.Register(group);
            return group;
        }).OrderBy(g => g.DisplayOrder).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)];
        AppServices.LHMService?.PersistLiveState(save: false);
        _appSettings.Save();
        _appSettings.RaiseChanged();
    }

    private void GroupExpandCollapseButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FanFlyoutCell { GroupSettings: { } group } }) return;

        group.IsCollapsed = !group.IsCollapsed;
        SaveGroupChanges();
        e.Handled = true;
    }

    private async void DeleteGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FanFlyoutCell cell }) return;
        if (string.IsNullOrWhiteSpace(cell.GroupName)) return;

        bool ok = await ConfirmDeleteGroupAsync(cell.GroupName);
        if (!ok) return;

        _groupNames.RemoveAll(g => string.Equals(g, cell.GroupName, StringComparison.OrdinalIgnoreCase));
        _groupSettingsByName.Remove(cell.GroupName);
        FanGroup.Unregister(cell.GroupName);
        if (_lhmService != null)
        {
            foreach (Fan fan in _lhmService.Fans)
                if (string.Equals(fan.Group, cell.GroupName, StringComparison.OrdinalIgnoreCase))
                    fan.Group = null;
        }

        SaveGroupChanges();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private async Task<bool> ConfirmDeleteGroupAsync(string groupName)
    {
        string title = LocalizationManager.Instance["Flyout_DeleteGroup_Title"];
        string message = string.Format(
            LocalizationManager.Instance["Flyout_DeleteGroup_MessageFormat"],
            groupName);
        string confirm = LocalizationManager.Instance["Flyout_DeleteGroup_Confirm"];
        string cancel = LocalizationManager.Instance["SettingsWindow_ConfirmOverlay_Cancel"];

        return await ConfirmAsync(title, message, confirm, cancel);
    }

    // Single-instance flyout confirm prompt, ported from BrightnessTrayAppWPF's SettingsWindow.
    // A new prompt auto-cancels any previous awaiter because the overlay UI has only one surface.
    private Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText)
    {
        _confirmDialogTcs?.TrySetResult(false);

        ConfirmOverlayTitle.Text = title;
        ConfirmOverlayMessage.Text = message;
        ConfirmOverlayConfirmButton.Content = confirmText;
        ConfirmOverlayCancelButton.Content = cancelText;
        ConfirmOverlay.Visibility = Visibility.Visible;

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirmDialogTcs = tcs;
        return tcs.Task;
    }

    private void ConfirmOverlayConfirm_Click(object sender, RoutedEventArgs e)
    {
        TaskCompletionSource<bool>? tcs = _confirmDialogTcs;
        _confirmDialogTcs = null;
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        tcs?.TrySetResult(true);
    }

    private void ConfirmOverlayCancel_Click(object sender, RoutedEventArgs e)
    {
        CancelConfirmOverlay();
    }

    private void CancelConfirmOverlay()
    {
        TaskCompletionSource<bool>? tcs = _confirmDialogTcs;
        _confirmDialogTcs = null;
        if (IsInitialized) ConfirmOverlay.Visibility = Visibility.Collapsed;
        tcs?.TrySetResult(false);
    }

    // Inline fan rename. This is the same sibling TextBlock/TextBox swap used by
    // BrightnessTrayAppWPF's monitor rows, with persistence routed through Fan.UserDefinedName.
    private void FanNameText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if (sender is not TextBlock tb || tb.Tag is not Fan fan) return;

        TextBox? edit = FindSiblingNameEditor(tb);
        if (edit == null) return;

        ClearFanDragState();
        edit.Text = fan.DisplayName;
        edit.Tag = fan;
        tb.Visibility = Visibility.Collapsed;
        edit.Visibility = Visibility.Visible;
        edit.Focus();
        edit.SelectAll();
        e.Handled = true;
    }

    private void FanNameEdit_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key == Key.Escape)
        {
            CancelNameEdit(box);
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter) return;
        CommitFanNameEdit(box);
        e.Handled = true;
    }

    private void FanNameEdit_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (box.Visibility != Visibility.Visible) return;
        CommitFanNameEdit(box);
    }

    private void CommitFanNameEdit(TextBox box)
    {
        Fan? fan = box.Tag as Fan;
        box.Tag = null;
        box.Visibility = Visibility.Collapsed;

        TextBlock? label = FindSiblingNameLabel(box);
        if (label != null) label.Visibility = Visibility.Visible;

        if (fan == null) return;

        string trimmed = box.Text.Trim();
        string nextName = string.Equals(trimmed, fan.FansName, StringComparison.Ordinal)
            ? string.Empty
            : trimmed;

        if (string.Equals(fan.UserDefinedName, nextName, StringComparison.Ordinal)) return;

        fan.UserDefinedName = nextName;
        AppServices.LHMService?.PersistLiveState();
        _appSettings?.RaiseChanged();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private void GroupNameText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if (sender is not TextBlock tb || tb.Tag is not FanFlyoutCell cell) return;
        if (string.IsNullOrWhiteSpace(cell.GroupName)) return;

        TextBox? edit = FindSiblingNameEditor(tb);
        if (edit == null) return;

        edit.Text = cell.GroupName;
        edit.Tag = cell;
        tb.Visibility = Visibility.Collapsed;
        edit.Visibility = Visibility.Visible;
        edit.Focus();
        edit.SelectAll();
        e.Handled = true;
    }

    private void GroupNameEdit_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key == Key.Escape)
        {
            CancelNameEdit(box);
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter) return;
        CommitGroupNameEdit(box);
        e.Handled = true;
    }

    private void GroupNameEdit_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (box.Visibility != Visibility.Visible) return;
        CommitGroupNameEdit(box);
    }

    private void CommitGroupNameEdit(TextBox box)
    {
        FanFlyoutCell? cell = box.Tag as FanFlyoutCell;
        box.Tag = null;
        box.Visibility = Visibility.Collapsed;

        TextBlock? label = FindSiblingNameLabel(box);
        if (label != null) label.Visibility = Visibility.Visible;

        if (cell == null || string.IsNullOrWhiteSpace(cell.GroupName)) return;

        string trimmed = box.Text.Trim();
        if (trimmed.Length == 0) return;
        if (string.Equals(trimmed, cell.GroupName, StringComparison.Ordinal)) return;

        string nextName = CreateUniqueGroupName(trimmed, cell.GroupName);
        RenameGroup(cell.GroupName, nextName);
    }

    private void RenameGroup(string oldName, string newName)
    {
        if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;

        int index = _groupNames.FindIndex(g => string.Equals(g, oldName, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) _groupNames[index] = newName;
        else _groupNames.Insert(0, newName);

        if (_groupSettingsByName.Remove(oldName, out FanGroup? group))
        {
            group.Name = newName;
            _groupSettingsByName[newName] = group;
        }
        else
        {
            GetOrCreateGroupSettings(newName);
        }

        if (_lhmService != null)
        {
            foreach (Fan fan in _lhmService.Fans)
                if (string.Equals(fan.Group, oldName, StringComparison.OrdinalIgnoreCase))
                    fan.Group = newName;
        }

        SaveGroupChanges();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private static void CancelNameEdit(TextBox box)
    {
        box.Tag = null;
        box.Visibility = Visibility.Collapsed;

        TextBlock? label = FindSiblingNameLabel(box);
        if (label != null) label.Visibility = Visibility.Visible;
    }

    private void CommitActiveInlineEditForOutsideClick(DependencyObject? originalSource)
    {
        List<TextBox> activeEditors =
        [
            .. FindNamedDescendants<TextBox>(RootCard, "FanNameEdit")
                .Where(IsVisibleInlineEditor),
            .. FindNamedDescendants<TextBox>(RootCard, "GroupNameEdit")
                .Where(IsVisibleInlineEditor),
            .. FindNamedDescendants<TextBox>(RootCard, "FanDisplayedValueEdit")
                .Where(IsVisibleInlineEditor),
        ];

        if (activeEditors.Count == 0) return;
        if (activeEditors.Any(editor => IsDescendantOf(originalSource, editor))) return;

        foreach (TextBox editor in activeEditors)
        {
            if (!IsVisibleInlineEditor(editor)) continue;
            switch (editor.Name)
            {
                case "FanNameEdit":
                    CommitFanNameEdit(editor);
                    break;
                case "GroupNameEdit":
                    CommitGroupNameEdit(editor);
                    break;
                case "FanDisplayedValueEdit":
                    CommitFanDisplayedValueEdit(editor);
                    break;
            }
        }
    }

    private static bool IsVisibleInlineEditor(TextBox editor) =>
        editor.Visibility == Visibility.Visible && editor.IsVisible;

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        while (source != null)
        {
            if (ReferenceEquals(source, ancestor)) return true;
            source = GetTreeParent(source);
        }
        return false;
    }

    private static DependencyObject? GetTreeParent(DependencyObject source)
    {
        if (source is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            DependencyObject? visualParent = VisualTreeHelper.GetParent(source);
            if (visualParent != null) return visualParent;
        }

        if (source is ContentElement contentElement)
        {
            DependencyObject? contentParent = ContentOperations.GetParent(contentElement);
            if (contentParent != null) return contentParent;
        }

        if (source is FrameworkContentElement frameworkContentElement)
            return frameworkContentElement.Parent;

        return LogicalTreeHelper.GetParent(source);
    }

    private void FanDisplayedValueText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if (sender is not FrameworkElement display || display.Tag is not Fan fan) return;
        if (fan.CurrentControlMode != FanControlMode.Manual) return;

        TextBox? edit = FindSiblingElement<TextBox>(display, "FanDisplayedValueEdit");
        if (edit == null) return;

        ClearFanDragState();
        edit.Text = fan.FanDisplayedValueText;
        edit.Tag = fan;
        display.Visibility = Visibility.Collapsed;
        edit.Visibility = Visibility.Visible;
        edit.Focus();
        edit.SelectAll();
        e.Handled = true;
    }

    private void FanDisplayedValueEdit_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key == Key.Escape)
        {
            CancelFanDisplayedValueEdit(box);
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter) return;
        CommitFanDisplayedValueEdit(box);
        e.Handled = true;
    }

    private void FanDisplayedValueEdit_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (box.Visibility != Visibility.Visible) return;
        CommitFanDisplayedValueEdit(box);
    }

    private static void CommitFanDisplayedValueEdit(TextBox box)
    {
        Fan? fan = box.Tag as Fan;
        box.Tag = null;
        box.Visibility = Visibility.Collapsed;

        FrameworkElement? display = FindSiblingElement<FrameworkElement>(box, "FanDisplayedValueDisplay");
        if (display != null) display.Visibility = Visibility.Visible;

        if (fan == null) return;
        if (fan.CurrentControlMode != FanControlMode.Manual) return;
        if (!TryParseFanDisplayedValueInput(fan, box.Text, out int value)) return;

        fan.FanDisplayedValue = value;
    }

    private static void CancelFanDisplayedValueEdit(TextBox box)
    {
        box.Tag = null;
        box.Visibility = Visibility.Collapsed;

        FrameworkElement? display = FindSiblingElement<FrameworkElement>(box, "FanDisplayedValueDisplay");
        if (display != null) display.Visibility = Visibility.Visible;
    }

    private static bool TryParseFanDisplayedValueInput(Fan fan, string input, out int value)
    {
        value = fan.FanDisplayedValue;
        string text = input.Trim();
        if (text.Length == 0) return false;

        FanValueUnit unit = FanValueUnit.Current;
        string numberText = text;
        if (text.EndsWith('%'))
        {
            unit = FanValueUnit.Percent;
            numberText = text[..^1].Trim();
        }
        else if (text.EndsWith("RPM", StringComparison.OrdinalIgnoreCase))
        {
            unit = FanValueUnit.Rpm;
            numberText = text[..^3].Trim();
        }
        else if (char.IsLetter(text[^1]))
        {
            return false;
        }

        if (!TryParseDouble(numberText, out double entered)) return false;
        FanValueUnit resolvedUnit = unit == FanValueUnit.Current
            ? (fan.RPMMode ? FanValueUnit.Rpm : FanValueUnit.Percent)
            : unit;

        double converted = ConvertToCurrentFanUnits(fan, entered, resolvedUnit);
        int max = fan.RPMMode ? fan.FanSliderMaximum : 100;
        value = Math.Clamp((int)Math.Round(converted, MidpointRounding.AwayFromZero), 0, max);
        return true;
    }

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
        || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static double ConvertToCurrentFanUnits(Fan fan, double value, FanValueUnit inputUnit)
    {
        if (fan.RPMMode)
        {
            return inputUnit == FanValueUnit.Rpm
                ? value
                : value / 100.0 * GetEstimatedMaxRpm(fan);
        }

        return inputUnit == FanValueUnit.Percent
            ? value
            : value / GetEstimatedMaxRpm(fan) * 100.0;
    }

    private static double GetEstimatedMaxRpm(Fan fan)
    {
        if (fan.MaxRPM > 0) return fan.MaxRPM;
        if (fan.CurrentDutyCycle > 0.001 && fan.CurrentRPM > 0)
            return Math.Max(100.0, fan.CurrentRPM * 100.0 / fan.CurrentDutyCycle);
        if (fan.RPMMode) return Math.Max(100.0, fan.FanSliderMaximum);
        return Math.Max(100.0, fan.CurrentRPM);
    }

    private enum FanValueUnit
    {
        Current,
        Percent,
        Rpm,
    }

    private static TextBox? FindSiblingNameEditor(FrameworkElement element)
    {
        if (element.Parent is not Grid parent) return null;
        foreach (object child in parent.Children)
            if (child is TextBox box) return box;
        return null;
    }

    private static TextBlock? FindSiblingNameLabel(FrameworkElement element)
    {
        if (element.Parent is not Grid parent) return null;
        foreach (object child in parent.Children)
            if (child is TextBlock tb) return tb;
        return null;
    }

    private static T? FindSiblingElement<T>(FrameworkElement element, string name) where T : FrameworkElement
    {
        if (element.Parent is not Panel parent) return null;
        foreach (UIElement child in parent.Children)
            if (child is T typed && typed.Name == name)
                return typed;
        return null;
    }

    private void FanControl_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isGroupCardDragging) return;
        if (sender is not FrameworkElement { Tag: Fan fan }) return;
        if (IsDragSuppressedByInteractiveChild(e.OriginalSource as DependencyObject)) return;

        _fanDragCandidate = fan;
        _fanDragCandidateRoot = sender as FrameworkElement;
        _fanDragStartPoint = e.GetPosition(this);
    }

    private void FanControl_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isGroupCardDragging) { e.Handled = true; return; }
        if (_isFanCardDragging) { e.Handled = true; return; }
        if (_fanDragCandidate == null || _fanDragStartPoint == null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            ClearFanDragState();
            return;
        }

        Point current = e.GetPosition(this);
        if (Math.Abs(current.X - _fanDragStartPoint.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _fanDragStartPoint.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        BeginFanCardDrag(e);
        e.Handled = true;
    }

    private void BeginFanCardDrag(MouseEventArgs e)
    {
        Fan? draggedFan = _fanDragCandidate;
        FrameworkElement? sourceRoot = _fanDragCandidateRoot;
        ClearFanDragState();
        if (draggedFan == null || sourceRoot == null) return;

        _fanDragTargets = SnapshotFanDragTargets();
        if (_fanDragTargets.Length == 0) return;

        _fanDragSourceIndex = Array.FindIndex(_fanDragTargets, t => ReferenceEquals(t.Fan, draggedFan));
        if (_fanDragSourceIndex < 0) return;

        FanDragTarget source = _fanDragTargets[_fanDragSourceIndex];
        _fanDropCells = SnapshotFanDropCells();
        _fanDragOriginalCells = CloneCellsForDragSnapshot(_cells);
        _draggedFan = draggedFan;
        _fanDragSourceGroupName = source.GroupName;
        _fanDragSourceTop = source.Top;
        _fanDragSourceHeight = Math.Max(source.Root.ActualHeight, 1);
        _fanDragPointerOffsetY = e.GetPosition(source.Root).Y;

        AdornerLayer? layer = AdornerLayer.GetAdornerLayer(CellsList);
        if (layer == null) return;

        _fanDragGhost = new DragGhostAdorner(CellsList, source.Content, source.Left, source.Top);
        _fanDragGhostSource = source.Content;
        layer.Add(_fanDragGhost);

        foreach (FanDragTarget target in _fanDragTargets)
        {
            target.Transform.Y = 0;
            Panel.SetZIndex(target.Root, ReferenceEquals(target.Fan, draggedFan) ? 0 : 1);
        }
        _fanDragSlotCover = source.Cover;
        if (_fanDragSlotCover != null) _fanDragSlotCover.Visibility = Visibility.Visible;

        PreviewMouseMove += FanDrag_WindowPreviewMouseMove;
        PreviewMouseLeftButtonUp += FanDrag_WindowPreviewMouseLeftButtonUp;
        LostMouseCapture += FanDrag_LostMouseCapture;
        Deactivated += FanDrag_Deactivated;
        Mouse.Capture(this, CaptureMode.SubTree);
        _isFanCardDragging = true;

        Point p = e.GetPosition(CellsList);
        UpdateFanDragVisual(p);
    }

    private FanDragTarget[] SnapshotFanDragTargets()
    {
        List<FanDragTarget> targets = [];
        foreach (FrameworkElement root in FindNamedDescendants<FrameworkElement>(CellsList, "FanDragRoot"))
        {
            if (root.Tag is not Fan fan || !root.IsVisible) continue;
            FrameworkElement visualRoot = root;
            FrameworkElement content = FindNamedDescendant<FrameworkElement>(root, "DragCardContent") ?? root;
            UIElement? cover = FindNamedDescendant<FrameworkElement>(root, "DragSlotCover");
            FanFlyoutCell? parentCell = null;
            if (FindNamedAncestor<FrameworkElement>(root, "CellDropRoot") is { } cellRoot)
                parentCell = cellRoot.DataContext as FanFlyoutCell;

            if (parentCell is { HasGroupHeader: false, Fans.Count: 1 }
                && FindNamedAncestor<FrameworkElement>(root, "CellDropRoot") is { } standaloneCellRoot)
            {
                visualRoot = standaloneCellRoot;
                content = FindNamedDescendant<FrameworkElement>(standaloneCellRoot, "DragCellContent") ?? standaloneCellRoot;
                cover = FindNamedDescendant<FrameworkElement>(standaloneCellRoot, "DragCellSlotCover");
            }

            Point topLeft = visualRoot.TransformToAncestor(CellsList).Transform(default);
            TranslateTransform transform = visualRoot.RenderTransform as TranslateTransform ?? new TranslateTransform();
            visualRoot.RenderTransform = transform;

            targets.Add(new FanDragTarget(
                fan,
                parentCell?.GroupName,
                visualRoot,
                content,
                cover,
                transform,
                topLeft.X,
                topLeft.Y,
                Math.Max(visualRoot.ActualHeight, 1)));
        }

        return [.. targets.OrderBy(t => t.Top)];
    }

    private FanDropCell[] SnapshotFanDropCells()
    {
        List<FanDropCell> cells = [];
        foreach (FrameworkElement root in FindNamedDescendants<FrameworkElement>(CellsList, "CellDropRoot"))
        {
            if (root.DataContext is not FanFlyoutCell cell || !root.IsVisible) continue;
            Point topLeft = root.TransformToAncestor(CellsList).Transform(default);
            cells.Add(new FanDropCell(
                cell,
                cell.GroupName,
                topLeft.Y,
                topLeft.Y + Math.Max(root.ActualHeight, 1)));
        }

        return [.. cells.OrderBy(c => c.Top)];
    }

    private void FanDrag_WindowPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isFanCardDragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            CancelFanCardDrag();
            return;
        }

        UpdateFanDragVisual(e.GetPosition(CellsList));
        e.Handled = true;
    }

    private void UpdateFanDragVisual(Point cursorInList)
    {
        if (!_isFanCardDragging || _draggedFan == null) return;

        double y = cursorInList.Y - _fanDragPointerOffsetY;
        double minY = -_fanDragSourceHeight * 0.25;
        double maxY = Math.Max(minY, CellsList.ActualHeight - _fanDragSourceHeight * 0.75);
        y = Math.Clamp(y, minY, maxY);
        _fanDragGhostY = y;
        _fanDragGhost?.SetOffsetY(y);

        FanDropTarget target = CalculateFanDropTarget(cursorInList);
        if (_fanDragPreviewTarget == target) return;

        ApplyFanDragPreview(target);
    }

    private FanDropTarget CalculateFanDropTarget(Point cursorInList)
    {
        foreach (FanDropCell cell in _fanDropCells)
        {
            if (cursorInList.Y < cell.Top || cursorInList.Y > cell.Bottom) continue;
            if (cell.GroupName != null && IsGroupFanDropZone(cursorInList, cell))
                return new FanDropTarget(
                    FanDropTargetKind.Group,
                    cell.GroupName,
                    CalculateGroupFanInsertionIndex(cursorInList, cell.GroupName));
            break;
        }

        return new FanDropTarget(FanDropTargetKind.TopLevel, null, CalculateTopLevelFanInsertionIndex(cursorInList));
    }

    private static bool IsGroupFanDropZone(Point cursorInList, FanDropCell cell)
    {
        if (cell.GroupName == null) return false;
        double height = Math.Max(1, cell.Bottom - cell.Top);
        double topLevelEdgeZone = Math.Min(12, height * 0.18);
        return cursorInList.Y >= cell.Top + topLevelEdgeZone
            && cursorInList.Y <= cell.Bottom - topLevelEdgeZone;
    }

    private int CalculateGroupFanInsertionIndex(Point cursorInList, string groupName)
    {
        int insertion = 0;
        for (int i = 0; i < _fanDragTargets.Length; i++)
        {
            FanDragTarget target = _fanDragTargets[i];
            if (!string.Equals(target.GroupName, groupName, StringComparison.OrdinalIgnoreCase)) continue;
            if (ReferenceEquals(target.Fan, _draggedFan)) continue;
            if (cursorInList.Y > target.Top + target.Height / 2.0) insertion++;
        }

        int count = _fanDragTargets.Count(t =>
            string.Equals(t.GroupName, groupName, StringComparison.OrdinalIgnoreCase)
            && !ReferenceEquals(t.Fan, _draggedFan));
        return Math.Clamp(insertion, 0, count);
    }

    private int CalculateTopLevelFanInsertionIndex(Point cursorInList)
    {
        int insertion = 0;
        int count = 0;
        foreach (FanDropCell cell in _fanDropCells)
        {
            if (IsDraggedStandaloneCell(cell)) continue;
            count++;
            if (cursorInList.Y > cell.Top + (cell.Bottom - cell.Top) / 2.0) insertion++;
            else break;
        }

        return Math.Clamp(insertion, 0, count);
    }

    private bool IsDraggedStandaloneCell(FanDropCell cell) =>
        cell.GroupName == null
        && cell.Cell.Fans.Count == 1
        && ReferenceEquals(cell.Cell.Fans[0], _draggedFan);

    private void ApplyFanDragPreview(FanDropTarget target)
    {
        if (_draggedFan == null) return;

        foreach (FanDragTarget visualTarget in _fanDragTargets)
        {
            visualTarget.Transform.BeginAnimation(TranslateTransform.YProperty, null);
            visualTarget.Transform.Y = 0;
            Panel.SetZIndex(visualTarget.Root, 0);
        }

        if (_fanDragDropSlotCover != null && !ReferenceEquals(_fanDragDropSlotCover, _fanDragSlotCover))
        {
            _fanDragDropSlotCover.Visibility = Visibility.Collapsed;
            _fanDragDropSlotCover = null;
        }

        if (target.Kind != FanDropTargetKind.Group)
        {
            ApplyTopLevelFanDragPreview(target);
            return;
        }

        List<FanFlyoutCell> previewCells = BuildFanDropCells(
            target,
            _fanDragOriginalCells,
            _draggedFan,
            retainSourceSlot: true);

        SyncCellsToPreview(previewCells);
        OnPropertyChanged(nameof(HasCells));
        OnPropertyChanged(nameof(EmptyStateVisibility));

        UpdateLayout();
        _fanDragTargets = SnapshotFanDragTargets();
        _fanDropCells = SnapshotFanDropCells();
        _fanDragPreviewTarget = target;

        FanDragTarget? sourceSlot = FindFanDragSourceTarget();
        UIElement? previousSourceCover = _fanDragSlotCover;
        if (sourceSlot?.Cover != null)
            _fanDragSlotCover = sourceSlot.Cover;

        FanDragTarget? dropSlot = FindFanDragDropTarget(target, sourceSlot);
        _fanDragDropSlotCover = dropSlot?.Cover;

        if (previousSourceCover != null
            && !ReferenceEquals(previousSourceCover, _fanDragSlotCover)
            && !ReferenceEquals(previousSourceCover, _fanDragDropSlotCover))
            previousSourceCover.Visibility = Visibility.Collapsed;

        if (sourceSlot != null)
        {
            _fanDragSourceIndex = Array.IndexOf(_fanDragTargets, sourceSlot);
            _fanDragSourceHeight = Math.Max(sourceSlot.Height, 1);
            RefreshFanDragGhost(sourceSlot);
        }

        if (_fanDragSlotCover != null) _fanDragSlotCover.Visibility = Visibility.Visible;
        if (_fanDragDropSlotCover != null && !ReferenceEquals(_fanDragDropSlotCover, _fanDragSlotCover))
            _fanDragDropSlotCover.Visibility = Visibility.Visible;

        foreach (FanDragTarget visualTarget in _fanDragTargets)
            Panel.SetZIndex(visualTarget.Root, ReferenceEquals(visualTarget.Fan, _draggedFan) ? 0 : 1);
    }

    private void ApplyTopLevelFanDragPreview(FanDropTarget target)
    {
        if (_draggedFan == null) return;

        if (_fanDragSlotCover != null)
        {
            _fanDragSlotCover.Visibility = Visibility.Collapsed;
            _fanDragSlotCover = null;
        }

        List<FanFlyoutCell> previewCells = BuildFanDropCells(target, _fanDragOriginalCells, _draggedFan);

        SyncCellsToPreview(previewCells);
        OnPropertyChanged(nameof(HasCells));
        OnPropertyChanged(nameof(EmptyStateVisibility));

        UpdateLayout();
        _fanDragTargets = SnapshotFanDragTargets();
        _fanDropCells = SnapshotFanDropCells();
        _fanDragSourceIndex = Array.FindIndex(_fanDragTargets, t => ReferenceEquals(t.Fan, _draggedFan));
        _fanDragPreviewTarget = target;

        if (_fanDragSourceIndex < 0) return;

        FanDragTarget placeholder = _fanDragTargets[_fanDragSourceIndex];
        _fanDragSourceHeight = Math.Max(placeholder.Height, 1);
        RefreshFanDragGhost(placeholder);
        _fanDragSlotCover = placeholder.Cover;
        if (_fanDragSlotCover != null) _fanDragSlotCover.Visibility = Visibility.Visible;

        foreach (FanDragTarget visualTarget in _fanDragTargets)
            Panel.SetZIndex(visualTarget.Root, ReferenceEquals(visualTarget.Fan, _draggedFan) ? 0 : 1);
    }

    private FanDragTarget? FindFanDragSourceTarget()
    {
        if (_draggedFan == null) return null;
        return _fanDragTargets
            .Where(t => ReferenceEquals(t.Fan, _draggedFan)
                && string.Equals(t.GroupName, _fanDragSourceGroupName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => Math.Abs(t.Top - _fanDragSourceTop))
            .FirstOrDefault();
    }

    private FanDragTarget? FindFanDragDropTarget(FanDropTarget target, FanDragTarget? sourceSlot)
    {
        if (_draggedFan == null) return null;
        return _fanDragTargets
            .Where(t => ReferenceEquals(t.Fan, _draggedFan)
                && !ReferenceEquals(t, sourceSlot)
                && FanDragTargetMatchesDrop(t, target))
            .OrderBy(t => t.Top)
            .FirstOrDefault();
    }

    private static bool FanDragTargetMatchesDrop(FanDragTarget target, FanDropTarget dropTarget)
    {
        if (dropTarget.Kind == FanDropTargetKind.TopLevel)
            return target.GroupName == null;

        return string.Equals(target.GroupName, dropTarget.GroupName, StringComparison.OrdinalIgnoreCase);
    }

    private static List<FanFlyoutCell> BuildFanDropCells(
        FanDropTarget target,
        IReadOnlyList<FanFlyoutCell> originalCells,
        Fan draggedFan,
        bool retainSourceSlot = false)
    {
        List<FanFlyoutCell> desiredCells = [];
        foreach (FanFlyoutCell cell in originalCells)
        {
            if (cell.HasGroupHeader)
            {
                List<Fan> fans = retainSourceSlot
                    ? [.. cell.Fans]
                    : [.. cell.Fans.Where(f => !ReferenceEquals(f, draggedFan))];
                if (target.Kind == FanDropTargetKind.Group
                    && string.Equals(cell.GroupName, target.GroupName, StringComparison.OrdinalIgnoreCase))
                {
                    int index = retainSourceSlot
                        ? CalculateRetainedGroupFanInsertionIndex(fans, draggedFan, target.Index)
                        : Math.Clamp(target.Index, 0, fans.Count);
                    fans.Insert(index, draggedFan);
                }

                desiredCells.Add(new FanFlyoutCell(cell.GroupSettings, fans));
                continue;
            }

            if (!retainSourceSlot && cell.Fans.Count == 1 && ReferenceEquals(cell.Fans[0], draggedFan))
                continue;

            desiredCells.Add(new FanFlyoutCell(null, cell.Fans));
        }

        if (target.Kind == FanDropTargetKind.TopLevel)
        {
            int index = retainSourceSlot
                ? CalculateRetainedTopLevelFanInsertionIndex(desiredCells, draggedFan, target.Index)
                : Math.Clamp(target.Index, 0, desiredCells.Count);
            desiredCells.Insert(index, new FanFlyoutCell(null, [draggedFan]));
        }

        return desiredCells;
    }

    private static int CalculateRetainedGroupFanInsertionIndex(
        List<Fan> fans,
        Fan draggedFan,
        int indexAmongNonDraggedFans)
    {
        int nonDraggedSeen = 0;
        for (int i = 0; i < fans.Count; i++)
        {
            if (ReferenceEquals(fans[i], draggedFan)) continue;
            if (nonDraggedSeen == indexAmongNonDraggedFans) return i;
            nonDraggedSeen++;
        }

        return fans.Count;
    }

    private static int CalculateRetainedTopLevelFanInsertionIndex(
        List<FanFlyoutCell> cells,
        Fan draggedFan,
        int indexAmongNonDraggedCells)
    {
        int nonDraggedSeen = 0;
        for (int i = 0; i < cells.Count; i++)
        {
            if (IsStandaloneDraggedFanCell(cells[i], draggedFan)) continue;
            if (nonDraggedSeen == indexAmongNonDraggedCells) return i;
            nonDraggedSeen++;
        }

        return cells.Count;
    }

    private static bool IsStandaloneDraggedFanCell(FanFlyoutCell cell, Fan draggedFan) =>
        cell.GroupName == null
        && cell.Fans.Count == 1
        && ReferenceEquals(cell.Fans[0], draggedFan);

    private static List<FanFlyoutCell> CloneCellsForDragSnapshot(IEnumerable<FanFlyoutCell> cells) =>
        [.. cells.Select(cell => new FanFlyoutCell(cell.GroupSettings, cell.Fans))];

    private void SyncCellsToPreview(List<FanFlyoutCell> desiredCells)
    {
        HashSet<FanFlyoutCell> retained = [];
        for (int desiredIndex = 0; desiredIndex < desiredCells.Count; desiredIndex++)
        {
            FanFlyoutCell desired = desiredCells[desiredIndex];
            FanFlyoutCell cell = FindReusablePreviewCell(desired, retained) ?? desired;
            retained.Add(cell);

            SyncFanCollection(cell.Fans, desired.Fans);

            int currentIndex = _cells.IndexOf(cell);
            if (currentIndex < 0)
                _cells.Insert(desiredIndex, cell);
            else if (currentIndex != desiredIndex)
                _cells.Move(currentIndex, desiredIndex);
        }

        for (int i = _cells.Count - 1; i >= 0; i--)
        {
            if (!retained.Contains(_cells[i]))
                _cells.RemoveAt(i);
        }
    }

    private FanFlyoutCell? FindReusablePreviewCell(FanFlyoutCell desired, HashSet<FanFlyoutCell> retained)
    {
        foreach (FanFlyoutCell cell in _cells)
        {
            if (retained.Contains(cell)) continue;
            if (!CellsRepresentSameSlot(cell, desired)) continue;
            return cell;
        }
        return null;
    }

    private static bool CellsRepresentSameSlot(FanFlyoutCell existing, FanFlyoutCell desired)
    {
        if (desired.GroupName != null)
            return string.Equals(existing.GroupName, desired.GroupName, StringComparison.OrdinalIgnoreCase);

        return existing.GroupName == null
            && existing.Fans.Count == 1
            && desired.Fans.Count == 1
            && ReferenceEquals(existing.Fans[0], desired.Fans[0]);
    }

    private static void SyncFanCollection(ObservableCollection<Fan> current, ObservableCollection<Fan> desired)
    {
        if (HasDuplicateFanReference(current) || HasDuplicateFanReference(desired))
        {
            current.Clear();
            foreach (Fan fan in desired)
                current.Add(fan);
            return;
        }

        for (int i = current.Count - 1; i >= 0; i--)
        {
            if (!desired.Any(fan => ReferenceEquals(fan, current[i])))
                current.RemoveAt(i);
        }

        for (int desiredIndex = 0; desiredIndex < desired.Count; desiredIndex++)
        {
            Fan fan = desired[desiredIndex];
            int currentIndex = IndexOfReference(current, fan);
            if (currentIndex < 0)
            {
                current.Insert(desiredIndex, fan);
                continue;
            }

            if (currentIndex != desiredIndex)
                current.Move(currentIndex, desiredIndex);
        }
    }

    private static int IndexOfReference(ObservableCollection<Fan> fans, Fan fan)
    {
        for (int i = 0; i < fans.Count; i++)
            if (ReferenceEquals(fans[i], fan))
                return i;
        return -1;
    }

    private static bool HasDuplicateFanReference(ObservableCollection<Fan> fans)
    {
        for (int i = 0; i < fans.Count; i++)
        {
            for (int j = i + 1; j < fans.Count; j++)
                if (ReferenceEquals(fans[i], fans[j]))
                    return true;
        }

        return false;
    }

    private void RefreshFanDragGhost(FanDragTarget source)
    {
        if (ReferenceEquals(_fanDragGhostSource, source.Content)) return;

        if (_fanDragGhost != null)
        {
            AdornerLayer? existingLayer = AdornerLayer.GetAdornerLayer(CellsList);
            existingLayer?.Remove(_fanDragGhost);
            _fanDragGhost = null;
        }

        AdornerLayer? layer = AdornerLayer.GetAdornerLayer(CellsList);
        if (layer == null) return;

        _fanDragGhost = new DragGhostAdorner(CellsList, source.Content, source.Left, source.Top);
        _fanDragGhostSource = source.Content;
        layer.Add(_fanDragGhost);
        _fanDragGhost.SetOffsetY(_fanDragGhostY);
    }

    private void FanDrag_WindowPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isFanCardDragging) return;

        Fan? fan = _draggedFan;
        FanDropTarget target = CalculateFanDropTarget(e.GetPosition(CellsList));
        List<FanFlyoutCell> originalCells = [.. _fanDragOriginalCells];
        TeardownFanCardDrag();
        if (fan != null) ApplyFanDrop(fan, target, originalCells);
        e.Handled = true;
    }

    private void FanDrag_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isFanCardDragging) CancelFanCardDrag();
    }

    private void FanDrag_Deactivated(object? sender, EventArgs e)
    {
        if (_isFanCardDragging) CancelFanCardDrag();
    }

    private void GroupCell_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isFanCardDragging) return;
        if (sender is not FrameworkElement root || root.DataContext is not FanFlyoutCell { HasGroupHeader: true } cell) return;
        DependencyObject? original = e.OriginalSource as DependencyObject;
        if (IsInsideNamedAncestor(original, "FanDragRoot")) return;
        if (IsDragSuppressedByInteractiveChild(original)) return;

        _groupDragCandidate = cell;
        _groupDragCandidateRoot = root;
        _groupDragStartPoint = e.GetPosition(this);
    }

    private void GroupCell_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isFanCardDragging) { e.Handled = true; return; }
        if (_isGroupCardDragging) { e.Handled = true; return; }
        if (_groupDragCandidate == null || _groupDragStartPoint == null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            ClearGroupDragState();
            return;
        }

        Point current = e.GetPosition(this);
        if (Math.Abs(current.X - _groupDragStartPoint.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _groupDragStartPoint.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        BeginGroupCardDrag(e);
        e.Handled = true;
    }

    private void BeginGroupCardDrag(MouseEventArgs e)
    {
        FanFlyoutCell? draggedCell = _groupDragCandidate;
        FrameworkElement? sourceRoot = _groupDragCandidateRoot;
        ClearGroupDragState();
        if (draggedCell?.HasGroupHeader != true || sourceRoot == null) return;

        _groupDragTargets = SnapshotCellDragTargets();
        if (_groupDragTargets.Length == 0) return;

        _groupDragSourceIndex = Array.FindIndex(_groupDragTargets, t => ReferenceEquals(t.Cell, draggedCell));
        if (_groupDragSourceIndex < 0) return;

        CellDragTarget source = _groupDragTargets[_groupDragSourceIndex];
        _groupDragOriginalCells = [.. _cells];
        _draggedGroupCell = draggedCell;
        _groupDragCurrentIndex = _groupDragSourceIndex;
        _groupDragSourceHeight = Math.Max(source.Root.ActualHeight, 1);
        _groupDragPointerOffsetY = e.GetPosition(source.Root).Y;

        AdornerLayer? layer = AdornerLayer.GetAdornerLayer(CellsList);
        if (layer == null) return;

        _groupDragGhost = new DragGhostAdorner(CellsList, source.Content, source.Left, source.Top);
        _groupDragGhostSource = source.Content;
        layer.Add(_groupDragGhost);

        foreach (CellDragTarget target in _groupDragTargets)
        {
            target.Transform.Y = 0;
            Panel.SetZIndex(target.Root, ReferenceEquals(target.Cell, draggedCell) ? 0 : 1);
        }

        PreviewMouseMove += GroupDrag_WindowPreviewMouseMove;
        PreviewMouseLeftButtonUp += GroupDrag_WindowPreviewMouseLeftButtonUp;
        LostMouseCapture += GroupDrag_LostMouseCapture;
        Deactivated += GroupDrag_Deactivated;
        Mouse.Capture(this, CaptureMode.SubTree);
        _isGroupCardDragging = true;

        UpdateGroupDragVisual(e.GetPosition(CellsList));
    }

    private CellDragTarget[] SnapshotCellDragTargets()
    {
        List<CellDragTarget> targets = [];
        foreach (FrameworkElement root in FindNamedDescendants<FrameworkElement>(CellsList, "CellDropRoot"))
        {
            if (root.DataContext is not FanFlyoutCell cell || !root.IsVisible) continue;
            FrameworkElement content = FindNamedDescendant<FrameworkElement>(root, "DragCellContent") ?? root;
            UIElement? cover = FindNamedDescendant<FrameworkElement>(root, "DragCellSlotCover");
            Point topLeft = root.TransformToAncestor(CellsList).Transform(default);
            TranslateTransform transform = root.RenderTransform as TranslateTransform ?? new TranslateTransform();
            root.RenderTransform = transform;

            targets.Add(new CellDragTarget(
                cell,
                root,
                content,
                cover,
                transform,
                topLeft.X,
                topLeft.Y,
                Math.Max(root.ActualHeight, 1)));
        }

        return [.. targets.OrderBy(t => t.Top)];
    }

    private void GroupDrag_WindowPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isGroupCardDragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            CancelGroupCardDrag();
            return;
        }

        UpdateGroupDragVisual(e.GetPosition(CellsList));
        e.Handled = true;
    }

    private void UpdateGroupDragVisual(Point cursorInList)
    {
        if (!_isGroupCardDragging || _draggedGroupCell == null) return;

        double y = cursorInList.Y - _groupDragPointerOffsetY;
        double minY = -_groupDragSourceHeight * 0.25;
        double maxY = Math.Max(minY, CellsList.ActualHeight - _groupDragSourceHeight * 0.75);
        y = Math.Clamp(y, minY, maxY);
        _groupDragGhostY = y;
        _groupDragGhost?.SetOffsetY(y);

        int targetIndex = CalculateGroupDropIndex(cursorInList);
        if (_groupDragCurrentIndex == targetIndex) return;

        ApplyGroupDragPreview(targetIndex);
    }

    private int CalculateGroupDropIndex(Point cursorInList)
    {
        int insertion = 0;
        for (int i = 0; i < _groupDragTargets.Length; i++)
        {
            CellDragTarget target = _groupDragTargets[i];
            if (ReferenceEquals(target.Cell, _draggedGroupCell)) continue;
            if (cursorInList.Y > target.Top + target.Height / 2.0) insertion++;
            else break;
        }

        return Math.Clamp(insertion, 0, Math.Max(0, _groupDragTargets.Length - 1));
    }

    private void ApplyGroupDragPreview(int targetIndex)
    {
        if (_draggedGroupCell == null) return;

        foreach (CellDragTarget visualTarget in _groupDragTargets)
        {
            visualTarget.Transform.BeginAnimation(TranslateTransform.YProperty, null);
            visualTarget.Transform.Y = 0;
            Panel.SetZIndex(visualTarget.Root, 0);
        }

        if (_groupDragSlotCover != null)
        {
            _groupDragSlotCover.Visibility = Visibility.Collapsed;
            _groupDragSlotCover = null;
        }

        List<FanFlyoutCell> previewCells = _groupDragOriginalCells
            .Where(c => !ReferenceEquals(c, _draggedGroupCell))
            .ToList();
        int index = Math.Clamp(targetIndex, 0, previewCells.Count);
        previewCells.Insert(index, _draggedGroupCell);

        SyncCellsToPreview(previewCells);
        OnPropertyChanged(nameof(HasCells));
        OnPropertyChanged(nameof(EmptyStateVisibility));

        UpdateLayout();
        _groupDragTargets = SnapshotCellDragTargets();
        _groupDragSourceIndex = Array.FindIndex(_groupDragTargets, t => ReferenceEquals(t.Cell, _draggedGroupCell));
        _groupDragCurrentIndex = targetIndex;

        if (_groupDragSourceIndex < 0) return;

        CellDragTarget placeholder = _groupDragTargets[_groupDragSourceIndex];
        _groupDragSourceHeight = Math.Max(placeholder.Height, 1);
        RefreshGroupDragGhost(placeholder);
        _groupDragSlotCover = placeholder.Cover;
        if (_groupDragSlotCover != null) _groupDragSlotCover.Visibility = Visibility.Visible;

        foreach (CellDragTarget visualTarget in _groupDragTargets)
            Panel.SetZIndex(visualTarget.Root, ReferenceEquals(visualTarget.Cell, _draggedGroupCell) ? 0 : 1);
    }

    private void RefreshGroupDragGhost(CellDragTarget source)
    {
        if (ReferenceEquals(_groupDragGhostSource, source.Content)) return;

        if (_groupDragGhost != null)
        {
            AdornerLayer? existingLayer = AdornerLayer.GetAdornerLayer(CellsList);
            existingLayer?.Remove(_groupDragGhost);
            _groupDragGhost = null;
        }

        AdornerLayer? layer = AdornerLayer.GetAdornerLayer(CellsList);
        if (layer == null) return;

        _groupDragGhost = new DragGhostAdorner(CellsList, source.Content, source.Left, source.Top);
        _groupDragGhostSource = source.Content;
        layer.Add(_groupDragGhost);
        _groupDragGhost.SetOffsetY(_groupDragGhostY);
    }

    private void GroupDrag_WindowPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isGroupCardDragging) return;

        FanFlyoutCell? cell = _draggedGroupCell;
        int targetIndex = CalculateGroupDropIndex(e.GetPosition(CellsList));
        List<FanFlyoutCell> originalCells = [.. _groupDragOriginalCells];
        TeardownGroupCardDrag();
        if (cell != null) ApplyGroupDrop(cell, targetIndex, originalCells);
        e.Handled = true;
    }

    private void GroupDrag_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isGroupCardDragging) CancelGroupCardDrag();
    }

    private void GroupDrag_Deactivated(object? sender, EventArgs e)
    {
        if (_isGroupCardDragging) CancelGroupCardDrag();
    }

    private void CancelGroupCardDrag()
    {
        if (!_isGroupCardDragging)
        {
            ClearGroupDragState();
            return;
        }
        TeardownGroupCardDrag();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private void TeardownGroupCardDrag()
    {
        try
        {
            foreach (CellDragTarget target in _groupDragTargets)
            {
                target.Transform.BeginAnimation(TranslateTransform.YProperty, null);
                target.Transform.Y = 0;
                Panel.SetZIndex(target.Root, 0);
            }

            if (_groupDragGhost != null)
            {
                AdornerLayer? layer = AdornerLayer.GetAdornerLayer(CellsList);
                layer?.Remove(_groupDragGhost);
                _groupDragGhost = null;
            }
            _groupDragGhostSource = null;
            _groupDragGhostY = 0;

            if (_groupDragSlotCover != null)
            {
                _groupDragSlotCover.Visibility = Visibility.Collapsed;
                _groupDragSlotCover = null;
            }

            PreviewMouseMove -= GroupDrag_WindowPreviewMouseMove;
            PreviewMouseLeftButtonUp -= GroupDrag_WindowPreviewMouseLeftButtonUp;
            LostMouseCapture -= GroupDrag_LostMouseCapture;
            Deactivated -= GroupDrag_Deactivated;
            if (Equals(Mouse.Captured, this)) ReleaseMouseCapture();
        }
        finally
        {
            ClearGroupDragState();
            _isGroupCardDragging = false;
            _draggedGroupCell = null;
            _groupDragTargets = [];
            _groupDragOriginalCells = [];
            _groupDragSourceIndex = -1;
            _groupDragCurrentIndex = -1;
            _groupDragSourceHeight = 0;
            _groupDragPointerOffsetY = 0;
        }
    }

    private void ApplyGroupDrop(FanFlyoutCell cell, int targetIndex, IReadOnlyList<FanFlyoutCell> originalCells)
    {
        List<FanFlyoutCell> orderedCells = originalCells
            .Where(c => !ReferenceEquals(c, cell))
            .ToList();
        int index = Math.Clamp(targetIndex, 0, orderedCells.Count);
        orderedCells.Insert(index, cell);

        ApplyTopLevelDisplayOrder(orderedCells);
        SaveGroupChanges();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private void ApplyTopLevelDisplayOrder(IEnumerable<FanFlyoutCell> orderedCells)
    {
        _suppressFanRebuild = true;
        try
        {
            ApplyTopLevelDisplayOrderCore(orderedCells);
        }
        finally
        {
            _suppressFanRebuild = false;
        }
    }

    private void ApplyTopLevelDisplayOrderCore(IEnumerable<FanFlyoutCell> orderedCells)
    {
        _groupNames.Clear();
        int index = 0;
        foreach (FanFlyoutCell cell in orderedCells)
        {
            if (cell.HasGroupHeader)
            {
                if (cell.GroupName == null) continue;
                FanGroup group = GetOrCreateGroupSettings(cell.GroupName);
                group.DisplayOrder = index++;
                if (!_groupNames.Any(g => string.Equals(g, cell.GroupName, StringComparison.OrdinalIgnoreCase)))
                    _groupNames.Add(cell.GroupName);
                continue;
            }

            if (cell.Fans.Count == 1)
                cell.Fans[0].FlyoutDisplayOrder = index++;
        }
    }

    private static void ApplyGroupedFanDisplayOrders(IEnumerable<FanFlyoutCell> orderedCells)
    {
        foreach (FanFlyoutCell cell in orderedCells)
        {
            if (!cell.HasGroupHeader) continue;
            for (int i = 0; i < cell.Fans.Count; i++)
                cell.Fans[i].FlyoutDisplayOrder = i;
        }
    }

    private void CancelFanCardDrag()
    {
        if (!_isFanCardDragging)
        {
            ClearFanDragState();
            return;
        }
        TeardownFanCardDrag();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private void TeardownFanCardDrag()
    {
        try
        {
            foreach (FanDragTarget target in _fanDragTargets)
            {
                target.Transform.BeginAnimation(TranslateTransform.YProperty, null);
                target.Transform.Y = 0;
                Panel.SetZIndex(target.Root, 0);
            }

            if (_fanDragGhost != null)
            {
                AdornerLayer? layer = AdornerLayer.GetAdornerLayer(CellsList);
                layer?.Remove(_fanDragGhost);
                _fanDragGhost = null;
            }
            _fanDragGhostSource = null;
            _fanDragGhostY = 0;

            if (_fanDragSlotCover != null)
            {
                _fanDragSlotCover.Visibility = Visibility.Collapsed;
                _fanDragSlotCover = null;
            }
            if (_fanDragDropSlotCover != null)
            {
                _fanDragDropSlotCover.Visibility = Visibility.Collapsed;
                _fanDragDropSlotCover = null;
            }

            PreviewMouseMove -= FanDrag_WindowPreviewMouseMove;
            PreviewMouseLeftButtonUp -= FanDrag_WindowPreviewMouseLeftButtonUp;
            LostMouseCapture -= FanDrag_LostMouseCapture;
            Deactivated -= FanDrag_Deactivated;
            if (Equals(Mouse.Captured, this)) ReleaseMouseCapture();
        }
        finally
        {
            _isFanCardDragging = false;
            _draggedFan = null;
            _fanDragTargets = [];
            _fanDropCells = [];
            _fanDragOriginalCells = [];
            _fanDragPreviewTarget = null;
            _fanDragSourceIndex = -1;
            _fanDragSourceGroupName = null;
            _fanDragSourceTop = 0;
            _fanDragSourceHeight = 0;
            _fanDragPointerOffsetY = 0;
        }
    }

    private void ApplyFanDrop(Fan fan, FanDropTarget target, IReadOnlyList<FanFlyoutCell> originalCells)
    {
        List<FanFlyoutCell> desiredCells = BuildFanDropCells(target, originalCells, fan);

        _suppressFanRebuild = true;
        try
        {
            foreach (FanFlyoutCell cell in desiredCells)
            {
                foreach (Fan cellFan in cell.Fans)
                    cellFan.Group = cell.GroupName;
            }

            if (target.Kind == FanDropTargetKind.Group && target.GroupName != null)
            {
                FanGroup group = GetOrCreateGroupSettings(target.GroupName);
                fan.CurrentControlMode = group.CurrentControlMode;
                if (group.CurrentControlMode == FanControlMode.Manual)
                    ApplyGroupManualValueToFan(fan, group.FanDisplayedValue);
            }

            ApplyTopLevelDisplayOrderCore(desiredCells);
            ApplyGroupedFanDisplayOrders(desiredCells);
        }
        finally
        {
            _suppressFanRebuild = false;
        }

        SaveGroupChanges();
        RebuildCells();
        if (IsVisible) PositionNearTray();
    }

    private void LoadGroupCatalog()
    {
        _groupNames.Clear();
        _groupSettingsByName.Clear();
        if (_appSettings == null) return;

        foreach (FanGroup group in _appSettings.FanGroups
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .OrderBy(g => g.DisplayOrder)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (_groupNames.Any(existing => string.Equals(existing, group.Name, StringComparison.OrdinalIgnoreCase)))
                continue;
            _groupSettingsByName[group.Name] = group;
            FanGroup.Register(group);
            _groupNames.Add(group.Name);
        }
    }

    private void ClearFanDragState()
    {
        _fanDragCandidate = null;
        _fanDragCandidateRoot = null;
        _fanDragStartPoint = null;
    }

    private void ClearGroupDragState()
    {
        _groupDragCandidate = null;
        _groupDragCandidateRoot = null;
        _groupDragStartPoint = null;
    }

    private static bool IsDragSuppressedByInteractiveChild(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is FrameworkElement { Name: "FanNameEdit" }) return true;
            if (source is TextBox) return true;
            if (source is Slider or Button or Thumb or RepeatButton) return true;
            source = GetTreeParent(source);
        }
        return false;
    }

    private static bool IsInsideNamedAncestor(DependencyObject? source, string name)
    {
        while (source != null)
        {
            if (source is FrameworkElement element && element.Name == name) return true;
            source = GetTreeParent(source);
        }
        return false;
    }

    private static T? FindNamedAncestor<T>(DependencyObject? source, string name)
        where T : FrameworkElement
    {
        while (source != null)
        {
            if (source is T typed && typed.Name == name) return typed;
            source = GetTreeParent(source);
        }
        return null;
    }

    private static IEnumerable<T> FindNamedDescendants<T>(DependencyObject parent, string name)
        where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed && typed.Name == name) yield return typed;

            foreach (T descendant in FindNamedDescendants<T>(child, name))
                yield return descendant;
        }
    }

    private static T? FindNamedDescendant<T>(DependencyObject parent, string name)
        where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed && typed.Name == name) return typed;

            T? found = FindNamedDescendant<T>(child, name);
            if (found != null) return found;
        }
        return null;
    }

    // Undock click toggle. _undockButtonDragOccurred is set in PreviewMouseMove when motion
    // exceeds the drag threshold so a drag-release doesn't also trigger Click's toggle path.
    private void UndockButton_Click(object sender, RoutedEventArgs e)
    {
        if (_undockButtonDragOccurred) { _undockButtonDragOccurred = false; return; }
        if (_isUndocked) Redock();
        else UndockToSavedPosition();
    }

    private void UndockButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _undockButtonDragOccurred = false;
        double snapTolerance = CaptureDockedPosition();
        _dragHelper.BeginDrag(e.GetPosition(this), _dockedLeft, _dockedTop, snapTolerance);
        UndockButton.CaptureMouse();
    }

    private void UndockButton_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (!UndockButton.IsMouseCaptured) return;

        (double naturalX, double naturalY) = _dragHelper.ComputeNatural(e.GetPosition(this));
        if (!_dragHelper.ExceedsThreshold(naturalX, naturalY, DragThreshold)) return;

        _undockButtonDragOccurred = true;
        _dragHelper.ApplyDragPosition(naturalX, naturalY);
    }

    private void UndockButton_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Only release capture when the gesture was a drag: a plain click needs the capture to
        // still be held when ButtonBase.OnMouseLeftButtonUp runs in the bubble phase, because it
        // computes shouldClick = IsPressed && IsMouseCaptured before releasing capture itself.
        // Releasing here unconditionally kills the Click event and Redock never fires.
        if (!_undockButtonDragOccurred) return;
        UndockButton.ReleaseMouseCapture();

        if (_dragHelper.IsCurrentlySnapped)
        {
            IsUndocked = false;
            if (_appSettings != null)
            {
                _appSettings.FlyoutUndocked = false;
                _appSettings.Save();
            }
            Left = _dockedLeft;
            Top = _dockedTop;
        }
        else SaveUndockedPosition();
    }

    // Background drag: only active when already undocked. Lets the user reposition the floating
    // window by dragging anywhere on the card chrome. Capture target is the Border that raised
    // the event (sender) — not the Window — so the MouseMove / MouseUp handlers on the same
    // Border continue to fire while the cursor is captured. Capturing the Window instead routes
    // subsequent events to the Window directly, and the Border's MoveUp handlers never see them.
    private void RootCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isUndocked) return;
        if (ConfirmOverlay.Visibility == Visibility.Visible) return;
        DependencyObject? original = e.OriginalSource as DependencyObject;
        if (IsInsideNamedAncestor(original, "FanDragRoot")) return;
        if (IsInsideNamedAncestor(original, "CellDropRoot")) return;
        if (IsDragSuppressedByInteractiveChild(original)) return;
        if (sender is not IInputElement el) return;

        double snapTolerance = CaptureDockedPosition();
        _isDraggingFromBackground = true;
        _dragHelper.BeginDrag(e.GetPosition(this), _dockedLeft, _dockedTop, snapTolerance);
        Mouse.Capture(el);
        // Marked handled so the routed event stops at the RootCard instead of bubbling up to the
        // Window. Otherwise activation / focus side-effects can fire and fight the drag.
        e.Handled = true;
    }

    private void RootCard_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingFromBackground) return;
        // If the button was released off-window (no MouseUp ever reaches us) we'd otherwise
        // keep dragging the window around with the released cursor. Bail and let the next
        // MouseUp (whenever it arrives) clean up state.
        if (e.LeftButton != MouseButtonState.Pressed) return;

        (double naturalX, double naturalY) = _dragHelper.ComputeNatural(e.GetPosition(this));
        _dragHelper.ApplyDragPosition(naturalX, naturalY);
    }

    private void RootCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingFromBackground) return;

        Mouse.Capture(null);
        _isDraggingFromBackground = false;

        if (_dragHelper.IsCurrentlySnapped) Redock();
        else SaveUndockedPosition();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        ForceCloseAllFanPropertiesWindows();
        base.OnClosing(e);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // Height changes are common during startup fan discovery. Re-anchor the docked flyout so
        // new cells grow away from the tray instead of pushing the bottom edge off-screen.
        if (IsVisible && sizeInfo.HeightChanged) PositionNearTray();
    }

    private void RootCardContent_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateRootCardContentClip();

    private void RootCardCornerRadiusChanged(object? sender, EventArgs e) => UpdateRootCardContentClip();

    private void UpdateRootCardContentClip()
    {
        double width = RootCardContent.ActualWidth;
        double height = RootCardContent.ActualHeight;
        if (width <= 0 || height <= 0) return;

        Thickness border = RootCard.BorderThickness;
        double borderInset = Math.Max(Math.Max(border.Left, border.Top), Math.Max(border.Right, border.Bottom));
        double radius = Math.Max(0, RootCard.CornerRadius.TopLeft - borderInset);
        radius = Math.Min(radius, Math.Min(width, height) / 2);

        RootCardContent.Clip = radius <= 0
            ? new RectangleGeometry(new Rect(0, 0, width, height))
            : new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
    }

    // Wheel handler for the per-fan slider. Steps the displayed target in the active unit and
    // clamps to the active slider range. Marks the event handled so the cell-list ScrollViewer
    // doesn't also scroll.
    private void Slider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not Fan fan) return;

        int step = fan.RPMMode ? 50 : 2;
        int next = Math.Clamp(
            fan.FanDisplayedValue + (e.Delta > 0 ? step : -step),
            0,
            fan.FanSliderMaximum);
        fan.FanDisplayedValue = next;
        e.Handled = true;
    }

    private sealed class FanDragTarget(
        Fan fan,
        string? groupName,
        FrameworkElement root,
        FrameworkElement content,
        UIElement? cover,
        TranslateTransform transform,
        double left,
        double top,
        double height)
    {
        public Fan Fan { get; } = fan;
        public string? GroupName { get; } = groupName;
        public FrameworkElement Root { get; } = root;
        public FrameworkElement Content { get; } = content;
        public UIElement? Cover { get; } = cover;
        public TranslateTransform Transform { get; } = transform;
        public double Left { get; } = left;
        public double Top { get; } = top;
        public double Height { get; } = height;
    }

    private sealed class CellDragTarget(
        FanFlyoutCell cell,
        FrameworkElement root,
        FrameworkElement content,
        UIElement? cover,
        TranslateTransform transform,
        double left,
        double top,
        double height)
    {
        public FanFlyoutCell Cell { get; } = cell;
        public FrameworkElement Root { get; } = root;
        public FrameworkElement Content { get; } = content;
        public UIElement? Cover { get; } = cover;
        public TranslateTransform Transform { get; } = transform;
        public double Left { get; } = left;
        public double Top { get; } = top;
        public double Height { get; } = height;
    }

    private enum FanDropTargetKind
    {
        TopLevel,
        Group,
    }

    private readonly record struct FanDropCell(FanFlyoutCell Cell, string? GroupName, double Top, double Bottom);

    private readonly record struct FanDropTarget(FanDropTargetKind Kind, string? GroupName, int Index);

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal static class FrameworkElementExtensions
{
    // Walks up the visual tree until it hits a Window, or returns null. Used by the critical-
    // element clamp so callers don't have to pre-compute the host window reference.
    public static Window? FindAncestorWindow(this FrameworkElement element)
    {
        DependencyObject? current = element;
        while (current != null)
        {
            if (current is Window w) return w;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
