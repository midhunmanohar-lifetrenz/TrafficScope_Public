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

    void OnDownload(object? sender, RoutedEventArgs e) { Vm.Accepted = true; Close(); }
    void OnCancel(object? sender, RoutedEventArgs e) { Vm.Accepted = false; Close(); }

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
        var table = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, BorderThickness = new Thickness(1), Child = grid, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        table.Bind(Border.BackgroundProperty, this.GetResourceObservable("TsWindow"));
        table.Bind(Border.BorderBrushProperty, this.GetResourceObservable("TsBorder"));
        PreviewHost.Content = table;
    }

    void Add(Grid grid, int row, int col, string text, bool isHeader)
    {
        var shown = text.Replace("\r", " ").Replace("\n", " ");
        var label = new TextBlock
        {
            Text = shown.Length == 0 ? " " : shown, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center,
        };
        if (!isHeader && shown.Length == 0) label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TsMuted"));
        var cell = new Border { BorderThickness = new Thickness(0, 0, 1, 1), Padding = new Thickness(12, 7), Child = label };
        cell.Bind(Border.BorderBrushProperty, this.GetResourceObservable("TsBorder"));
        if (isHeader) cell.Bind(Border.BackgroundProperty, this.GetResourceObservable("TsSheet"));
        ToolTip.SetTip(cell, shown.Length > 30 ? shown : null);
        Grid.SetRow(cell, row); Grid.SetColumn(cell, col);
        grid.Children.Add(cell);
    }
}
