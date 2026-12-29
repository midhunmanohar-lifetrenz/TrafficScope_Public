using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TrafficScope.Core;
using TrafficScope.ViewModels;

namespace TrafficScope;

public partial class CsvExportWindow : Window
{
    public CsvExportWindow() { InitializeComponent(); }

    public CsvExportWindow(CsvExportVm vm) : this()
    {
        DataContext = vm;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CsvExportVm.Preview)) ShowPreview(vm.Preview); };
        ShowPreview(vm.Preview);
    }

    CsvExportVm Vm => (CsvExportVm)DataContext!;

    void OnDownload(object? sender, RoutedEventArgs e) { Vm.Choice = CsvAction.Download; Close(); }
    void OnCopy(object? sender, RoutedEventArgs e) { Vm.Choice = CsvAction.Copy; Close(); }
    void OnCancel(object? sender, RoutedEventArgs e) { Vm.Choice = CsvAction.None; Close(); }

    /// <summary>Draws the preview as a small spreadsheet: a shaded header row and gridlines, in the current theme's colours.</summary>
    void ShowPreview(CsvPreview? p)
    {
        if (p == null) { PreviewHost.Content = null; return; }
        var grid = new Grid();
        for (var c = 0; c < p.Columns.Count; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        for (var r = 0; r <= p.Rows.Count; r++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var c = 0; c < p.Columns.Count; c++)
        {
            Add(grid, 0, c, p.Columns[c], true);
            for (var r = 0; r < p.Rows.Count; r++) Add(grid, r + 1, c, p.Rows[r][c], false);
        }
        var table = new Border { Child = grid, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top };
        // After the first layout, keep each column at least as wide as its content and share any spare width,
        // so a narrow table fills the card instead of leaving an empty strip on the right.
        void Stretch(object? s, EventArgs e)
        {
            grid.LayoutUpdated -= Stretch;
            for (var c = 0; c < grid.ColumnDefinitions.Count; c++)
            {
                var w = grid.ColumnDefinitions[c].ActualWidth;
                grid.ColumnDefinitions[c] = new ColumnDefinition(1, GridUnitType.Star) { MinWidth = w };
            }
        }
        grid.LayoutUpdated += Stretch;
        table.Bind(Border.BackgroundProperty, this.GetResourceObservable("Surface"));
        PreviewHost.Content = table;
    }

    void Add(Grid grid, int row, int col, string text, bool isHeader)
    {
        var shown = text.Replace("\r", " ").Replace("\n", " ");
        var label = new TextBlock
        {
            Text = shown.Length == 0 ? " " : shown, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
        };
        if (!isHeader && shown.Length == 0) label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        if (isHeader) label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("InkSoft"));
        var cell = new Border { BorderThickness = new Thickness(0, 0, 1, 1), Padding = new Thickness(10, 5), Child = label };
        cell.Bind(Border.BorderBrushProperty, this.GetResourceObservable("LineBrush"));
        if (isHeader) cell.Bind(Border.BackgroundProperty, this.GetResourceObservable("Raised"));
        ToolTip.SetTip(cell, shown.Length > 30 ? shown : null);
        Grid.SetRow(cell, row); Grid.SetColumn(cell, col);
        grid.Children.Add(cell);
    }
}
