using TrafficScope.Runner;

namespace TrafficScope.ViewModels;

/// <summary>Connects the Runner pages to the window: created on first use, told when a page is shown and which request is selected.</summary>
public partial class MainViewModel
{
    RunnerShellVm? _runner;
    public RunnerShellVm Runner => _runner ??= CreateRunner();
    public bool HasUnsavedCollectionChanges => _runner?.HasUnsavedChanges == true;
    public bool HasActiveRun => _runner?.Run is { IsActive: true } or { IsResending: true };

    RunnerShellVm CreateRunner()
    {
        var r = new RunnerShellVm(RunnerHost.Create(), (text, kind, file) => Notify(text, kind, file), page => Page = page);
        FlowVm? watched = null;
        void SelectionChanged()
        {
            if (watched is not null) watched.PropertyChanged -= FlowChanged;
            watched = SelectedFlow;
            if (watched is not null) watched.PropertyChanged += FlowChanged;
            _ = r.SelectFlowAsync(watched?.Flow);
        }
        // a request can be selected while it is still being recorded; its body arrives later
        void FlowChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(FlowVm.Status)) _ = r.SelectFlowAsync(watched?.Flow); }
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SelectedFlow)) SelectionChanged();
            else if (e.PropertyName == nameof(Page)) _ = r.PageShownAsync(Page);
        };
        SelectionChanged();
        if (Page != ShellPage.Capture) _ = r.PageShownAsync(Page);
        return r;
    }
}
