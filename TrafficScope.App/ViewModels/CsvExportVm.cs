using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TrafficScope.Core;

namespace TrafficScope.ViewModels;

/// <summary>Two sources are the same list when they point at the same place (rows and fields may be counted differently).</summary>
public sealed class CsvSourceComparer : IEqualityComparer<CsvSource>
{
    public static readonly CsvSourceComparer Instance = new();
    public bool Equals(CsvSource? a, CsvSource? b) => a != null && b != null && a.WholeBody == b.WholeBody && a.Path.SequenceEqual(b.Path);
    public int GetHashCode(CsvSource s) => s.Path.Count;
}

public enum CsvAction { None, Download, Copy }

/// <summary>One list the user can download, shown as a card on the left of the Download as CSV window.</summary>
public partial class CsvListItemVm : ObservableObject
{
    public CsvListItemVm(CsvSource source) { Source = source; }
    public CsvSource Source { get; }
    public string Label => Source.Label;
    public string Detail => Source.WholeBody ? "Every field in one row" : Source.Detail;
    [ObservableProperty] bool _isSelected;
}

/// <summary>
/// The Download as CSV window: choose a list, see the first rows exactly as the file will hold them,
/// then download. The window only decides what to save; the main view model asks where and writes the file.
/// </summary>
public partial class CsvExportVm : ObservableObject
{
    public const int PreviewRows = 6;
    readonly byte[] _body;
    readonly Func<CsvSource, string> _fileName;
    int _version;

    public CsvExportVm(string subtitle, byte[] body, IReadOnlyList<CsvSource> sources, CsvSource? preselect, Func<CsvSource, string> fileName)
    {
        Subtitle = subtitle; _body = body; _fileName = fileName;
        foreach (var s in sources) Lists.Add(new CsvListItemVm(s));
        Selected = Lists.FirstOrDefault(l => preselect != null && CsvSourceComparer.Instance.Equals(l.Source, preselect)) ?? Lists.FirstOrDefault();
    }

    public string Subtitle { get; }
    public ObservableCollection<CsvListItemVm> Lists { get; } = new();
    public bool ShowLists => Lists.Count > 1;

    [ObservableProperty] CsvListItemVm? _selected;
    [ObservableProperty] CsvPreview? _preview;
    [ObservableProperty] bool _previewLoading;
    [ObservableProperty] string _previewError = "";

    /// <summary>Completes when the preview for the current choice is ready (tests wait on it).</summary>
    public Task PreviewReady { get; private set; } = Task.CompletedTask;

    /// <summary>What the user chose: Download CSV, Copy table, or nothing (Cancel or closing the window).</summary>
    public CsvAction Choice { get; set; }
    public bool Accepted => Choice == CsvAction.Download;

    public string FileName => Selected == null ? "" : _fileName(Selected.Source);
    public string SizeText => Preview == null ? "" :
        $"{Preview.TotalRows:N0} row{(Preview.TotalRows == 1 ? "" : "s")} × {Preview.Columns.Count:N0} column{(Preview.Columns.Count == 1 ? "" : "s")}";
    public string MoreRowsText => Preview is { } p && p.TotalRows > p.Rows.Count
        ? $"Showing the first {p.Rows.Count} of {p.TotalRows:N0} rows. The file has all of them." : "";
    public bool CanDownload => Selected != null && Preview != null && PreviewError.Length == 0;

    partial void OnSelectedChanged(CsvListItemVm? value)
    {
        foreach (var l in Lists) l.IsSelected = l == value;
        OnPropertyChanged(nameof(FileName));
        LoadPreview();
    }

    partial void OnPreviewChanged(CsvPreview? value)
    {
        OnPropertyChanged(nameof(SizeText)); OnPropertyChanged(nameof(MoreRowsText)); OnPropertyChanged(nameof(CanDownload));
    }

    partial void OnPreviewErrorChanged(string value) => OnPropertyChanged(nameof(CanDownload));

    void LoadPreview()
    {
        var version = ++_version;
        Preview = null; PreviewError = "";
        if (Selected == null) { PreviewLoading = false; PreviewReady = Task.CompletedTask; return; }
        PreviewLoading = true;
        var src = Selected.Source;
        PreviewReady = Task.Run(() => CsvExport.Preview(_body, src, PreviewRows)).ContinueWith(t =>
        {
            if (version != _version) return;   // another list was chosen meanwhile
            PreviewLoading = false;
            if (t.IsCompletedSuccessfully) Preview = t.Result;
            else PreviewError = "This list cannot be shown as a table. " + (t.Exception?.InnerException?.Message ?? "");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }
}
