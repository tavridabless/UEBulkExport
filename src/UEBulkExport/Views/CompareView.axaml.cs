using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using UEBulkExport.Gui.ViewModels;

namespace UEBulkExport.Gui.Views;

public sealed partial class CompareView : UserControl
{
    public CompareView()
    {
        InitializeComponent();
        CompareLayout.SizeChanged += (_, e) => ArrangeSources(e.NewSize);
        ResultsCard.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) ArrangeSources(CompareLayout.Bounds.Size);
        };
    }

    private void ArrangeSources(Size available)
    {
        var stacked = available.Width < 720;
        SourcesGrid.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        SourcesGrid.ColumnSpacing = stacked ? 0 : 12;
        SourcesGrid.RowSpacing = stacked ? 8 : 0;
        Grid.SetRow(AfterCard, stacked ? 1 : 0);
        Grid.SetColumn(AfterCard, stacked ? 0 : 1);
        // Keep the result list usable when the sources are reopened at minimum window height.
        SourcesViewport.MaxHeight = ResultsCard.IsVisible
            ? Math.Clamp(available.Height * 0.21, 108, 220)
            : Math.Clamp(available.Height * 0.58, 200, 400);
    }

    private void OnChangeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None ||
            e.Source is not Visual source || source.FindAncestorOfType<CheckBox>(includeSelf: true) is not null)
            return;

        var row = source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as CompareRow
                  ?? ChangesList.SelectedItem as CompareRow;
        if (row is null) return;
        row.IsSelected = !row.IsSelected;
        e.Handled = true;
    }
}
