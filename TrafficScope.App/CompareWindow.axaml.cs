using Avalonia.Controls;
using Avalonia.Media;
using TrafficScope.Core;
using TrafficScope.ViewModels;

namespace TrafficScope;

public partial class CompareWindow : Window
{
    static readonly IBrush Same = Brushes.Transparent;
    // Added / removed line colours come from the theme (TsDiffAdd / TsDiffDel = the success and failed chip tints).
    static IBrush Add => ThemeBrush("TsDiffAdd", "#332E9E5B");
    static IBrush Del => ThemeBrush("TsDiffDel", "#33E24B4A");

    static IBrush ThemeBrush(string key, string fallback)
    {
        var app = Avalonia.Application.Current;
        return app != null && app.TryGetResource(key, app.ActualThemeVariant, out var v) && v is IBrush b ? b : Brush.Parse(fallback);
    }
    public CompareWindow() { InitializeComponent(); }

    public CompareWindow(Flow a, Flow b) : this()
    {
        LeftTitle.Text = $"− #{a.Id}  {a.Method} {a.Url}  ({a.StatusCode})";
        RightTitle.Text = $"+ #{b.Id}  {b.Method} {b.Url}  ({b.StatusCode})";
        var req = LineDiff.Compare(Formatting.RawRequest(a), Formatting.RawRequest(b));
        var res = LineDiff.Compare(Formatting.RawResponse(a), Formatting.RawResponse(b));
        ReqLines.ItemsSource = req.Select(Vm).ToList();
        ResLines.ItemsSource = res.Select(Vm).ToList();
        int Changes(List<DiffLine> d) => d.Count(x => x.Kind != DiffKind.Same);
        SummaryText.Text = $"{Changes(req)} changed lines in the request, {Changes(res)} in the response.";
    }

    static DiffLineVm Vm(DiffLine l) => l.Kind switch
    {
        DiffKind.Added => new("+", l.Text, Add),
        DiffKind.Removed => new("−", l.Text, Del),
        _ => new(" ", l.Text, Same)
    };
}
