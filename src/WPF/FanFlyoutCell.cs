using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using FanControlTrayAppWPF.Models;
using FanControlTrayAppWPF.Visuals;

namespace FanControlTrayAppWPF.WPF;

// One row in the FanFlyout's cell list. Wraps either a single ungrouped Fan, a named group
// containing one or more Fans, or an empty named group waiting for a drop.
//
// Architecture mirrors VolumeFlyoutCell: the cell owns a filtered ObservableCollection of items
// that the XAML ItemsControl inside binds to.
public class FanFlyoutCell : INotifyPropertyChanged
{
    private readonly int _groupDisplayedValueWidth = 44;
    private readonly int _groupSliderMaximum = 100;

    public event PropertyChangedEventHandler? PropertyChanged;

    // Null when the cell is a standalone ungrouped fan. Non-null when the cell represents a group.
    public FanGroup? GroupSettings { get; }

    public string? GroupName => GroupSettings?.Name;

    public bool HasGroupHeader => GroupName != null;

    public bool IsEmptyGroup => HasGroupHeader && Fans.Count == 0;

    public bool IsGroupCollapsed => GroupSettings?.IsCollapsed ?? false;

    public Visibility GroupFansVisibility =>
        HasGroupHeader && IsGroupCollapsed ? Visibility.Collapsed : Visibility.Visible;

    public string GroupExpansionGlyph =>
        IsGroupCollapsed ? GlyphCatalog.COLLAPSED : GlyphCatalog.EXPANDED;

    public string GroupExpansionTooltip =>
        IsGroupCollapsed ? "Expand group" : "Collapse group";

    public FanControlMode GroupCurrentControlMode
    {
        get => GroupSettings?.CurrentControlMode ?? FanControlMode.Manual;
        set
        {
            if (GroupSettings == null) return;
            GroupSettings.CurrentControlMode = value;
        }
    }

    public int GroupFanDisplayedValue
    {
        get => GroupSettings?.FanDisplayedValue ?? 50;
        set
        {
            if (GroupSettings == null) return;
            GroupSettings.FanDisplayedValue = value;
        }
    }

    public string GroupFanDisplayedValueText => $"{GroupFanDisplayedValue}%";

    public int GroupFanDisplayedValueSlotWidth => _groupDisplayedValueWidth;

    public int GroupFanSliderMaximum => _groupSliderMaximum;

    public string ActiveCurveText
    {
        get
        {
            if (GroupSettings != null) return GroupSettings.AssignedCurveDisplayLabel;
            if (Fans.Count == 0) return "Curve: None";

            string first = Fans[0].AssignedCurveDisplayLabel;
            foreach (Fan fan in Fans)
                if (!string.Equals(first, fan.AssignedCurveDisplayLabel, StringComparison.Ordinal))
                    return "Mixed curves";

            return first;
        }
    }

    public ObservableCollection<Fan> Fans { get; }

    public FanFlyoutCell(FanGroup? groupSettings, IEnumerable<Fan> fans)
    {
        GroupSettings = groupSettings;
        if (GroupSettings != null)
            PropertyChangedEventManager.AddHandler(GroupSettings, OnGroupSettingsPropertyChanged, string.Empty);

        Fans = new ObservableCollection<Fan>(fans);
        Fans.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsEmptyGroup));
            OnPropertyChanged(nameof(ActiveCurveText));
        };
    }

    private void OnGroupSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(FanGroup.Name):
                OnPropertyChanged(nameof(GroupName));
                OnPropertyChanged(nameof(HasGroupHeader));
                OnPropertyChanged(nameof(GroupFansVisibility));
                break;
            case nameof(FanGroup.IsCollapsed):
                OnPropertyChanged(nameof(IsGroupCollapsed));
                OnPropertyChanged(nameof(GroupFansVisibility));
                OnPropertyChanged(nameof(GroupExpansionGlyph));
                OnPropertyChanged(nameof(GroupExpansionTooltip));
                break;
            case nameof(FanGroup.CurrentControlMode):
                OnPropertyChanged(nameof(GroupCurrentControlMode));
                break;
            case nameof(FanGroup.FanDisplayedValue):
                OnPropertyChanged(nameof(GroupFanDisplayedValue));
                OnPropertyChanged(nameof(GroupFanDisplayedValueText));
                break;
            case nameof(FanGroup.AssignedCurveName):
            case nameof(FanGroup.AssignedCurveDisplayLabel):
                OnPropertyChanged(nameof(ActiveCurveText));
                break;
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
