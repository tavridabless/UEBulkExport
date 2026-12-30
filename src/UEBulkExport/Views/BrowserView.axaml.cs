using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using UEBulkExport.Gui.ViewModels;

namespace UEBulkExport.Gui.Views;

internal enum BrowserDetailsLayout { Hidden, Sidebar, Below }

public sealed partial class BrowserView : UserControl
{
    private BrowserViewModel? _boundModel;
    private bool _isAttached;
    private BrowserDetailsLayout? _detailsLayout;

    public BrowserView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnSizeChanged;
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    internal static BrowserDetailsLayout GetDetailsLayout(double width, bool hasDetail) =>
        width >= 900 ? BrowserDetailsLayout.Sidebar
        : hasDetail ? BrowserDetailsLayout.Below : BrowserDetailsLayout.Hidden;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        BindModel();
        UpdateDetailsLayout();
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateDetailsLayout();

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttached = true;
        BindModel();
        UpdateDetailsLayout();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        BindModel();
    }

    private void BindModel()
    {
        var model = _isAttached ? DataContext as BrowserViewModel : null;
        if (ReferenceEquals(_boundModel, model)) return;
        if (_boundModel is not null) _boundModel.PropertyChanged -= OnModelPropertyChanged;
        _boundModel = model;
        if (_boundModel is not null) _boundModel.PropertyChanged += OnModelPropertyChanged;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BrowserViewModel.HasDetail) or null or "") UpdateDetailsLayout();
    }

    private void UpdateDetailsLayout()
    {
        var inlineActions = Bounds.Width >= 700;
        Grid.SetColumn(BrowserActions, inlineActions ? 1 : 0);
        Grid.SetRow(BrowserActions, inlineActions ? 0 : 1);
        BrowserActions.Margin = inlineActions ? default : new Thickness(0, 6, 0, 0);

        var layout = GetDetailsLayout(Bounds.Width, DataContext is BrowserViewModel { HasDetail: true });
        if (_detailsLayout == layout) return;
        _detailsLayout = layout;

        var below = layout == BrowserDetailsLayout.Below;
        var sidebar = layout == BrowserDetailsLayout.Sidebar;
        BrowserPanes.ColumnDefinitions[3].Width = new GridLength(sidebar ? 10 : 0);
        BrowserPanes.ColumnDefinitions[4].Width = new GridLength(sidebar ? 190 : 0);
        Grid.SetRow(DetailsCard, below ? 1 : 0);
        Grid.SetColumn(DetailsCard, below ? 0 : 4);
        Grid.SetColumnSpan(DetailsCard, below ? 5 : 1);
        DetailsCard.MaxHeight = below ? 112 : double.PositiveInfinity;
        DetailsCard.Margin = below ? new Thickness(0, 10, 0, 0) : default;
        DetailsCard.Padding = below ? new Thickness(14, 10) : new Thickness(18, 16);
        DetailsCard.Classes.Set("CompactDetails", below);
        DetailsFields.ColumnDefinitions[1].Width = below ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        DetailsFields.ColumnSpacing = below ? 16 : 0;
        DetailsFields.RowSpacing = below ? 0 : 4;
        Grid.SetColumn(DetailsPaths, below ? 1 : 0);
        Grid.SetRow(DetailsPaths, below ? 0 : 1);
        DetailsCard.IsVisible = layout != BrowserDetailsLayout.Hidden;
    }

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is BrowserViewModel vm && e.Source is Visual source &&
            source.FindAncestorOfType<CheckBox>(includeSelf: true) is null &&
            source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is BrowserRow { IsFolder: true } row)
        {
            vm.OpenRowCommand.Execute(row);
            e.Handled = true;
        }
    }

    private void OnRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || DataContext is not BrowserViewModel vm ||
            e.Source is not Visual source || source.FindAncestorOfType<CheckBox>(includeSelf: true) is not null)
            return;

        var row = source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as BrowserRow ?? vm.FocusedRow;
        if (e.Key == Key.Enter && row is { IsFolder: true })
        {
            vm.OpenRowCommand.Execute(row);
            e.Handled = true;
        }
        else if (e.Key == Key.Space && row is not null)
        {
            row.IsChecked = !row.IsChecked;
            e.Handled = true;
        }
    }

    private async void OnCopyPath(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not BrowserViewModel vm || string.IsNullOrEmpty(vm.DetailPath)) return;
        await vm.CopyFocusedPathAsync(TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard
            ? clipboard.SetTextAsync : null);
    }
}
