using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using NetLimiterPro.Core.Models;

namespace NetLimiterPro.App.ViewModels;

public enum ActivityRowKind
{
    Computer = 0,
    Application = 1,
    Connection = 2
}

public class ActivityRowItem : INotifyPropertyChanged
{
    public string RowId { get; set; } = "";
    public ActivityRowKind Kind { get; set; }
    public string AppKey { get; set; } = "";
    public string AppPath { get; set; } = "";
    public string AppName { get; set; } = "";
    public string RemoteIp { get; set; } = "";
    public int RemotePort { get; set; }
    public int PrimaryPid { get; set; }

    public AppActivitySnapshot? AppSnapshot { get; set; }
    public ConnectionSnapshot? ConnectionSnapshot { get; set; }

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set => SetField(ref _icon, value); }

    private string _displayName = "";
    public string DisplayName { get => _displayName; set => SetField(ref _displayName, value); }

    private string _subtitle = "";
    public string Subtitle { get => _subtitle; set => SetField(ref _subtitle, value); }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (SetField(ref _isExpanded, value)) OnPropertyChanged(nameof(ExpanderGlyph)); }
    }

    private bool _hasChildren;
    public bool HasChildren
    {
        get => _hasChildren;
        set { if (SetField(ref _hasChildren, value)) OnPropertyChanged(nameof(ExpanderVisibility)); }
    }

    public string ExpanderGlyph => IsExpanded ? "▾" : "▸";
    public Visibility ExpanderVisibility => HasChildren ? Visibility.Visible : Visibility.Hidden;
    public Thickness IndentMargin => Kind switch
    {
        ActivityRowKind.Computer => new Thickness(0, 0, 0, 0),
        ActivityRowKind.Application => new Thickness(14, 0, 0, 0),
        _ => new Thickness(38, 0, 0, 0)
    };

    public FontWeight RowFontWeight => Kind == ActivityRowKind.Computer ? FontWeights.Bold :
                                       Kind == ActivityRowKind.Application ? FontWeights.SemiBold : FontWeights.Normal;

    private string _dlRateText = "0 B/s";
    public string DlRateText { get => _dlRateText; set => SetField(ref _dlRateText, value); }

    private string _ulRateText = "0 B/s";
    public string UlRateText { get => _ulRateText; set => SetField(ref _ulRateText, value); }

    private double _dlBarWidth;
    public double DlBarWidth { get => _dlBarWidth; set => SetField(ref _dlBarWidth, value); }

    private double _ulBarWidth;
    public double UlBarWidth { get => _ulBarWidth; set => SetField(ref _ulBarWidth, value); }

    private bool _dlLimitEnabled;
    public bool DlLimitEnabled { get => _dlLimitEnabled; set => SetField(ref _dlLimitEnabled, value); }

    private string _dlLimitText = "—";
    public string DlLimitText { get => _dlLimitText; set => SetField(ref _dlLimitText, value); }

    private long _dlLimitBps;
    public long DlLimitBps { get => _dlLimitBps; set => SetField(ref _dlLimitBps, value); }

    private bool _ulLimitEnabled;
    public bool UlLimitEnabled { get => _ulLimitEnabled; set => SetField(ref _ulLimitEnabled, value); }

    private string _ulLimitText = "—";
    public string UlLimitText { get => _ulLimitText; set => SetField(ref _ulLimitText, value); }

    private long _ulLimitBps;
    public long UlLimitBps { get => _ulLimitBps; set => SetField(ref _ulLimitBps, value); }

    private bool _priorityEnabled;
    public bool PriorityEnabled { get => _priorityEnabled; set => SetField(ref _priorityEnabled, value); }

    private string _priorityLabel = "Normal";
    public string PriorityLabel { get => _priorityLabel; set => SetField(ref _priorityLabel, value); }

    private PriorityLevel _priorityLevel = PriorityLevel.Normal;
    public PriorityLevel PriorityLevel { get => _priorityLevel; set => SetField(ref _priorityLevel, value); }

    private string _blockerLabel = "Default";
    public string BlockerLabel { get => _blockerLabel; set => SetField(ref _blockerLabel, value); }

    private Brush _blockerBrush = Brushes.Gray;
    public Brush BlockerBrush { get => _blockerBrush; set => SetField(ref _blockerBrush, value); }

    private bool _blockerEnabled;
    public bool BlockerEnabled { get => _blockerEnabled; set => SetField(ref _blockerEnabled, value); }

    private BlockerAction? _blockerAction;
    public BlockerAction? BlockerAction { get => _blockerAction; set => SetField(ref _blockerAction, value); }

    private string _dlTotalText = "0 B";
    public string DlTotalText { get => _dlTotalText; set => SetField(ref _dlTotalText, value); }

    private string _ulTotalText = "0 B";
    public string UlTotalText { get => _ulTotalText; set => SetField(ref _ulTotalText, value); }

    private string _zoneText = "";
    public string ZoneText { get => _zoneText; set => SetField(ref _zoneText, value); }

    private string _ruleBadges = "";
    public string RuleBadges { get => _ruleBadges; set => SetField(ref _ruleBadges, value); }

    public Visibility ShowPriorityControl => Kind == ActivityRowKind.Application ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ShowBlockerControl => Kind != ActivityRowKind.Computer ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
