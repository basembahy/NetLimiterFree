using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using NetLimiterPro.Core.Models;

namespace NetLimiterPro.App.Dialogs;

public partial class FilterEditorWindow : Window
{
    public TrafficFilter Filter { get; private set; }
    private readonly ObservableCollection<FilterCondition> _conditions = new();

    public FilterEditorWindow(TrafficFilter? existing)
    {
        InitializeComponent();
        Filter = existing ?? new TrafficFilter();

        ColField.ItemsSource = Enum.GetValues<FilterField>();
        ColOp.ItemsSource = Enum.GetValues<FilterOperator>();

        TxtName.Text = Filter.Name;
        TxtDesc.Text = Filter.Description;
        ChkIgnoreLimits.IsChecked = Filter.IgnoreLimits;
        ChkIgnoreTraffic.IsChecked = Filter.IgnoreTraffic;
        CmbMatchMode.SelectedIndex = Filter.MatchMode == FilterMatchMode.MatchAny ? 1 : 0;

        foreach (var c in Filter.Conditions)
            _conditions.Add(new FilterCondition { Field = c.Field, Operator = c.Operator, Value = c.Value });

        if (_conditions.Count == 0)
            _conditions.Add(new FilterCondition { Field = FilterField.RemotePort, Operator = FilterOperator.InCidrOrRange, Value = "80,443" });

        GridConditions.ItemsSource = _conditions;
    }

    private void BtnAddCond_Click(object sender, RoutedEventArgs e)
    {
        _conditions.Add(new FilterCondition { Field = FilterField.RemoteIp, Operator = FilterOperator.InCidrOrRange, Value = "" });
    }

    private void BtnRemoveCond_Click(object sender, RoutedEventArgs e)
    {
        if (GridConditions.SelectedItem is FilterCondition cond)
            _conditions.Remove(cond);
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtName.Text))
        {
            MessageBox.Show("Please enter a filter name.", "Filter Editor", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Filter.Name = TxtName.Text.Trim();
        Filter.Description = TxtDesc.Text.Trim();
        Filter.IgnoreLimits = ChkIgnoreLimits.IsChecked == true;
        Filter.IgnoreTraffic = ChkIgnoreTraffic.IsChecked == true;
        Filter.MatchMode = CmbMatchMode.SelectedIndex == 1 ? FilterMatchMode.MatchAny : FilterMatchMode.MatchAll;
        Filter.Conditions = _conditions.Where(c => !string.IsNullOrWhiteSpace(c.Value)).ToList();

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
